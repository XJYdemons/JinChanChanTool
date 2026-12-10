using JinChanChanTool.DataClass;
using JinChanChanTool.Forms;

using JinChanChanTool.Services.DataServices;
using JinChanChanTool.Services.RecommendedEquipment.Interface;
using JinChanChanTool.Services.Network;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.IO;
using System.Text.RegularExpressions;
using JinChanChanTool.Services.Localization;

namespace JinChanChanTool.Services.LineupCrawling
{
    /// <summary>
    /// 核心阵容爬取服务。
    /// 包含爬取流、Tier评分算法、标签清洗以及站位坐标转换。
    /// 网络请求统一走 <see cref="ResilientHttpClient"/>，全部直连官方域名。
    /// </summary>
    public class LineupCrawlingService
    {
        /// <summary>详情抓取的并发数。实测直连 5 并发足够快，10 并发反而增加失败率。</summary>
        private const int DetailFetchConcurrency = 5;

        /// <summary>详情抓取失败次数，供上层判断本次数据完整度。</summary>
        private int _detailFailureCount;

        private readonly RecommendedEquipment.DynamicGameDataService _gameDataService;

        /// <summary>
        /// 临时存储阵容ID与英雄API Key列表的映射，用于站位精准匹配
        /// </summary>
        private readonly ConcurrentDictionary<string, List<string>> _clusterHeroKeysMap = new();

        private readonly HashSet<string> _localHeroNames;
        private readonly HashSet<string> _localEquipmentNames;
        private readonly string _seasonDirectory;

        /// <summary>
        /// 本次爬取中详情（标签与站位）抓取失败的阵容数量。
        /// </summary>
        public int DetailFailureCount => _detailFailureCount;

        public LineupCrawlingService(RecommendedEquipment.DynamicGameDataService gameDataService, string targetSeason)
        {
            _gameDataService = gameDataService;
            _seasonDirectory = Path.Combine(
                AppDomain.CurrentDomain.BaseDirectory,
                "Resources",
                "HeroDatas",
                targetSeason ?? string.Empty);
            _localHeroNames = LoadLocalNames("HeroData.json", "HeroName", _seasonDirectory);
            _localEquipmentNames = LoadLocalNames("Equipment.json", "Name", _seasonDirectory);
        }



        /// <summary>
        ///  执行三步爬取逻辑。
        /// </summary>
        public async Task<List<RecommendedLineUp>> GetRecommendedLineUpsAsync(IProgress<Tuple<int, string>>? progress)
        {
            _clusterHeroKeysMap.Clear();
            _detailFailureCount = 0;

            try
            {
                //  获取元数据 (Metadata)
                progress?.Report(Tuple.Create(10, "正在获取阵容基础数据..."));
                var metadata = await FetchMetadataAsync();
                if (metadata == null || !metadata.Any()) return new List<RecommendedLineUp>();

                //  获取统计数据 (Stats) 并计算评分
                progress?.Report(Tuple.Create(30, "正在获取实时统计并计算评级..."));
                var initialLineups = await FetchAndCalculateStatsAsync(metadata);
                if (!initialLineups.Any()) return new List<RecommendedLineUp>();

                // 获取阵容详情 (Tags & Positioning)
                // 筛选出评分较好的阵容进行详情抓取（或者全量抓取）
                progress?.Report(Tuple.Create(50, "正在获取阵容标签与站位详情..."));
                var finalLineups = await FetchLineupDetailsAsync(initialLineups, progress);

                progress?.Report(Tuple.Create(100, "阵容数据处理完毕！"));
                return finalLineups;
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"阵容爬取流程发生严重错误: {ex.Message}");
                LogTool.Log($"[LineupCrawlingService] 阵容爬取流程发生严重错误：{ex.Message}");
                return new List<RecommendedLineUp>();
            }
        }

