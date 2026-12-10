using JinChanChanTool.DataClass;
using JinChanChanTool.Forms;
using JinChanChanTool.Services.Network;
using JinChanChanTool.Services.RecommendedEquipment.Interface;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using System.Threading;
using JinChanChanTool.Services.Localization;

namespace JinChanChanTool.Services.RecommendedEquipment
{
    /// <summary>
    /// 英雄推荐装备爬取服务。
    /// 网络请求统一走 <see cref="ResilientHttpClient"/>（单次超时 + 分类重试），全部直连官方域名。
    /// 单个英雄抓取失败时会继承上一次的推荐装备，避免因为一次网络抖动就让某个英雄的推荐凭空消失。
    /// </summary>
    public class CrawlingService
    {
        /// <summary>英雄出装抓取的并发数。实测直连 5 并发足够，10 并发会提高失败率。</summary>
        private const int HeroFetchConcurrency = 5;

        /// <summary>英雄单局数未知时的兜底值，用于评级归一化。</summary>
        private const long DefaultHeroTotalGames = 100000;

        private readonly DynamicGameDataService _gameDataService;

        /// <summary>
        /// 上一次成功保存的推荐装备（英雄名 -> 装备列表），用于抓取失败时继承。
        /// </summary>
        private readonly IReadOnlyDictionary<string, List<string>>? _previousEquipments;

        /// <summary>
        /// 构造函数，通过依赖注入获取动态数据服务。
        /// </summary>
        /// <param name="gameDataService">动态数据服务（需已初始化）</param>
        /// <param name="previousEquipments">上一次的推荐装备数据，用于失败时继承，可为 null</param>
        public CrawlingService(
            DynamicGameDataService gameDataService,
            IReadOnlyDictionary<string, List<string>>? previousEquipments = null)
        {
            _gameDataService = gameDataService;
            _previousEquipments = previousEquipments;
        }

        /// <summary>
        /// 异步执行完整的网络爬取流程。
        /// </summary>
        public async Task<List<DataClass.RecommendedEquipment>> GetEquipmentsAsync(IProgress<Tuple<int, string>> progress)
        {
            // 1. 获取基础翻译数据
            var heroKeys = _gameDataService.CurrentSeasonHeroKeys;
            var itemTranslations = _gameDataService.ItemTranslations;

            if (heroKeys == null || heroKeys.Count == 0)
            {
                LogAndReportError("CrawlingService.Error.HeroListEmpty", progress);
                return new List<DataClass.RecommendedEquipment>();
            }

            Debug.WriteLine($"CrawlingService: 开始为 {heroKeys.Count} 位英雄并行请求数据...");
            LogTool.Log($"CrawlingService: 开始为 {heroKeys.Count} 位英雄并行请求数据...");
            OutputForm.Instance.WriteLineOutputMessage(LocalizationProvider.Get("EquipmentCrawl.Msg.Start", heroKeys.Count));

            var finalHeroEquipments = new ConcurrentBag<DataClass.RecommendedEquipment>();
            var semaphore = new SemaphoreSlim(HeroFetchConcurrency);
            var tasks = new List<Task>();
            var processedCount = 0;
            int totalHeroes = heroKeys.Count;

            foreach (var heroKey in heroKeys)
            {
                await semaphore.WaitAsync();

                tasks.Add(Task.Run(async () =>
                {
                    try
                    {
                        var heroEquipment = await FetchAndProcessHeroDataAsync(heroKey, itemTranslations);
                        if (heroEquipment != null)
                        {
                            finalHeroEquipments.Add(heroEquipment);
                        }
                    }
                    catch (Exception ex)
                    {
                        string heroName = _gameDataService.GetHeroTranslation(heroKey);
                        Debug.WriteLine($"处理英雄 {heroName} 时发生未知错误: {ex.Message}");
                    }
                    finally
                    {
                        int currentCount = Interlocked.Increment(ref processedCount);
                        int percentage = (int)((double)currentCount / totalHeroes * 100);
                        string heroName = _gameDataService.GetHeroTranslation(heroKey);
                        progress?.Report(Tuple.Create(percentage, $"({currentCount}/{totalHeroes}) 已处理: {heroName}"));

                        semaphore.Release();
                    }
                }));
            }

            await Task.WhenAll(tasks);
            semaphore.Dispose();

            progress?.Report(Tuple.Create(100, "所有英雄装备数据处理完毕！"));
            return finalHeroEquipments.ToList();
        }

