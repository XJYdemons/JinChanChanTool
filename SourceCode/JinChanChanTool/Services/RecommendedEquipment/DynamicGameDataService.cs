using JinChanChanTool.DataClass;
using JinChanChanTool.Forms;
using JinChanChanTool.Services.DataServices;
using JinChanChanTool.Services.Network;
using JinChanChanTool.Services.RecommendedEquipment.Interface;
using System.Diagnostics;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using JinChanChanTool.Services.Localization;

namespace JinChanChanTool.Services.RecommendedEquipment
{
    /// <summary>
    /// 动态游戏数据服务：负责抓取并解析赛季编号、英雄列表与全量翻译表。
    /// 网络请求统一走 <see cref="ResilientHttpClient"/>：单次超时、分类重试、分段下载与本地缓存，
    /// 并且全部直连官方域名（第三方代理实测成功率仅 37%~50%，已移除）。
    /// </summary>
    public class DynamicGameDataService
    {
        /// <summary>整次初始化的总时间预算（秒），超出即中止，避免后台无限期挂起。</summary>
        private const int InitializationBudgetSeconds = 120;

        private bool _isInitialized = false;

        #region IDynamicGameDataService 实现

        public Dictionary<string, string> HeroTranslations { get; private set; }
        public Dictionary<string, string> ItemTranslations { get; private set; }
        public Dictionary<string, string> TraitTranslations { get; private set; }
        public Dictionary<string, string> CommonTranslations { get; private set; }
        public List<string> CurrentSeasonHeroKeys { get; private set; }
        public Dictionary<string, string> LineUpCodeToName { get; private set; }

        private Dictionary<string, string> _heroTranslationAliases;
        private List<string> _seasonHeroKeysFromTranslations;

        #endregion

        public DynamicGameDataService()
        {
            HeroTranslations = new Dictionary<string, string>();
            ItemTranslations = new Dictionary<string, string>();
            TraitTranslations = new Dictionary<string, string>();
            CommonTranslations = new Dictionary<string, string>();
            CurrentSeasonHeroKeys = new List<string>();
            LineUpCodeToName = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            _heroTranslationAliases = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            _seasonHeroKeysFromTranslations = new List<string>();
        }