        #region 元数据处理
        private async Task<List<RecommendedLineUp>?> FetchMetadataAsync()
        {
            NetworkTextResult result = await ResilientHttpClient.GetSmallTextAsync(
                MetaTftEndpoints.GetCompsDataUrl(),
                NetworkRequestPolicy.MediumStatistics,
                GameDataCacheKeys.CompsData,
                CancellationToken.None).ConfigureAwait(false);

            if (!result.IsSuccess)
            {
                LogTool.Log(
                    $"[LineupCrawlingService] 阵容基础数据获取失败：{result.FailureKind}：{result.FailureMessage}");
                return null;
            }

            string json = result.Content!;
            var data = JsonSerializer.Deserialize<CompsDataResponse>(json);
            var results = new List<RecommendedLineUp>();

            if (data?.Results?.Data?.ClusterDetails == null) return null;

            foreach (var kvp in data.Results.Data.ClusterDetails)
            {
                var detail = kvp.Value;
                var lineup = new RecommendedLineUp
                {
                    // 调用TranslateLineupName
                    LineUpName = TranslateLineupName(detail.Name),
                    Description = kvp.Key // 暂时存 ClusterID 方便后续匹配
                };

                // 处理 Units 和装备
                var unitKeys = detail.UnitsString.Split(new[] { ", " }, StringSplitOptions.RemoveEmptyEntries).ToList();
                var resolvedUnitKeys = new List<string>();
                foreach (var uKey in unitKeys)
                {
                    string rawName = _gameDataService.GetHeroTranslation(uKey);
                    string heroName = rawName.Replace("·", "").Trim();
                    if (heroName == uKey || !_localHeroNames.Contains(heroName))
                    {
                        Debug.WriteLine($"跳过未匹配本地英雄的阵容单位: {uKey} -> {heroName}");
                        continue;
                    }

                    // 匹配该棋子的推荐装备
                    var build = detail.Builds?.FirstOrDefault(b => b.Unit == uKey);
                    string[] equips = ["", "", ""];
                    if (build?.BuildName != null)
                    {
                        for (int i = 0; i < Math.Min(3, build.BuildName.Count); i++)
                        {
                            string sourceEquipmentName = _gameDataService.ItemTranslations.GetValueOrDefault(build.BuildName[i], build.BuildName[i]);
                            // 数据源使用云顶装备命名，先解析成目标赛季目录使用的名称（表A → 表B 串联），
                            // 再与本地装备表比对，否则金铲铲目录里的平台改名装备会被误判为未知装备
                            string equipmentName = GameNameResolver.LocalizeEquipment(_seasonDirectory, sourceEquipmentName);
                            equips[i] = _localEquipmentNames.Contains(equipmentName) ? equipmentName : string.Empty;
                        }
                    }
                    lineup.LineUpUnits.Add(new LineUpUnit(heroName, equips[0], equips[1], equips[2]));
                    resolvedUnitKeys.Add(uKey);
                }

                if (lineup.LineUpUnits.Count > 0)
                {
                    _clusterHeroKeysMap[kvp.Key] = resolvedUnitKeys;
                    results.Add(lineup);
                }
            }
            return results;
        }

        private string TranslateLineupName(List<CompNameItem> nameItems)
        {
            if (nameItems == null || !nameItems.Any()) return "未知阵容";

            var nameParts = nameItems.Select(item =>
            {
                // 根据 DTO 中的 Type 字段精准匹配字典
                if (item.Type == "trait")
                    return _gameDataService.TraitTranslations.GetValueOrDefault(item.Name, item.Name);

                string heroName = _gameDataService.GetHeroTranslation(item.Name);
                if (heroName != item.Name)
                    return heroName;

                return item.Name; // 兜底返回原名
            });

            string rawName = string.Join(" ", nameParts);
            return rawName.Replace("·", "").Replace("  ", " ").Trim();
        }

        private static HashSet<string> LoadLocalNames(string fileName, string propertyName, string seasonDirectory)
        {
            string filePath = Path.Combine(seasonDirectory, fileName);
            if (!File.Exists(filePath)) return new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            using JsonDocument document = JsonDocument.Parse(File.ReadAllText(filePath));
            // 先投影为可空字符串，再用 OfType 过滤掉 null：既满足 HashSet<string> 的元素非空要求，
            // 也保留原有「属性缺失或值为 null 时跳过」的行为
            return document.RootElement
                .EnumerateArray()
                .Select(element => element.TryGetProperty(propertyName, out JsonElement property) ? property.GetString() : null)
                .OfType<string>()
                .Where(name => !string.IsNullOrWhiteSpace(name))
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
        }
        #endregion

