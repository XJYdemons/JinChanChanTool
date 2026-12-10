using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace JinChanChanTool.Services.DataServices
{
    /// <summary>
    /// 表 A：大数据网站（MetaTFT）名称 → 本软件标准名。
    /// 只解决“数据源的写法与本软件装备表/英雄表不一致”这一件事，与平台无关：
    /// 例如数据源把 KDA 纹章写成 "K/DA纹章"，而本软件（云顶与金铲铲两个目录）都叫 "KDA纹章"。
    /// 条目天然幂等——某个赛季数据里不存在的名字不会命中，因此这张表可以全局共用一份，
    /// 不需要按赛季拆分；出现新特例时只需往 Resources/DataSourceAliases.json 加一行。
    /// 云顶 → 金铲铲 的平台命名差异属于另一层，见 <see cref="PlatformEquipmentLocalizer"/>，
    /// 两者由 <see cref="GameNameResolver"/> 按 A → B 的顺序串联，互不覆盖。
    /// </summary>
    public static class DataSourceNameNormalizer
    {
        /// <summary>对照表文件相对安装目录的路径。</summary>
        private const string ConfigRelativePath = "Resources/DataSourceAliases.json";

        /// <summary>装备名对照节点名。</summary>
        private const string EquipmentNodeName = "EquipmentNames";

        /// <summary>英雄名对照节点名。</summary>
        private const string HeroNodeName = "HeroNames";

        /// <summary>对照表在进程内只加载一次（该文件随版本分发，运行期不会变化）。</summary>
        private static readonly Lazy<AliasTables> _tables =
            new Lazy<AliasTables>(LoadTables, LazyThreadSafetyMode.ExecutionAndPublication);

        /// <summary>
        /// 把数据源中的装备名规范化为本软件标准名；没有对应条目时原样返回。
        /// </summary>
        /// <param name="sourceName">数据源中的装备名</param>
        public static string NormalizeEquipment(string? sourceName)
        {
            return Normalize(sourceName, _tables.Value.EquipmentNames);
        }

        /// <summary>
        /// 把数据源中的英雄名规范化为本软件标准名；没有对应条目时原样返回。
        /// </summary>
        /// <param name="sourceName">数据源中的英雄名</param>
        public static string NormalizeHero(string? sourceName)
        {
            return Normalize(sourceName, _tables.Value.HeroNames);
        }

        /// <summary>
        /// 按指定对照表做一次替换。
        /// </summary>
        private static string Normalize(string? sourceName, IReadOnlyDictionary<string, string> aliasMap)
        {
            if (string.IsNullOrWhiteSpace(sourceName))
            {
                return sourceName ?? string.Empty;
            }

            if (aliasMap.TryGetValue(sourceName, out string? normalizedName) && !string.IsNullOrWhiteSpace(normalizedName))
            {
                return normalizedName;
            }

            return sourceName;
        }

        /// <summary>
        /// 读取 Resources/DataSourceAliases.json。
        /// 文件缺失或格式错误时返回空表（等价于恒等映射），不中断启动流程。
        /// </summary>
        private static AliasTables LoadTables()
        {
            string configPath = Path.Combine(
                AppDomain.CurrentDomain.BaseDirectory,
                ConfigRelativePath.Replace('/', Path.DirectorySeparatorChar));

            try
            {
                if (!File.Exists(configPath))
                {
                    LogTool.Log($"[DataSourceNameNormalizer] 未找到数据源名称对照表，按原名处理：{configPath}");
                    Debug.WriteLine($"[DataSourceNameNormalizer] 未找到数据源名称对照表，按原名处理：{configPath}");
                    return AliasTables.Empty;
                }

                AliasFile? aliasFile = JsonSerializer.Deserialize<AliasFile>(
                    File.ReadAllText(configPath),
                    new JsonSerializerOptions
                    {
                        PropertyNameCaseInsensitive = true,
                        ReadCommentHandling = JsonCommentHandling.Skip,
                        AllowTrailingCommas = true
                    });

                Dictionary<string, string> equipmentNames = BuildMap(aliasFile?.EquipmentNames);
                Dictionary<string, string> heroNames = BuildMap(aliasFile?.HeroNames);

                Debug.WriteLine(
                    $"[DataSourceNameNormalizer] 已加载数据源名称对照表：装备 {equipmentNames.Count} 条、英雄 {heroNames.Count} 条。");

                return new AliasTables(equipmentNames, heroNames);
            }
            catch (Exception ex)
            {
                LogTool.Log($"[DataSourceNameNormalizer] 数据源名称对照表读取失败，按原名处理：{configPath}，{ex.Message}");
                Debug.WriteLine($"[DataSourceNameNormalizer] 数据源名称对照表读取失败，按原名处理：{configPath}，{ex.Message}");
                return AliasTables.Empty;
            }
        }

        /// <summary>
        /// 把配置节点整理成只含有效条目的对照表。
        /// </summary>
        private static Dictionary<string, string> BuildMap(Dictionary<string, string>? sourceMap)
        {
            Dictionary<string, string> map = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (KeyValuePair<string, string> entry in sourceMap ?? [])
            {
                string sourceName = entry.Key?.Trim() ?? string.Empty;
                string normalizedName = entry.Value?.Trim() ?? string.Empty;
                if (sourceName.Length == 0 || normalizedName.Length == 0)
                {
                    continue;
                }

                map[sourceName] = normalizedName;
            }

            return map;
        }

        /// <summary>
        /// 对照表文件结构。
        /// </summary>
        private sealed class AliasFile
        {
            [JsonPropertyName("Description")]
            public string? Description { get; set; }

            [JsonPropertyName(EquipmentNodeName)]
            public Dictionary<string, string>? EquipmentNames { get; set; }

            [JsonPropertyName(HeroNodeName)]
            public Dictionary<string, string>? HeroNames { get; set; }
        }

        /// <summary>
        /// 已加载的两张对照表。
        /// </summary>
        private sealed class AliasTables
        {
            public static readonly AliasTables Empty = new AliasTables(
                new Dictionary<string, string>(StringComparer.Ordinal),
                new Dictionary<string, string>(StringComparer.Ordinal));

            public AliasTables(
                IReadOnlyDictionary<string, string> equipmentNames,
                IReadOnlyDictionary<string, string> heroNames)
            {
                EquipmentNames = equipmentNames;
                HeroNames = heroNames;
            }

            public IReadOnlyDictionary<string, string> EquipmentNames { get; }

            public IReadOnlyDictionary<string, string> HeroNames { get; }
        }
    }
}