        /// <summary>
        /// 异步初始化服务，从网络加载所有必需的数据。
        /// 三个互不依赖的接口并发抓取；赛季翻译表依赖前一步解析出的赛季编号，随后单独抓取。
        /// </summary>
        public async Task InitializeAsync()
        {
            if (_isInitialized) return;

            using CancellationTokenSource budgetSource =
                new CancellationTokenSource(TimeSpan.FromSeconds(InitializationBudgetSeconds));

            try
            {
                OutputForm.Instance.WriteLineOutputMessage(LocalizationProvider.Get("GameData.Msg.InitializeStart"));

                Task<NetworkTextResult> unitItemsTask = ResilientHttpClient.GetSmallTextAsync(
                    MetaTftEndpoints.GetUnitItemsProcessedUrl(),
                    NetworkRequestPolicy.SmallStatistics,
                    GameDataCacheKeys.UnitItemsProcessed,
                    budgetSource.Token);

                Task<NetworkTextResult> seasonSourceTask = ResilientHttpClient.GetSmallTextAsync(
                    MetaTftEndpoints.GetCompsDataUrl(),
                    NetworkRequestPolicy.MediumStatistics,
                    GameDataCacheKeys.CompsData,
                    budgetSource.Token);

                Task<NetworkTextResult> generalTranslationsTask = ResilientHttpClient.GetLargeTextAsync(
                    MetaTftEndpoints.GetGeneralTranslationsUrl(),
                    NetworkRequestPolicy.LargeStaticData,
                    GameDataCacheKeys.GeneralTranslations,
                    budgetSource.Token);

                await Task.WhenAll(unitItemsTask, seasonSourceTask, generalTranslationsTask).ConfigureAwait(false);

                NetworkTextResult unitItemsResult = await unitItemsTask.ConfigureAwait(false);
                if (!unitItemsResult.IsSuccess)
                {
                    throw new InvalidOperationException(
                        $"英雄列表获取失败：{unitItemsResult.GetUserFacingMessage()}（{unitItemsResult.FailureMessage}）");
                }

                // comps_data 只用于确定赛季编号与英雄列表，英雄列表优先取自翻译表，
                // 因此它取不到时不应让整次初始化失败。
                NetworkTextResult seasonSourceResult = await seasonSourceTask.ConfigureAwait(false);
                string? seasonSourceJson = seasonSourceResult.Content;
                if (!seasonSourceResult.IsSuccess)
                {
                    OutputForm.Instance.WriteLineOutputMessage(LocalizationProvider.Get("GameData.Msg.CompsDataSkipped", seasonSourceResult.GetUserFacingMessage()));
                    LogTool.Log(
                        $"[DynamicGameDataService] 阵容基础数据获取失败，已跳过：{seasonSourceResult.FailureKind}：{seasonSourceResult.FailureMessage}");
                }
                else if (seasonSourceResult.IsFromCache)
                {
                    OutputForm.Instance.WriteLineOutputMessage(LocalizationProvider.Get("GameData.Msg.CompsDataFromCache"));
                }

                NetworkTextResult generalTranslationsResult = await generalTranslationsTask.ConfigureAwait(false);
                if (!generalTranslationsResult.IsSuccess)
                {
                    throw new InvalidOperationException(
                        $"通用标签翻译获取失败：{generalTranslationsResult.GetUserFacingMessage()}（{generalTranslationsResult.FailureMessage}）");
                }

                string seasonNumber = ResolveSeasonNumber(seasonSourceJson, unitItemsResult.Content!);
                string lookupsUrl = MetaTftEndpoints.GetSeasonLookupsUrl(seasonNumber);
                string lookupsCacheKey = GameDataCacheKeys.GetSeasonLookups(seasonNumber);

                NetworkTextResult translationsResult = await ResilientHttpClient.GetLargeTextAsync(
                    lookupsUrl,
                    NetworkRequestPolicy.LargeStaticData,
                    lookupsCacheKey,
                    budgetSource.Token).ConfigureAwait(false);

                if (!translationsResult.IsSuccess)
                {
                    throw new InvalidOperationException(
                        $"赛季翻译表获取失败：{translationsResult.GetUserFacingMessage()}（{translationsResult.FailureMessage}）");
                }

                if (translationsResult.IsFromCache)
                {
                    OutputForm.Instance.WriteLineOutputMessage(LocalizationProvider.Get("GameData.Msg.LookupsFromCache", seasonNumber));
                }

                ProcessTranslationData(translationsResult.Content!);
                ProcessCurrentSeasonHeroKeys(seasonSourceJson ?? "{}", unitItemsResult.Content!);
                ProcessGeneralTranslationData(generalTranslationsResult.Content!);

                _isInitialized = true;
                OutputForm.Instance.WriteLineOutputMessage(LocalizationProvider.Get("GameData.Msg.InitializeSucceeded"));
            }
            catch (OperationCanceledException)
            {
                string message = $"初始化超出 {InitializationBudgetSeconds} 秒预算，已中止。";
                OutputForm.Instance.WriteLineOutputMessage(LocalizationProvider.Get("GameData.Msg.InitializeFailed", message));
                LogTool.Log($"[DynamicGameDataService] {message}");
                throw new InvalidOperationException(message);
            }
            catch (Exception ex)
            {
                OutputForm.Instance.WriteLineOutputMessage(LocalizationProvider.Get("GameData.Msg.InitializeFailed", ex.Message));
                LogTool.Log($"[DynamicGameDataService] 初始化失败：{ex.Message}");
                throw;
            }
        }

