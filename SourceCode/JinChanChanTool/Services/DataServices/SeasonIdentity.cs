using System.Diagnostics;
using System.Text.RegularExpressions;

namespace JinChanChanTool.Services.DataServices
{
    /// <summary>
    /// 赛季归属识别。
    /// 同一赛季可能同时存在多个平台版本目录（例如 S19_云顶 与 S19_金铲铲），
    /// 这里把目录名拆成“赛季组名 + 平台标签”：S19_金铲铲 → 组名 S19、标签 金铲铲。
    /// 目录名不带平台后缀时（例如自定义赛季「双城之战」）组名取其中的 S 编号，没有编号则用整个名称。
    /// 编号允许带小数：季中版本 S16.5_金铲铲 的组名是 S16.5，不会被当成 S16 的另一个平台版本。
    /// 主赛季按组名比较，因此同一赛季的所有平台版本都算主赛季，可以各自联网更新自己的数据。
    /// </summary>
    public static class SeasonIdentity
    {
        /// <summary>赛季目录名开头的“S + 编号”片段，编号允许带小数（S16.5 → S16.5）。</summary>
        private static readonly Regex SeasonNumberPattern = new(
            @"^S\d+(?:\.\d+)?",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        /// <summary>同一赛季存在多个平台版本时优先选中的平台标签（本工具以金铲铲为主）。</summary>
        public const string PreferredVariantTag = "金铲铲";

        /// <summary>
        /// 获取赛季组名：S19_金铲铲 → S19，S16.5_金铲铲 → S16.5；
        /// 无法识别编号时返回整个名称（例如 双城之战）。
        /// </summary>
        public static string GetGroup(string? seasonName)
        {
            string name = (seasonName ?? string.Empty).Trim();
            if (name.Length == 0)
            {
                return string.Empty;
            }

            Match match = SeasonNumberPattern.Match(name);
            return match.Success ? match.Value.ToUpperInvariant() : name;
        }

        /// <summary>
        /// 获取平台标签：S19_金铲铲 → 金铲铲；没有下划线后缀时返回空字符串。
        /// </summary>
        public static string GetVariantTag(string? seasonName)
        {
            string name = (seasonName ?? string.Empty).Trim();
            int separatorIndex = name.IndexOf('_');
            if (separatorIndex < 0 || separatorIndex == name.Length - 1)
            {
                return string.Empty;
            }

            return name[(separatorIndex + 1)..].Trim();
        }

        /// <summary>
        /// 判断两个赛季名是否属于同一个赛季组。
        /// </summary>
        public static bool IsSameGroup(string? leftSeason, string? rightSeason)
        {
            string leftGroup = GetGroup(leftSeason);
            return leftGroup.Length > 0 &&
                   string.Equals(leftGroup, GetGroup(rightSeason), StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// 判断所选赛季是否属于主赛季：S19_云顶 与 S19_金铲铲 都在主赛季 S19 内。
        /// </summary>
        public static bool IsMainSeason(string? selectedSeason, string? mainSeason)
        {
            if (string.IsNullOrWhiteSpace(selectedSeason) || string.IsNullOrWhiteSpace(mainSeason))
            {
                return false;
            }

            return IsSameGroup(selectedSeason, mainSeason);
        }

        /// <summary>
        /// 从可用赛季目录中确定实际使用的赛季：
        /// 先看用户上次选择的赛季，再看主赛季，两者都按“精确目录名 → 同赛季组（优先金铲铲）”匹配，
        /// 都无法命中时退回可用列表中的第一个赛季。
        /// </summary>
        /// <param name="availableSeasons">可用赛季目录名集合</param>
        /// <param name="preferredSeason">用户上次选择的赛季</param>
        /// <param name="mainSeason">配置中的主赛季，可以是组名（S19）或完整目录名（S19_金铲铲）</param>
        public static string ResolveSeason(
            IEnumerable<string?>? availableSeasons,
            string? preferredSeason,
            string? mainSeason)
        {
            List<string> seasons = availableSeasons?
                .Where(season => !string.IsNullOrWhiteSpace(season))
                .Select(season => season!.Trim())
                .ToList() ?? new List<string>();

            if (seasons.Count == 0)
            {
                throw new InvalidOperationException("没有找到任何可用的赛季数据目录。");
            }

            return TryResolveSeason(seasons, preferredSeason)
                ?? TryResolveSeason(seasons, mainSeason)
                ?? seasons[0];
        }

        /// <summary>
        /// 尝试把一个配置值解析成实际存在的赛季目录名，无法匹配时返回 null。
        /// </summary>
        private static string? TryResolveSeason(List<string> seasons, string? configuredSeason)
        {
            if (string.IsNullOrWhiteSpace(configuredSeason))
            {
                return null;
            }

            string configured = configuredSeason.Trim();

            // 1. 配置值就是某个目录名
            string? exactMatch = seasons.FirstOrDefault(season =>
                string.Equals(season, configured, StringComparison.OrdinalIgnoreCase));
            if (exactMatch != null)
            {
                return exactMatch;
            }

            // 2. 配置值是组名，命中同组的平台版本，优先本工具的主平台
            List<string> sameGroupSeasons = seasons
                .Where(season => IsSameGroup(season, configured))
                .ToList();
            if (sameGroupSeasons.Count == 0)
            {
                return null;
            }

            string? preferred = sameGroupSeasons.FirstOrDefault(season =>
                string.Equals(GetVariantTag(season), PreferredVariantTag, StringComparison.OrdinalIgnoreCase));
            if (preferred != null)
            {
                return preferred;
            }

            Debug.WriteLine($"[SeasonIdentity] “{configured}”没有 {PreferredVariantTag} 版本，改用同组目录：{sameGroupSeasons[0]}");
            return sameGroupSeasons[0];
        }
    }
}