        /// <summary>
        /// (辅助方法) 异步获取并处理单个英雄的数据。
        /// </summary>
        private async Task<DataClass.RecommendedEquipment?> FetchAndProcessHeroDataAsync(string heroKey, Dictionary<string, string> itemTranslations)
        {
            string rawName = _gameDataService.GetHeroTranslation(heroKey);
            if (rawName == heroKey)
            {
                Debug.WriteLine($"跳过未翻译英雄的装备数据: {heroKey}");
                return null;
            }

            string cleanName = rawName.Replace("·", "").Trim();

            NetworkTextResult result = await ResilientHttpClient.GetSmallTextAsync(
                MetaTftEndpoints.GetUnitDetailUrl(heroKey),
                NetworkRequestPolicy.SmallStatistics,
                cacheKey: null,
                CancellationToken.None).ConfigureAwait(false);

            if (!result.IsSuccess)
            {
                Debug.WriteLine($"[装备抓取] 英雄 {cleanName} 获取失败：{result.GetUserFacingMessage()}");
                return BuildFallbackEquipment(cleanName);
            }

            try
            {
                var unitDetail = JsonSerializer.Deserialize<UnitDetailResponse>(result.Content!);
                if (unitDetail?.Builds == null || unitDetail.Builds.Count == 0)
                {
                    return BuildFallbackEquipment(cleanName);
                }

                // 计算英雄数据的逻辑（虽然 ExtractBestBuild 里已经不再强依赖这两个参数，但保留着也没问题，以防万一后续用得到）
                long heroTotalGames = 0;
                double unitWeightedSum = 0;

                // 注意：当 days=3 时，Dates 数组会有多天数据。
                // 但这里主要用 Builds 列表（API已经聚合好了3天的 Build 数据），
                // 所以 Dates 这里的平均值计算即使只取 Dates[0]（最近一天）作为参考也无伤大雅，
                // 因为核心算法 ExtractBestBuild 已经进化为自适应比较了。
                if (unitDetail.Dates != null && unitDetail.Dates.Any())
                {
                    var p = unitDetail.Dates[0].Places;
                    for (int i = 0; i < p.Count; i++)
                    {
                        heroTotalGames += p[i];
                        unitWeightedSum += p[i] * (i + 1);
                    }
                }

                if (heroTotalGames <= 0) heroTotalGames = DefaultHeroTotalGames;
                double unitGlobalAvgRank = unitWeightedSum > 0 ? unitWeightedSum / (double)heroTotalGames : 4.0;

                // 调用公差带算法
                Build? bestBuild = ExtractBestBuild(unitDetail.Builds, heroTotalGames, unitGlobalAvgRank);
                if (bestBuild == null)
                {
                    return BuildFallbackEquipment(cleanName);
                }

                var equipmentKeys = bestBuild.BuildNames.Split('|');
                var equipmentNames = equipmentKeys
                    .Select(key => itemTranslations.GetValueOrDefault(key, $"【翻译失败:{key}】"))
                    .ToList();

                return new DataClass.RecommendedEquipment
                {
                    HeroName = cleanName,
                    Equipments = equipmentNames
                };
            }
            catch (JsonException ex)
            {
                // 内容结构异常不重试，直接继承上一次的数据
                Debug.WriteLine($"[装备抓取] 英雄 {cleanName} 响应解析失败：{ex.Message}");
                LogTool.Log($"[CrawlingService] 英雄 {cleanName} 响应解析失败：{ex.Message}");
                return BuildFallbackEquipment(cleanName);
            }
        }

        /// <summary>
        /// 抓取失败时继承上一次成功保存的推荐装备；没有历史数据时返回 null（该英雄本次不写入）。
        /// </summary>
        /// <param name="heroName">英雄中文名（已去掉间隔号）</param>
        private DataClass.RecommendedEquipment? BuildFallbackEquipment(string heroName)
        {
            if (_previousEquipments != null &&
                _previousEquipments.TryGetValue(heroName, out List<string>? previousList) &&
                previousList != null &&
                previousList.Count > 0)
            {
                Debug.WriteLine($"[装备抓取] 英雄 {heroName} 使用上一次的推荐装备。");
                return new DataClass.RecommendedEquipment
                {
                    HeroName = heroName,
                    Equipments = previousList.ToList()
                };
            }

            return null;
        }

