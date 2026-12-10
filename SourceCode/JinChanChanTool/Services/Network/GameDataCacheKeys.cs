namespace JinChanChanTool.Services.Network
{
    /// <summary>
    /// 数据接口的本地缓存键。
    /// 集中定义是为了让多个爬取服务共享同一份缓存：
    /// 例如阵容基础数据同时被“赛季/英雄列表解析”和“阵容爬取”使用，
    /// 键一致时只需要真正下载一次。
    /// </summary>
    public static class GameDataCacheKeys
    {
        /// <summary>英雄列表与赛季编号。</summary>
        public const string UnitItemsProcessed = "unit_items_processed";

        /// <summary>阵容基础数据。</summary>
        public const string CompsData = "comps_data";

        /// <summary>阵容实时统计。</summary>
        public const string CompsStats = "comps_stats";

        /// <summary>通用标签翻译表。</summary>
        public const string GeneralTranslations = "locales_zh_cn";

        /// <summary>赛季全量翻译表的缓存键前缀。</summary>
        private const string SeasonLookupsPrefix = "lookups_TFTSet";

        /// <summary>
        /// 获取指定赛季翻译表的缓存键。
        /// </summary>
        /// <param name="seasonNumber">赛季编号（纯数字）</param>
        public static string GetSeasonLookups(string seasonNumber)
        {
            return SeasonLookupsPrefix + seasonNumber;
        }
    }
}