        /// <summary>
        /// 解析当前赛季编号：优先用阵容数据里的 tft_set，取不到时退回英雄列表里的 tft_set。
        /// </summary>
        private static string ResolveSeasonNumber(string? seasonSourceJson, string unitListJson)
        {
            string? fromSeasonSource = ReadSeasonNumber(seasonSourceJson);
            if (!string.IsNullOrWhiteSpace(fromSeasonSource))
            {
                return fromSeasonSource;
            }

            string? fromUnitList = ReadSeasonNumber(unitListJson);
            if (!string.IsNullOrWhiteSpace(fromUnitList))
            {
                Debug.WriteLine($"[DynamicGameDataService] 阵容数据缺少赛季编号，改用英雄列表的赛季编号：{fromUnitList}");
                return fromUnitList;
            }

            LogTool.Log("[DynamicGameDataService] 阵容数据与英雄列表都没有有效的 tft_set 字段。");
            Debug.WriteLine("[DynamicGameDataService] 阵容数据与英雄列表都没有有效的 tft_set 字段。");
            throw new InvalidOperationException("无法确定当前赛季编号：阵容数据与英雄列表都没有有效的 tft_set 字段。");
        }

        /// <summary>
        /// 从一段 JSON 中读取 tft_set 并取出其中的数字部分；缺失或格式异常时返回 null。
        /// </summary>
        private static string? ReadSeasonNumber(string? json)
        {
            if (string.IsNullOrWhiteSpace(json))
            {
                return null;
            }

            try
            {
                using JsonDocument document = JsonDocument.Parse(json);
                if (!document.RootElement.TryGetProperty("tft_set", out JsonElement tftSetElement) ||
                    tftSetElement.ValueKind != JsonValueKind.String)
                {
                    return null;
                }

                string digits = new string((tftSetElement.GetString() ?? string.Empty).Where(char.IsDigit).ToArray());
                return digits.Length > 0 ? digits : null;
            }
            catch (JsonException ex)
            {
                Debug.WriteLine($"[DynamicGameDataService] 读取 tft_set 失败：{ex.Message}");
                return null;
            }
        }

        /// <summary>
        /// 获取指定赛季的阵容码字典数据。
        /// 与推荐数据共用同一份赛季翻译表与同一套缓存，避免重复下载大文件。
        /// </summary>
        public async Task<IReadOnlyDictionary<string, string>> GetLineUpCodeToNameAsync(string season)
        {
            string seasonNumber = new string((season ?? string.Empty).Where(char.IsDigit).ToArray());
            if (string.IsNullOrWhiteSpace(seasonNumber))
            {
                throw new ArgumentException($"赛季标识“{season}”格式无效。", nameof(season));
            }

            NetworkTextResult result = await ResilientHttpClient.GetLargeTextAsync(
                MetaTftEndpoints.GetSeasonLookupsUrl(seasonNumber),
                NetworkRequestPolicy.LargeStaticData,
                GameDataCacheKeys.GetSeasonLookups(seasonNumber),
                CancellationToken.None).ConfigureAwait(false);

            if (!result.IsSuccess)
            {
                throw new InvalidOperationException(
                    $"阵容码字典获取失败：{result.GetUserFacingMessage()}（{result.FailureMessage}）");
            }

            return ExtractLineUpCodeToName(result.Content!);
        }

        /// <summary>
        /// 解析通用翻译JSON，提取 common 节点下的标签翻译。
        /// </summary>
        private void ProcessGeneralTranslationData(string json)
        {
            var options = new JsonSerializerOptions { PropertyNameCaseInsensitive = true };
            var data = JsonSerializer.Deserialize<MetatftGeneralTranslation>(json, options);

            if (data == null || data.Common == null)
            {
                throw new InvalidOperationException("未能正确解析通用翻译数据(zh_cn.json)或数据格式无效。");
            }

            CommonTranslations = data.Common;

            OutputForm.Instance.WriteLineOutputMessage(LocalizationProvider.Get("GameData.Msg.CommonTranslationsLoaded", CommonTranslations.Count));
        }

        private void ProcessUnitListData(string json)
        {
            var options = new JsonSerializerOptions { PropertyNameCaseInsensitive = true };
            var unitListResponse = JsonSerializer.Deserialize<UnitListResponse>(json, options);

            if (unitListResponse == null || string.IsNullOrEmpty(unitListResponse.TftSet) || unitListResponse.Units == null)
            {
                throw new InvalidOperationException("未能正确解析英雄列表数据或数据格式无效。");
            }

            string seasonPrefix = unitListResponse.TftSet.Replace("Set", "");

            CurrentSeasonHeroKeys = unitListResponse.Units.Keys
                .Where(key => key.StartsWith(seasonPrefix, StringComparison.OrdinalIgnoreCase))
                .ToList();

            OutputForm.Instance.WriteLineOutputMessage(LocalizationProvider.Get("GameData.Msg.SeasonDetermined", seasonPrefix, CurrentSeasonHeroKeys.Count));
        }

