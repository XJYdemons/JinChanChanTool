using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace JinChanChanTool.Services.DataServices
{
    /// <summary>
    /// 表 B：云顶之弈装备名 → 本平台赛季目录使用的装备名。
    /// 金铲铲面向国内用户，部分装备过审时改了名称与图标（例如 饮血剑 → 汲取剑），
    /// 所以联网抓到的云顶名称必须先经本表翻译，才能命中本目录的 Equipment.json 与装备图片。
    /// 对照表放在各赛季目录的 PlatformAliases.json：每个赛季的差异条目都不同，必须随赛季走；
    /// 没有该文件的赛季目录（例如 S19_云顶）等价于恒等映射，不需要额外配置。
    /// 本层只处理平台差异，数据源写法差异属于 <see cref="DataSourceNameNormalizer"/>，
    /// 两者由 <see cref="GameNameResolver"/> 按 A → B 的顺序串联。
    /// </summary>
    public static class PlatformEquipmentLocalizer
    {
        /// <summary>对照表文件名，位于赛季目录内。</summary>
        public const string AliasFileName = "PlatformAliases.json";

        /// <summary>对照表内的装备名节点名。</summary>
        private const string EquipmentNodeName = "EquipmentNames";

        private static readonly JsonSerializerOptions JsonOptions = new()
        {
            PropertyNameCaseInsensitive = true,
            ReadCommentHandling = JsonCommentHandling.Skip,
            AllowTrailingCommas = true
        };

        private static readonly Dictionary<string, string> EmptyMap = new(StringComparer.Ordinal);

        private static readonly ConcurrentDictionary<string, CacheEntry> Cache = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>
        /// 对照表缓存项：记录文件最后写入时间，文件被替换后自动失效。
        /// </summary>
        private sealed record CacheEntry(DateTime LastWriteTimeUtc, Dictionary<string, string> Map);

        /// <summary>
        /// 对照表文件结构。
        /// </summary>
        private sealed class AliasFile
        {
            [JsonPropertyName("Description")]
            public string? Description { get; set; }

            [JsonPropertyName("SourcePlatform")]
            public string? SourcePlatform { get; set; }

            [JsonPropertyName(EquipmentNodeName)]
            public Dictionary<string, string>? EquipmentNames { get; set; }
        }

        /// <summary>
        /// 读取指定赛季目录的平台装备名对照表（云顶名 → 本平台名）；没有配置时返回空表。
        /// </summary>
        /// <param name="seasonDirectory">赛季目录（绝对路径）</param>
        public static IReadOnlyDictionary<string, string> GetAliasMap(string? seasonDirectory)
        {
            if (string.IsNullOrWhiteSpace(seasonDirectory))
            {
                return EmptyMap;
            }

            string directory;
            try
            {
                directory = Path.GetFullPath(seasonDirectory);
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[PlatformEquipmentLocalizer] 赛季目录无效，按原名处理：{seasonDirectory}，{ex.Message}");
                return EmptyMap;
            }

            string filePath = Path.Combine(directory, AliasFileName);
            DateTime lastWriteTimeUtc;
            try
            {
                if (!File.Exists(filePath))
                {
                    Cache.TryRemove(directory, out _);
                    return EmptyMap;
                }

                lastWriteTimeUtc = File.GetLastWriteTimeUtc(filePath);
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[PlatformEquipmentLocalizer] 对照表状态读取失败，按原名处理：{filePath}，{ex.Message}");
                return EmptyMap;
            }

            if (Cache.TryGetValue(directory, out CacheEntry? cached) &&
                cached.LastWriteTimeUtc == lastWriteTimeUtc)
            {
                return cached.Map;
            }

            try
            {
                AliasFile? aliasFile = JsonSerializer.Deserialize<AliasFile>(File.ReadAllText(filePath), JsonOptions);
                Dictionary<string, string> map = new(StringComparer.Ordinal);
                foreach (KeyValuePair<string, string> entry in aliasFile?.EquipmentNames ?? [])
                {
                    string sourceName = entry.Key?.Trim() ?? string.Empty;
                    string localName = entry.Value?.Trim() ?? string.Empty;
                    if (sourceName.Length == 0 || localName.Length == 0)
                    {
                        continue;
                    }

                    map[sourceName] = localName;
                }

                Cache[directory] = new CacheEntry(lastWriteTimeUtc, map);
                Debug.WriteLine($"[PlatformEquipmentLocalizer] 已加载平台装备名对照表 {map.Count} 条：{filePath}");
                return map;
            }
            catch (Exception ex)
            {
                LogTool.Log($"[PlatformEquipmentLocalizer] 平台装备名对照表读取失败，按原名处理：{filePath}，{ex.Message}");
                Debug.WriteLine($"[PlatformEquipmentLocalizer] 平台装备名对照表读取失败，按原名处理：{filePath}，{ex.Message}");
                return EmptyMap;
            }
        }

        /// <summary>
        /// 把云顶装备名翻译成指定赛季目录使用的名称；没有对应条目时原样返回。
        /// </summary>
        /// <param name="seasonDirectory">目标赛季目录（绝对路径）</param>
        /// <param name="sourceName">云顶名称</param>
        public static string Localize(string? seasonDirectory, string? sourceName)
        {
            if (string.IsNullOrWhiteSpace(sourceName))
            {
                return sourceName ?? string.Empty;
            }

            IReadOnlyDictionary<string, string> aliasMap = GetAliasMap(seasonDirectory);
            if (aliasMap.TryGetValue(sourceName, out string? localName) && !string.IsNullOrWhiteSpace(localName))
            {
                return localName;
            }

            return sourceName;
        }
    }
}