        #region 统计计算逻辑
        private async Task<List<RecommendedLineUp>> FetchAndCalculateStatsAsync(List<RecommendedLineUp> metadata)
        {
            NetworkTextResult result = await ResilientHttpClient.GetSmallTextAsync(
                MetaTftEndpoints.GetCompsStatsUrl(),
                NetworkRequestPolicy.SmallStatistics,
                GameDataCacheKeys.CompsStats,
                CancellationToken.None).ConfigureAwait(false);

            if (!result.IsSuccess)
            {
                // 统计拿不到时退回只有基础数据的阵容列表；
                // 上层的数据质量闸门会发现“没有任何阵容算出评级”并拒绝写盘，避免用残缺数据覆盖旧数据。
                LogTool.Log(
                    $"[LineupCrawlingService] 阵容统计获取失败，本次不计算评级：{result.FailureKind}：{result.FailureMessage}");
                OutputForm.Instance.WriteLineOutputMessage(LocalizationProvider.Get("LineupCrawl.Msg.StatsFailed", result.GetUserFacingMessage()));
                return metadata;
            }

            var stats = JsonSerializer.Deserialize<CompsStatsResponse>(result.Content!);
            if (stats?.Results == null || stats.Results.Count == 0) return metadata;

            // 分母: 总对局数
            double totalMatches = stats.Results[0].Places.FirstOrDefault();
            if (totalMatches <= 0) return metadata;

            var processedList = new List<RecommendedLineUp>();

            foreach (var lineup in metadata)
            {
                var stat = stats.Results.FirstOrDefault(s => s.Cluster == lineup.Description); // Description 存的是 ClusterID
                if (stat == null || stat.Count == 0 || stat.Places == null || stat.Places.Count < 8) continue;

                double compCount = stat.Count;

                // 1. 平均名次 (Avg Rank) - 索引 0-7
                double weightedSum = 0;
                for (int i = 0; i < 8; i++)
                {
                    weightedSum += stat.Places[i] * (i + 1);
                }
                lineup.AverageRank = Math.Round(weightedSum / compCount, 2);

                // 2. 胜率 (Win Rate)
                lineup.WinRate = Math.Round((stat.Places[0] / compCount) * 100, 2);

                // 3. 前四率 (Top 4 Rate)
                double top4Count = stat.Places.Take(4).Sum();
                lineup.TopFourRate = Math.Round((top4Count / compCount) * 100, 2);

                // 4. 选择率 (Pick Rate) - 这里计算用于评分的比率值
                double pickRateRatio = (compCount / totalMatches) * 8;
                lineup.PickRate = Math.Round(pickRateRatio * 100, 2);

                // 5. 评级 (Tier) 计算
                double score = lineup.AverageRank - (1.6 * pickRateRatio);
                lineup.Tier = CalculateTier(score);

                processedList.Add(lineup);
            }

            return processedList;
        }

        private LineUpTier CalculateTier(double score)
        {
            if (score < 3.75) return LineUpTier.S;
            if (score < 4.15) return LineUpTier.A;
            if (score < 4.45) return LineUpTier.B;
            if (score < 5.00) return LineUpTier.C;
            return LineUpTier.D;
        }
        #endregion