        private void ProcessCurrentSeasonHeroKeys(string seasonJson, string unitListJson)
        {
            if (_seasonHeroKeysFromTranslations.Count > 0)
            {
                CurrentSeasonHeroKeys = _seasonHeroKeysFromTranslations;
                OutputForm.Instance.WriteLineOutputMessage(LocalizationProvider.Get("GameData.Msg.SeasonFromTranslations", CurrentSeasonHeroKeys.Count));
                return;
            }

            var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            using (var document = JsonDocument.Parse(seasonJson))
            {
                if (document.RootElement.TryGetProperty("results", out var results) &&
                    results.TryGetProperty("data", out var data) &&
                    data.TryGetProperty("cluster_details", out var clusterDetails))
                {
                    foreach (var cluster in clusterDetails.EnumerateObject())
                    {
                        if (!cluster.Value.TryGetProperty("units_string", out var unitsString)) continue;

                        foreach (string key in unitsString.GetString()?
                            .Split(", ", StringSplitOptions.RemoveEmptyEntries) ?? Array.Empty<string>())
                        {
                            keys.Add(key);
                        }
                    }
                }
            }

            if (keys.Count > 0)
            {
                CurrentSeasonHeroKeys = keys.ToList();
                OutputForm.Instance.WriteLineOutputMessage(LocalizationProvider.Get("GameData.Msg.SeasonFromCompsData", CurrentSeasonHeroKeys.Count));
                return;
            }

            ProcessUnitListData(unitListJson);
        }

