namespace JinChanChanTool.Services.DataServices
{
    /// <summary>
    /// 名称解析门面：把数据源里的名字解析成“某个赛季目录真正使用的名字”。
    /// 处理链是**串联**的，两层各管一件事，互不覆盖：
    /// <code>
    /// 数据源原名 --表A(源→软件标准名)--> 软件标准名 --表B(云顶→本平台)--> 目标目录名
    /// </code>
    /// 举例：数据源写 "K/DA纹章"、云顶标准名是 "KDA纹章"、金铲铲目录也叫 "KDA纹章"，
    /// 则 A 先把它改成 "KDA纹章"，B 再按金铲铲对照表检查（无此条）保持 "KDA纹章"；
    /// 而 "饮血剑" 在 A 层不变，在 B 层被翻译成 "汲取剑"。
    /// 之所以必须串联而不是“哪张表命中就用哪张”：一旦某个名字同时存在于两层
    /// （源写法不同 + 平台改名），只查一层就会得到错误结果。
    /// </summary>
    public static class GameNameResolver
    {
        /// <summary>
        /// 把数据源中的装备名解析成指定赛季目录使用的名称。
        /// </summary>
        /// <param name="seasonDirectory">目标赛季目录（绝对路径）</param>
        /// <param name="sourceName">数据源中的装备名</param>
        public static string LocalizeEquipment(string? seasonDirectory, string? sourceName)
        {
            if (string.IsNullOrWhiteSpace(sourceName))
            {
                return sourceName ?? string.Empty;
            }

            // 第一步：数据源写法 → 软件标准名
            string normalizedName = DataSourceNameNormalizer.NormalizeEquipment(sourceName);

            // 第二步：软件标准名 → 目标平台目录名
            return PlatformEquipmentLocalizer.Localize(seasonDirectory, normalizedName);
        }

        /// <summary>
        /// 就地把一组装备名解析为指定赛季目录使用的名称。
        /// 用于加载历史数据时修正旧版原样写入的云端名称（例如 "K/DA纹章"）。
        /// </summary>
        /// <param name="seasonDirectory">目标赛季目录（绝对路径）</param>
        /// <param name="equipmentNames">装备名集合，会被就地修改</param>
        /// <returns>是否发生了替换</returns>
        public static bool TryNormalizeAllEquipment(string? seasonDirectory, IList<string>? equipmentNames)
        {
            if (equipmentNames == null || equipmentNames.Count == 0)
            {
                return false;
            }

            bool isChanged = false;
            for (int index = 0; index < equipmentNames.Count; index++)
            {
                string currentName = equipmentNames[index] ?? string.Empty;
                string localizedName = LocalizeEquipment(seasonDirectory, currentName);
                if (!string.Equals(currentName, localizedName, StringComparison.Ordinal))
                {
                    equipmentNames[index] = localizedName;
                    isChanged = true;
                }
            }

            return isChanged;
        }
    }
}