        #region 详情、标签与站位转换
        private async Task<List<RecommendedLineUp>> FetchLineupDetailsAsync(List<RecommendedLineUp> lineups, IProgress<Tuple<int, string>>? progress)
        {
            var semaphore = new SemaphoreSlim(DetailFetchConcurrency);
            var tasks = new List<Task>();
            var results = new ConcurrentBag<RecommendedLineUp>();
            int count = 0;
            int failureCount = 0;

            foreach (var lineup in lineups)
            {
                await semaphore.WaitAsync();
                tasks.Add(Task.Run(async () =>
                {
                    // 元数据阶段把集群编号临时存在 Description 里，这里取出来用于拼接详情地址
                    string clusterId = lineup.Description;
                    try
                    {
                        NetworkTextResult result = await ResilientHttpClient.GetSmallTextAsync(
                            MetaTftEndpoints.GetCompDetailsUrl(clusterId),
                            NetworkRequestPolicy.SmallStatistics,
                            cacheKey: null,
                            CancellationToken.None).ConfigureAwait(false);

                        if (result.IsSuccess)
                        {
                            var detail = JsonSerializer.Deserialize<CompDetailsResponse>(result.Content!);
                            if (detail?.Results != null)
                            {
                                // 解析标签
                                lineup.Tags = ProcessTags(detail.Results);
                                // 解析并打印站位
                                ProcessPositioning(lineup.LineUpName, detail.Results.Positioning, lineup.LineUpUnits, clusterId);
                            }
                        }
                        else
                        {
                            // 详情拿不到时只丢标签与站位，阵容本身仍然保留：
                            // 原来失败会把整个阵容从结果里丢弃，随后整表覆盖写盘，等于“一次抖动删掉几个阵容”。
                            Interlocked.Increment(ref failureCount);
                            Debug.WriteLine($"[阵容详情] {lineup.LineUpName} 获取失败：{result.GetUserFacingMessage()}");
                        }
                    }
                    catch (Exception ex)
                    {
                        Interlocked.Increment(ref failureCount);
                        Debug.WriteLine($"[阵容详情] {lineup.LineUpName} 解析失败：{ex.Message}");
                    }
                    finally
                    {
                        // 无论成功与否都必须清空临时存放的集群编号，否则会被当作 Description 写进数据文件
                        lineup.Description = string.Empty;
                        results.Add(lineup);

                        int currentCount = Interlocked.Increment(ref count);
                        progress?.Report(Tuple.Create(50 + (int)((double)currentCount / lineups.Count * 50), $"正在处理详情: {lineup.LineUpName}"));
                        semaphore.Release();
                    }
                }));
            }

            await Task.WhenAll(tasks);
            semaphore.Dispose();

            _detailFailureCount = failureCount;
            if (failureCount > 0)
            {
                string message = $"阵容详情抓取失败 {failureCount}/{lineups.Count} 个（这些阵容保留基础数据，缺少标签与站位）。";
                Debug.WriteLine($"[阵容详情] {message}");
                LogTool.Log($"[LineupCrawlingService] {message}");
            }

            return results.OrderBy(l => l.Tier).ThenByDescending(l => l.WinRate).ToList();
        }

        private List<string> ProcessTags(CompDetailsResults results)
        {
            var tags = new List<string>();
            if (results.ProComps == null || results.ProComps.Count < 2) return tags;

            var titleImages = results.ProComps[1].Content?.InnerContent?.TitleImages;
            if (titleImages == null) return tags;

            foreach (var img in titleImages)
            {
                string raw = img.ApiName;
                if (string.IsNullOrEmpty(raw)) continue;

                // 阵容标签中莫名出现这个，直接过滤（这个是暗裔之镰），不翻译也不填充
                if (raw == "TFT16_TheDarkinScythe") continue;

                // 1. 处理 Reroll 特殊标签
                if (raw.Contains("Reroll"))
                {
                    if (raw.Contains("78")) tags.Add("7/8级d牌");
                    else if (raw.Contains("6")) tags.Add("6级d牌");
                    else if (raw.Contains("5")) tags.Add("5级d牌");
                    continue;
                }

                // 2. 清洗后缀并翻译
                string key = raw.Replace("TFT_Custom_Econ_", "")
                                .Replace("TFT_Custom_Difficulty_", "")
                                .Replace("_", " ");

                key = Regex.Replace(key, @"Fast(\d+)", "Fast $1");

                string translated = _gameDataService.CommonTranslations.GetValueOrDefault(key, key);
                tags.Add(translated);
            }
            return tags;
        }

