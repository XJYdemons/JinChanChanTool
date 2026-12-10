using System.Globalization;

namespace JinChanChanTool.Services.Network
{
    /// <summary>
    /// 推荐阵容与推荐装备所用的数据接口地址。
    /// 全部使用官方直连域名，不再经过第三方 Cloudflare Worker 代理：
    /// 代理实测 4 轮成功率仅 37%~50%（大文件 25%），成功时也比直连慢 4~8 倍。
    /// 统计类接口集中在 api-hc.metatft.com（单请求 1~3 秒），
    /// 静态翻译表集中在 data.metatft.com（文件较大，需要分段下载与本地缓存）。
    /// </summary>
    public static class MetaTftEndpoints
    {
        /// <summary>统计类接口域名。</summary>
        public const string StatisticsHost = "https://api-hc.metatft.com";

        /// <summary>静态数据域名。</summary>
        public const string StaticDataHost = "https://data.metatft.com";

        /// <summary>cluster_id 查询参数使用的集群编号前缀长度。</summary>
        private const int ClusterGroupDigits = 3;

        /// <summary>排位队列参数：1100 = 标准排位。</summary>
        private const string RankedQueueParameter = "queue=1100";

        /// <summary>阵容统计采样条件：当前版本、最近 1 天、大师及以上分段。</summary>
        private const string CompsStatsQuery =
            RankedQueueParameter + "&patch=current&days=1&rank=CHALLENGER,DIAMOND,GRANDMASTER,MASTER&permit_filter_adjustment=true";

        /// <summary>英雄出装统计采样条件：当前版本、最近 3 天、大师及以上分段。</summary>
        private const string UnitDetailQuery =
            RankedQueueParameter + "&patch=current&days=3&rank=CHALLENGER,DIAMOND,GRANDMASTER,MASTER&permit_filter_adjustment=true";

        /// <summary>英雄列表与赛季编号接口路径。</summary>
        private const string UnitItemsProcessedPath = "/tft-comps-api/unit_items_processed";

        /// <summary>阵容基础数据接口路径。</summary>
        private const string CompsDataPath = "/tft-comps-api/comps_data";

        /// <summary>阵容实时统计接口路径。</summary>
        private const string CompsStatsPath = "/tft-comps-api/comps_stats";

        /// <summary>阵容标签与站位详情接口路径。</summary>
        private const string CompDetailsPath = "/tft-comps-api/comp_details";

        /// <summary>英雄出装统计接口路径。</summary>
        private const string UnitDetailPath = "/tft-stat-api/unit_detail";

        /// <summary>通用标签翻译表路径。</summary>
        private const string GeneralTranslationsPath = "/locales/zh_cn.json";

        /// <summary>赛季全量翻译表路径模板（参数为赛季编号）。</summary>
        private const string SeasonLookupsPathFormat = "/lookups/TFTSet{0}_latest_zh_cn.json";

        /// <summary>
        /// 英雄列表与赛季编号接口地址。
        /// </summary>
        public static string GetUnitItemsProcessedUrl()
        {
            return StatisticsHost + UnitItemsProcessedPath;
        }

        /// <summary>
        /// 阵容基础数据接口地址（含赛季编号、阵容成员与推荐装备）。
        /// </summary>
        public static string GetCompsDataUrl()
        {
            return StatisticsHost + CompsDataPath + "?" + RankedQueueParameter;
        }

        /// <summary>
        /// 阵容实时统计接口地址。
        /// </summary>
        public static string GetCompsStatsUrl()
        {
            return StatisticsHost + CompsStatsPath + "?" + CompsStatsQuery;
        }

        /// <summary>
        /// 单个阵容的标签与站位详情接口地址。
        /// </summary>
        /// <param name="clusterId">阵容集群编号</param>
        public static string GetCompDetailsUrl(string clusterId)
        {
            // 数据源要求 cluster_id 取集群编号的前三位，编号过短时直接使用原值，避免越界
            string clusterGroup = clusterId.Length >= ClusterGroupDigits
                ? clusterId[..ClusterGroupDigits]
                : clusterId;

            return $"{StatisticsHost}{CompDetailsPath}?comp={clusterId}&cluster_id={clusterGroup}";
        }

        /// <summary>
        /// 单个英雄的出装统计接口地址。
        /// </summary>
        /// <param name="heroKey">数据源的英雄 API 键（如 TFT19_Galio）</param>
        public static string GetUnitDetailUrl(string heroKey)
        {
            return $"{StatisticsHost}{UnitDetailPath}?{UnitDetailQuery}&unit={heroKey}";
        }

        /// <summary>
        /// 通用标签翻译表地址。
        /// </summary>
        public static string GetGeneralTranslationsUrl()
        {
            return StaticDataHost + GeneralTranslationsPath;
        }

        /// <summary>
        /// 指定赛季的全量翻译表地址。
        /// </summary>
        /// <param name="seasonNumber">赛季编号（纯数字，如 19）</param>
        public static string GetSeasonLookupsUrl(string seasonNumber)
        {
            return StaticDataHost + string.Format(
                CultureInfo.InvariantCulture,
                SeasonLookupsPathFormat,
                seasonNumber);
        }
    }
}