        private Build? ExtractBestBuild(List<Build> builds, long heroTotalGames, double unitAvg)
        {
            //数据清洗
            var rawList = builds
                .Where(b => !string.IsNullOrEmpty(b.BuildNames))
                .Where(b =>
                {
                    var items = b.BuildNames.Split('|');
                    if (items.Length != 3) return false;
                    foreach (var item in items)
                    {
                        if (item.Contains("Artifact", StringComparison.OrdinalIgnoreCase) ||
                            item.Contains("Radiant", StringComparison.OrdinalIgnoreCase) ||
                            item.Contains("OrnnTheCollector", StringComparison.OrdinalIgnoreCase) ||
                            item.Contains("CrownOfDemacia", StringComparison.OrdinalIgnoreCase))
                        {
                            return false;
                        }
                    }
                    return true;
                })
                .Where(b => b.Places != null && b.Places.Count == 8)
                .Select(b =>
                {
                    double weightedSum = 0;
                    for (int i = 0; i < b.Places.Count; i++) weightedSum += b.Places[i] * (i + 1);
                    double avgRank = b.Total > 0 ? weightedSum / b.Total : 8.0;
                    return new { Origin = b, AvgRank = avgRank, Total = b.Total };
                })
                .ToList();

            if (!rawList.Any()) return null;

            long maxSampleInList = rawList.Max(x => x.Total);
            bool isWeakHero = unitAvg > 3.5;

            if (maxSampleInList < 2000)
            {
                var candidates = rawList.Where(x => x.Total >= 100).ToList();
                if (!candidates.Any()) candidates = rawList;

                double bestRank = candidates.Min(x => x.AvgRank);
                double tolerance = (bestRank < 3.5) ? 0.35 : 0.15;
                double threshold = bestRank + tolerance;

                var finalCandidates = candidates.Where(x => x.AvgRank <= threshold).ToList();

                if (finalCandidates.Any())
                {
                    return finalCandidates.OrderByDescending(x => x.Total).First().Origin;
                }
                return candidates.OrderByDescending(x => x.Total).First().Origin;
            }

            else
            {
                var candidates = rawList.Where(x =>
                {
                    if (x.Total < 200) return false;
                    if (x.Total > 2000) return true;

                    double requiredRatio = (x.AvgRank <= 3.75) ? 0.10 : 0.34;
                    return ((double)x.Total / maxSampleInList) >= requiredRatio;
                }).ToList();

                if (!candidates.Any())
                {
                    candidates = rawList.Where(x => x.Total >= 200).ToList();
                    if (!candidates.Any()) candidates = rawList;
                }

                bool hasMegaSamples = candidates.Any(x => x.Total > 2000);
                if (isWeakHero && hasMegaSamples)
                {
                    var safeBuilds = candidates.Where(x =>
                        x.Total > 2000 ||
                        (x.Total > 1000 && x.AvgRank <= 3.75)
                    ).ToList();
                    if (safeBuilds.Any()) candidates = safeBuilds;
                }

                bool hasGodTier = candidates.Any(x => x.Total > 500 && x.AvgRank <= 2.8);

                if (hasGodTier)
                {
                    var gods = candidates.Where(x => x.AvgRank <= 2.8).ToList();
                    if (gods.Any()) candidates = gods;
                }
                else
                {
                    bool hasSuperElite = candidates.Any(x => x.Total > 2000 && x.AvgRank <= 3.75);
                    if (hasSuperElite)
                    {
                        var elites = candidates.Where(x => x.AvgRank <= 3.75).ToList();
                        if (elites.Any()) candidates = elites;
                    }
                }

                var bestBuild = candidates
                    .Select(x =>
                    {
                        double cap;
                        double weight;

                        if (x.AvgRank <= 3.75)
                        {
                            cap = 50000;
                            weight = (x.AvgRank <= 2.8) ? 0.25 : 0.40;
                        }
                        else
                        {
                            cap = isWeakHero ? 200000 : 5000;
                            if (isWeakHero)
                                weight = (x.AvgRank <= 4.0) ? 0.60 : ((x.Total >= 20000) ? 0.40 : 0.15);
                            else
                                weight = 0.40;
                        }

                        double cappedTotal = Math.Min(x.Total, cap);
                        double score = x.AvgRank - (Math.Log10(cappedTotal) * weight);

                        return new { Origin = x.Origin, Score = score };
                    })
                    .OrderBy(x => x.Score)
                    .First();

                return bestBuild.Origin;
            }
        }

        private void LogAndReportError(string messageKey, IProgress<Tuple<int, string>> progress)
        {
            // 文案统一走本地化：messageKey 是翻译键，日志与输出面板都取解析后的文本
            string message = LocalizationProvider.Get(messageKey);
            Debug.WriteLine($"CrawlingService: {message}");
            LogTool.Log($"CrawlingService: {message}");
            OutputForm.Instance.WriteLineOutputMessage(LocalizationProvider.Get("EquipmentCrawl.Msg.Error", message));
            progress?.Report(Tuple.Create(100, LocalizationProvider.Get("EquipmentCrawl.Msg.Error", message)));
        }
    }
}