        /// <summary>
        /// 使用匈牙利算法解决全局最优站位分布问题
        /// </summary>
        private void ProcessPositioning(string lineupName, PositioningData data, List<LineUpUnit> units, string clusterId)
        {
            if (data?.Units == null || !_clusterHeroKeysMap.TryGetValue(clusterId, out var heroKeys)) return;

            int numHeroes = Math.Min(units.Count, heroKeys.Count);
            const int numCells = 28; // 棋盘总格数

            // 1. 构建代价矩阵 [英雄数量 x 28个格子]
            double[,] costMatrix = new double[numHeroes, numCells];

            for (int i = 0; i < numHeroes; i++)
            {
                string apiKey = heroKeys[i];
                if (data.Units.TryGetValue(apiKey, out var posInfo))
                {
                    // 计算该英雄的总样本数用于归一化概率
                    double totalCount = posInfo.Positions.Sum(p => p.Count);

                    // 预填一个极大的代价（代表英雄从未去过的格子）
                    for (int j = 0; j < numCells; j++) costMatrix[i, j] = 999.0;

                    foreach (var pos in posInfo.Positions)
                    {
                        if (int.TryParse(pos.Cell.Replace("cell_", ""), out int cellId) && cellId >= 1 && cellId <= 28)
                        {
                            double prob = pos.Count / totalCount;
                            // 代价函数：Cost = -log(P)，加个极小值防止log(0)
                            costMatrix[i, cellId - 1] = -Math.Log(prob + 1e-9);
                        }
                    }
                }
            }

            // 2. 调用匈牙利算法求解最小权重指派
            int[] assignment = SolveHungarian(costMatrix, numHeroes, numCells);

            // 3. 解析结果并打印输出

            for (int i = 0; i < numHeroes; i++)
            {
                int cellId = assignment[i] + 1; // 索引转回 cell_ID
                if (cellId > 0)
                {
                    // 坐标转换公式
                    int row = 4 - (cellId - 1) / 7;
                    int col = (cellId - 1) % 7 + 1;

                    // 保存站位到 LineUpUnit
                    units[i].Position = (row, col);
                }
            }
        }

        /// <summary>
        /// 匈牙利算法实现 (最小权重指派)
        /// </summary>
        private int[] SolveHungarian(double[,] costMatrix, int rows, int cols)
        {
            int[] match = new int[cols];
            for (int i = 0; i < cols; i++) match[i] = -1;

            double[] lx = new double[rows]; // 左集合顶标
            double[] ly = new double[cols]; // 右集合顶标

            // 初始化顶标：左集合顶标设为该行最小值，右集合为0
            for (int i = 0; i < rows; i++)
            {
                lx[i] = double.MaxValue;
                for (int j = 0; j < cols; j++)
                    if (costMatrix[i, j] < lx[i]) lx[i] = costMatrix[i, j];
            }

            for (int i = 0; i < rows; i++)
            {
                while (true)
                {
                    bool[] vx = new bool[rows];
                    bool[] vy = new bool[cols];
                    double[] slack = new double[cols];
                    for (int k = 0; k < cols; k++) slack[k] = double.MaxValue;

                    if (DfsHungarian(i, vx, vy, lx, ly, costMatrix, match, slack, rows, cols)) break;

                    // 如果无法匹配，修改顶标
                    double d = double.MaxValue;
                    for (int j = 0; j < cols; j++)
                        if (!vy[j] && slack[j] < d) d = slack[j];

                    if (d == double.MaxValue) break; // 理论上不会发生

                    for (int j = 0; j < rows; j++) if (vx[j]) lx[j] += d;
                    for (int j = 0; j < cols; j++)
                    {
                        if (vy[j]) ly[j] -= d;
                        else slack[j] -= d;
                    }
                }
            }

            // 返回结果：英雄索引 -> 格子索引
            int[] result = new int[rows];
            for (int i = 0; i < rows; i++) result[i] = -1;
            for (int j = 0; j < cols; j++)
                if (match[j] != -1) result[match[j]] = j;

            return result;
        }

        private bool DfsHungarian(int u, bool[] vx, bool[] vy, double[] lx, double[] ly, double[,] cost, int[] match, double[] slack, int rows, int cols)
        {
            vx[u] = true;
            for (int v = 0; v < cols; v++)
            {
                if (vy[v]) continue;
                double diff = cost[u, v] - (lx[u] + ly[v]);
                if (Math.Abs(diff) < 1e-7) // 相等子图
                {
                    vy[v] = true;
                    if (match[v] == -1 || DfsHungarian(match[v], vx, vy, lx, ly, cost, match, slack, rows, cols))
                    {
                        match[v] = u;
                        return true;
                    }
                }
                else
                {
                    if (slack[v] > diff) slack[v] = diff;
                }
            }
            return false;
        }
        #endregion
    }
}