        private void ProcessTranslationData(string json)
        {
            var options = new JsonSerializerOptions { PropertyNameCaseInsensitive = true };
            var translationData = JsonSerializer.Deserialize<TranslationData>(json, options);

            if (translationData == null || translationData.Units == null ||translationData.Items == null || translationData.Traits == null)
            {
                throw new InvalidOperationException("未能正确解析翻译数据或数据格式无效。");
            }

            var translatedUnits = translationData.Units
                .Where(unit => !string.IsNullOrEmpty(unit.ApiName) && !string.IsNullOrEmpty(unit.Name))
                .ToList();

            HeroTranslations = translatedUnits
                .SelectMany(unit => new[] { unit.ApiName }
                    .Concat(unit.AssetNames ?? [] )
                    .Where(key => !string.IsNullOrWhiteSpace(key))
                    .Select(key => new KeyValuePair<string, string>(key, unit.Name)))
                .GroupBy(pair => pair.Key, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(group => group.Key, group => group.First().Value, StringComparer.OrdinalIgnoreCase);

            _seasonHeroKeysFromTranslations = translatedUnits
                .Where(unit => unit.ShopUnit)
                .Select(unit => unit.AssetNames?.FirstOrDefault() ?? unit.ApiName)
                .Where(key => !string.IsNullOrWhiteSpace(key))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            LineUpCodeToName = new Dictionary<string, string>(ExtractLineUpCodeToName(json), StringComparer.OrdinalIgnoreCase);

            _heroTranslationAliases = translatedUnits
                .SelectMany(unit => new[] { unit.ApiName }
                    .Concat(unit.AssetNames ?? [])
                    .Where(key => !string.IsNullOrWhiteSpace(key))
                    .Select(key => new KeyValuePair<string, string>(NormalizeHeroApiKey(key), unit.Name)))
                .Where(pair => pair.Key.Length > 0)
                .GroupBy(pair => pair.Key, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(group => group.Key, group => group.First().Value, StringComparer.OrdinalIgnoreCase);

            ItemTranslations = translationData.Items
                .Where(item => !string.IsNullOrEmpty(item.ApiName) && !string.IsNullOrEmpty(item.Name))
                .GroupBy(item => item.ApiName)
                .ToDictionary(g => g.Key, g => g.First().Name);

            TraitTranslations = translationData.Traits
                .Where(trait => !string.IsNullOrEmpty(trait.ApiName) && !string.IsNullOrEmpty(trait.Name))
                .GroupBy(trait => trait.ApiName)
                .ToDictionary(g => g.Key, g => g.First().Name);

            OutputForm.Instance.WriteLineOutputMessage(LocalizationProvider.Get("GameData.Msg.TranslationDataLoaded", TraitTranslations.Count));
        }

        private static IReadOnlyDictionary<string, string> ExtractLineUpCodeToName(string json)
        {
            using JsonDocument document = JsonDocument.Parse(json);
            if (!document.RootElement.TryGetProperty("units", out JsonElement unitsElement) ||
                unitsElement.ValueKind != JsonValueKind.Array)
            {
                throw new InvalidOperationException("翻译数据不包含有效的英雄列表。");
            }

            bool hasShopUnitProperty = unitsElement.EnumerateArray()
                .Any(unit => unit.TryGetProperty("shopUnit", out _));
            var options = new JsonSerializerOptions { PropertyNameCaseInsensitive = true };
            TranslationData? translationData = JsonSerializer.Deserialize<TranslationData>(json, options);
            if (translationData?.Units == null)
            {
                throw new InvalidOperationException("未能正确解析阵容码字典数据。");
            }

            return translationData.Units
                .Where(unit => !string.IsNullOrWhiteSpace(unit.Code) && !string.IsNullOrWhiteSpace(unit.Name))
                .Where(unit => !hasShopUnitProperty || unit.ShopUnit)
                .GroupBy(unit => unit.Code, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(group => group.Key, group => group.First().Name, StringComparer.OrdinalIgnoreCase);
        }

        public string GetHeroTranslation(string apiName)
        {
            if (string.IsNullOrWhiteSpace(apiName)) return string.Empty;

            // 字典取值为 null 时视为未命中，记录日志后回退到别名或原始名称，避免把 null 当作翻译结果返回
            if (HeroTranslations.TryGetValue(apiName, out string? translatedName) && translatedName != null)
            {
                // 表A：数据源英雄名写法 → 本软件标准名（当前 S19 无特例，机制常备）
                return DataSourceNameNormalizer.NormalizeHero(translatedName);
            }

            string normalizedKey = NormalizeHeroApiKey(apiName);
            if (_heroTranslationAliases.TryGetValue(normalizedKey, out string? aliasName) && aliasName != null)
            {
                return DataSourceNameNormalizer.NormalizeHero(aliasName);
            }

            // 未命中翻译属正常情况（新英雄上线早于翻译表更新），回退为原始名称。
            // 该路径会被每个英雄调用一次，故只写调试输出，避免污染用户日志
            Debug.WriteLine($"[DynamicGameDataService] GetHeroTranslation 未命中英雄翻译，回退为原始名称：{apiName}");
            return apiName;
        }

        private static string NormalizeHeroApiKey(string apiName)
        {
            string normalized = apiName.Trim();
            int underscoreIndex = normalized.IndexOf('_');
            if (normalized.StartsWith("DA_", StringComparison.OrdinalIgnoreCase))
            {
                normalized = normalized[3..];
            }
            else if (normalized.StartsWith("TFT", StringComparison.OrdinalIgnoreCase) && underscoreIndex >= 0)
            {
                normalized = normalized[(underscoreIndex + 1)..];
            }

            normalized = normalized.Replace("_AD", string.Empty, StringComparison.OrdinalIgnoreCase)
                                   .Replace("_AP", string.Empty, StringComparison.OrdinalIgnoreCase)
                                   .Replace("Small", string.Empty, StringComparison.OrdinalIgnoreCase);
            return new string(normalized.Where(character => !char.IsDigit(character) && character != '_').ToArray());
        }

        #region 内部数据模型

        private class UnitListResponse
        {
            [JsonPropertyName("tft_set")]
            public string TftSet { get; set; } = null!;

            [JsonPropertyName("units")]
            public Dictionary<string, object> Units { get; set; } = null!;
        }

        #endregion
    }
}
