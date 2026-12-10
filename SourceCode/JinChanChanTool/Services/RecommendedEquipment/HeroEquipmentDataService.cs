using JinChanChanTool.DataClass;
using JinChanChanTool.Forms;
using JinChanChanTool.Services.DataServices;
using JinChanChanTool.Services.RecommendedEquipment.Interface;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using JinChanChanTool.Services.Localization;

namespace JinChanChanTool.Services.RecommendedEquipment
{
    /// <summary>
    /// 装备推荐数据文件包装类（用于JSON序列化）
    /// </summary>
    internal class EquipmentDataFile
    {
        /// <summary>
        /// 数据更新时间
        /// </summary>
        public DateTime UpdateTime { get; set; } = DateTime.MinValue;

        /// <summary>
        /// 装备推荐数据（英雄名 -> 装备列表）
        /// </summary>
        public Dictionary<string, List<string>> Data { get; set; } = new Dictionary<string, List<string>>();
    }

    /// <summary>
    /// 负责管理本地的装备推荐数据，包括从JSON文件加载、保存数据，以及加载相关的装备图片。
    /// 网络更新由调用方明确指定目标赛季，避免当前选择变化时写入错误目录。
    /// </summary>
    public class HeroEquipmentDataService : IHeroEquipmentDataService
    {
        public string[] Paths { get; set; } = null!;
        public List<DataClass.RecommendedEquipment> HeroEquipments { get; private set; }
        public Dictionary<DataClass.RecommendedEquipment, List<Image>> EquipmentImageMap { get; private set; }
        private Dictionary<string, DataClass.RecommendedEquipment> nameToHeroEquipmentMap { get; set; }
        private int _pathIndex;

        /// <summary>
        /// 数据最后更新时间
        /// </summary>
        private DateTime _lastUpdateTime;

        /// <summary>
        /// 构造函数，初始化属性并扫描所有可用的赛季路径。
        /// </summary>
        public HeroEquipmentDataService()
        {
            InitializePaths();
            HeroEquipments = new List<DataClass.RecommendedEquipment>();
            EquipmentImageMap = new Dictionary<DataClass.RecommendedEquipment, List<Image>>();
            nameToHeroEquipmentMap = new Dictionary<string, DataClass.RecommendedEquipment>();
            _lastUpdateTime = DateTime.MinValue;
            _pathIndex = -1;
        }

        /// <summary>
        /// 初始化，扫描 "Resources/HeroDatas" 文件夹下的所有赛季目录。
        /// </summary>
        private void InitializePaths()
        {
            string parentPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Resources", "HeroDatas");
            if (!Directory.Exists(parentPath))
            {
                Directory.CreateDirectory(parentPath);
                Paths = Array.Empty<string>();
                return;
            }
            Paths = Directory.GetDirectories(parentPath);
        }

        /// <summary>
        /// 获取当前赛季的完整路径。
        /// </summary>
        /// <returns>返回匹配的路径，如果找不到则返回null。</returns>
        private string? GetCurrentSeasonPath()
        {
            if (Paths == null || Paths.Length == 0 || _pathIndex < 0 || _pathIndex >= Paths.Length)
            {
                return null;
            }

            return Paths[_pathIndex];
        }

        public bool SetFilePathsIndex(string season)
        {
            int selectedIndex = -1;
            if (!string.IsNullOrEmpty(season))
            {
                for (int i = 0; i < Paths.Length; i++)
                {
                    if (Path.GetFileName(Paths[i]).Equals(season, StringComparison.OrdinalIgnoreCase))
                    {
                        selectedIndex = i;
                        break;
                    }
                }
            }

            _pathIndex = selectedIndex;

            return selectedIndex >= 0;
        }

        public DataClass.RecommendedEquipment? GetHeroEquipmentFromName(string name)
        {
            return nameToHeroEquipmentMap.TryGetValue(name, out var hero) ? hero : null;
        }

        public List<Image>? GetImagesFromHeroEquipment(DataClass.RecommendedEquipment heroEquipment)
        {
            return EquipmentImageMap.TryGetValue(heroEquipment, out var images) ? images : null;
        }

        private void BuildMap()
        {
            nameToHeroEquipmentMap.Clear();
            foreach (DataClass.RecommendedEquipment heroEquipment in HeroEquipments)
            {
                nameToHeroEquipmentMap[heroEquipment.HeroName] = heroEquipment;
            }
        }

        public void Load()
        {
            OutputForm.Instance.WriteLineOutputMessage(LocalizationProvider.Get("EquipmentData.Msg.LoadStart"));
            LoadFromJson();
            LoadEquipmentImages();
            BuildMap();
            OutputForm.Instance.WriteLineOutputMessage(LocalizationProvider.Get("EquipmentData.Msg.LoadCompleted"));
        }

        public void Save()
        {
            string? currentSeasonPath = GetCurrentSeasonPath();
            if (string.IsNullOrEmpty(currentSeasonPath))
            {
                OutputForm.Instance.WriteLineOutputMessage(LocalizationProvider.Get("EquipmentData.Msg.SaveNoSeasonPath"));
                return;
            }

            string filePath = Path.Combine(currentSeasonPath, "EquipmentData.json");

            try
            {
                // GetDirectoryName 在路径无目录部分时返回 null，此处用文件名兜底，保证目录一定可创建
                string? directory = Path.GetDirectoryName(filePath);
                Directory.CreateDirectory(directory ?? Path.GetDirectoryName(Path.GetFullPath(filePath)) ?? AppDomain.CurrentDomain.BaseDirectory);

                // 创建包装对象
                EquipmentDataFile dataFile = new EquipmentDataFile
                {
                    UpdateTime = _lastUpdateTime,
                    Data = HeroEquipments.ToDictionary(he => he.HeroName, he => he.Equipments)
                };

                JsonSerializerOptions options = new JsonSerializerOptions
                {
                    WriteIndented = true,
                    Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
                };
                string json = JsonSerializer.Serialize(dataFile, options);
                // 原子写入：避免写入过程中崩溃/断电留下半截 JSON
                SafeJsonFileWriter.WriteAllText(filePath, json);
                OutputForm.Instance.WriteLineOutputMessage(LocalizationProvider.Get("EquipmentData.Msg.Saved", dataFile.Data.Count, filePath));
            }
            catch (Exception ex)
            {
                MessageBox.Show(LocalizationProvider.Get("EquipmentData.Msg.SaveFailed", filePath, ex.Message),
                               LocalizationProvider.Get("EquipmentData.MsgTitle.SaveFailed"), MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }

        public void ReLoad()
        {
            OutputForm.Instance.WriteLineOutputMessage(LocalizationProvider.Get("EquipmentData.Msg.Reloading"));
            ReleaseEquipmentImages();
            HeroEquipments.Clear();
            EquipmentImageMap.Clear();
            Load();
        }

        public void UpdateDataFromCrawling(List<DataClass.RecommendedEquipment> crawledData, string targetSeason)
        {
            if (crawledData == null)
            {
                OutputForm.Instance.WriteLineOutputMessage(LocalizationProvider.Get("EquipmentData.Msg.CrawlDataNull"));
                return;
            }

            // FirstOrDefault 未命中时返回 null，由下方 IsNullOrEmpty 卫语句拦截，语义不变
            string? targetSeasonPath = Paths.FirstOrDefault(path =>
                string.Equals(Path.GetFileName(path), targetSeason, StringComparison.OrdinalIgnoreCase));
            if (string.IsNullOrEmpty(targetSeasonPath))
            {
                throw new InvalidOperationException($"找不到网络推荐数据的目标赛季目录：{targetSeason}");
            }

            OutputForm.Instance.WriteLineOutputMessage(LocalizationProvider.Get("EquipmentData.Msg.CrawlReceived", crawledData.Count));

            // 网络数据源使用云顶装备命名，写入前先翻译成目标赛季目录使用的名称，
            // 否则金铲铲目录会出现找不到装备图片、装备详情查不到的问题。
            List<DataClass.RecommendedEquipment> localizedData = LocalizeEquipmentNames(crawledData, targetSeasonPath);

            DateTime updateTime = DateTime.Now;
            EquipmentDataFile dataFile = new EquipmentDataFile
            {
                UpdateTime = updateTime,
                Data = localizedData.ToDictionary(item => item.HeroName, item => item.Equipments)
            };
            JsonSerializerOptions options = new JsonSerializerOptions
            {
                WriteIndented = true,
                Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
            };
            string filePath = Path.Combine(targetSeasonPath, "EquipmentData.json");
            // 原子写入：避免写入过程中崩溃/断电留下半截 JSON
            SafeJsonFileWriter.WriteAllText(filePath, JsonSerializer.Serialize(dataFile, options));

            if (string.Equals(GetCurrentSeasonPath(), targetSeasonPath, StringComparison.OrdinalIgnoreCase))
            {
                HeroEquipments = localizedData;
                _lastUpdateTime = updateTime;
            }

            OutputForm.Instance.WriteLineOutputMessage(LocalizationProvider.Get("EquipmentData.Msg.SavedToSeason", targetSeason, filePath));
        }

        /// <summary>
        /// 把网络数据源（云顶）的装备名解析成目标赛季目录使用的名称。
        /// 解析链为“表A 数据源写法 → 软件标准名 → 表B 平台本地化”，见 <see cref="GameNameResolver"/>。
        /// 返回新的对象列表，不修改调用方传入的爬取结果。
        /// </summary>
        /// <param name="crawledData">爬取到的原始推荐装备数据</param>
        /// <param name="seasonDirectory">目标赛季目录</param>
        private static List<DataClass.RecommendedEquipment> LocalizeEquipmentNames(
            IEnumerable<DataClass.RecommendedEquipment> crawledData,
            string seasonDirectory)
        {
            return crawledData
                .Select(item => new DataClass.RecommendedEquipment
                {
                    HeroName = item.HeroName,
                    Equipments = (item.Equipments ?? new List<string>())
                        .Select(equipmentName => GameNameResolver.LocalizeEquipment(seasonDirectory, equipmentName))
                        .ToList()
                })
                .ToList();
        }

        /// <summary>
        /// 获取数据最后更新时间
        /// </summary>
        public DateTime GetLastUpdateTime()
        {
            return _lastUpdateTime;
        }

        /// <summary>
        /// 检查数据是否需要更新
        /// </summary>
        /// <param name="hours">更新间隔小时数</param>
        /// <returns>true 表示需要更新</returns>
        public bool NeedsUpdate(int hours = 12)
        {
            if (_lastUpdateTime == DateTime.MinValue)
            {
                return true;
            }

            if (HeroEquipments.Any(item => IsRawApiKey(item.HeroName)))
            {
                return true;
            }

            return (DateTime.Now - _lastUpdateTime).TotalHours >= hours;
        }

        private static bool IsRawApiKey(string value)
        {
            return !string.IsNullOrWhiteSpace(value) &&
                   (value.StartsWith("DA_", StringComparison.OrdinalIgnoreCase) ||
                    value.StartsWith("TFT", StringComparison.OrdinalIgnoreCase));
        }

        private void LoadFromJson()
        {
            HeroEquipments.Clear();

            // 更新时间必须按赛季目录独立：切换赛季时如果沿用上一个赛季的时间戳，
            // 新赛季会被误判为“刚刚更新过”而跳过联网更新（甚至把旧时间戳写进新赛季文件）。
            _lastUpdateTime = DateTime.MinValue;

            string? currentSeasonPath = GetCurrentSeasonPath();
            if (string.IsNullOrEmpty(currentSeasonPath))
            {
                OutputForm.Instance.WriteLineOutputMessage(LocalizationProvider.Get("EquipmentData.Msg.LoadNoSeasonPath"));
                return;
            }

            string filePath = Path.Combine(currentSeasonPath, "EquipmentData.json");

            try
            {
                if (!File.Exists(filePath))
                {
                    // 推荐装备数据不再随程序分发，首次启动（或首次选中某个可联网赛季）时文件必然不存在。
                    // 这里先写一个空文件占位（UpdateTime 为最小值，等价于“从未更新”），
                    // 随后的联网更新会立即把它填成真实数据。
                    OutputForm.Instance.WriteLineOutputMessage(LocalizationProvider.Get("EquipmentData.Msg.NotGeneratedYet", Path.GetFileName(currentSeasonPath)));
                    Save();
                    return;
                }

                string json = File.ReadAllText(filePath);
                if (string.IsNullOrWhiteSpace(json))
                {
                    OutputForm.Instance.WriteLineOutputMessage(LocalizationProvider.Get("EquipmentData.Msg.FileEmpty", filePath));
                    return;
                }

                // 反序列化可能返回 null，此处与下方 dataFile 字段校验保持一致：记录日志后直接返回
                EquipmentDataFile? dataFile = JsonSerializer.Deserialize<EquipmentDataFile>(json);
                if (dataFile == null)
                {
                    LogTool.Log($"[HeroEquipmentDataService] LoadFromJson 装备推荐数据反序列化结果为 null：{filePath}");
                    Debug.WriteLine($"[HeroEquipmentDataService] LoadFromJson 装备推荐数据反序列化结果为 null：{filePath}");
                    OutputForm.Instance.WriteLineOutputMessage(LocalizationProvider.Get("EquipmentData.Msg.FileNoValidData", filePath));
                    return;
                }
                if (dataFile.Data == null || dataFile.Data.Count == 0)
                {
                    OutputForm.Instance.WriteLineOutputMessage(LocalizationProvider.Get("EquipmentData.Msg.FileNoDataField", filePath));
                    return;
                }

                HeroEquipments = dataFile.Data
                    .Select(kvp => new DataClass.RecommendedEquipment { HeroName = kvp.Key, Equipments = kvp.Value })
                    .ToList();
                _lastUpdateTime = dataFile.UpdateTime;
                OutputForm.Instance.WriteLineOutputMessage(LocalizationProvider.Get("EquipmentData.Msg.Loaded", filePath, HeroEquipments.Count, _lastUpdateTime));

                // 历史数据里可能残留旧版原样写入的云端装备名（例如 "K/DA纹章"），
                // 加载时统一规范化为本地名称并回写，避免按名找不到装备图片与装备详情。
                if (NormalizeLoadedEquipmentNames(currentSeasonPath))
                {
                    PersistEquipmentData(currentSeasonPath, dataFile.UpdateTime);
                    OutputForm.Instance.WriteLineOutputMessage(LocalizationProvider.Get("EquipmentData.Msg.NamesNormalized"));
                }
            }
            catch (Exception ex)
            {
                MessageBox.Show(LocalizationProvider.Get("EquipmentData.Msg.LoadFailed", filePath, ex.Message),
                               LocalizationProvider.Get("EquipmentData.MsgTitle.LoadFailed"), MessageBoxButtons.OK, MessageBoxIcon.Error);
                HeroEquipments.Clear();
                Save();
            }
        }

        /// <summary>
        /// 把已加载的装备名规范化为当前赛季目录使用的名称；返回是否发生了替换。
        /// </summary>
        /// <param name="seasonPath">当前赛季目录</param>
        private bool NormalizeLoadedEquipmentNames(string seasonPath)
        {
            bool isChanged = false;
            foreach (DataClass.RecommendedEquipment heroEquipment in HeroEquipments)
            {
                if (heroEquipment.Equipments == null)
                {
                    continue;
                }

                if (GameNameResolver.TryNormalizeAllEquipment(seasonPath, heroEquipment.Equipments))
                {
                    isChanged = true;
                }
            }

            return isChanged;
        }

        /// <summary>
        /// 把内存中的装备数据回写为数据文件，并保留原有更新时间。
        /// 不能复用 Save()：它会刷新 _lastUpdateTime，导致接下来一整个更新周期内都不再联网刷新。
        /// </summary>
        /// <param name="seasonPath">目标赛季目录</param>
        /// <param name="updateTime">原文件中的更新时间</param>
        private void PersistEquipmentData(string seasonPath, DateTime updateTime)
        {
            try
            {
                EquipmentDataFile dataFile = new EquipmentDataFile
                {
                    UpdateTime = updateTime,
                    Data = HeroEquipments.ToDictionary(item => item.HeroName, item => item.Equipments)
                };
                JsonSerializerOptions options = new JsonSerializerOptions
                {
                    WriteIndented = true,
                    Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
                };
                SafeJsonFileWriter.WriteAllText(
                    Path.Combine(seasonPath, "EquipmentData.json"),
                    JsonSerializer.Serialize(dataFile, options));
            }
            catch (Exception ex)
            {
                // 回写失败不影响本次加载：内存里已经是规范化后的名称，只是磁盘上暂时仍是旧名
                Debug.WriteLine($"[HeroEquipmentDataService] 规范化后的装备数据回写失败：{ex.Message}");
                LogTool.Log($"[HeroEquipmentDataService] 规范化后的装备数据回写失败：{ex.Message}");
            }
        }

        private void LoadEquipmentImages()
        {
            ReleaseEquipmentImages();
            EquipmentImageMap.Clear();
            string? currentSeasonPath = GetCurrentSeasonPath();
            if (string.IsNullOrEmpty(currentSeasonPath))
            {
                return;
            }

            string imagesFolderPath = Path.Combine(currentSeasonPath, "EquipmentImages");
            if (!Directory.Exists(imagesFolderPath))
            {
                OutputForm.Instance.WriteLineOutputMessage(LocalizationProvider.Get("EquipmentData.Msg.ImageFolderMissing", imagesFolderPath));
                return;
            }

            StringBuilder errors = new StringBuilder();
            foreach (var heroEquipment in HeroEquipments)
            {
                var imageListForHero = new List<Image>();
                foreach (var equipmentName in heroEquipment.Equipments)
                {
                    try
                    {
                        string imagePath = ResolveEquipmentImagePath(imagesFolderPath, currentSeasonPath, equipmentName);
                        imageListForHero.Add(LoadImageCopy(imagePath));
                    }
                    catch
                    {
                        errors.AppendLine(LocalizationProvider.Get("EquipmentData.Msg.ImageMissing", equipmentName));
                        imageListForHero.Add(new Bitmap(64, 64));
                    }
                }
                EquipmentImageMap[heroEquipment] = imageListForHero;
            }

            if (errors.Length > 0)
            {
                string header = LocalizationProvider.Get("EquipmentData.Msg.ImageLoadHeader", imagesFolderPath);
                MessageBox.Show($"{header}{errors.ToString()}", LocalizationProvider.Get("EquipmentData.MsgTitle.ImageLoadFailed"), MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }

            OutputForm.Instance.WriteLineOutputMessage(LocalizationProvider.Get("EquipmentData.Msg.ImageMapBuilt", EquipmentImageMap.Count));
        }

        /// <summary>
        /// 解析装备图片路径：优先按装备名直接命中；未命中时再走一次名称解析（表A → 表B），
        /// 兼容数据文件里残留的数据源写法（如 K/DA纹章）或云顶命名。
        /// </summary>
        /// <param name="imagesFolderPath">赛季目录下的装备图片文件夹</param>
        /// <param name="seasonDirectory">赛季目录，用于读取平台名称对照表</param>
        /// <param name="equipmentName">数据文件中的装备名</param>
        private static string ResolveEquipmentImagePath(
            string imagesFolderPath,
            string seasonDirectory,
            string equipmentName)
        {
            string imagePath = Path.Combine(imagesFolderPath, $"{equipmentName}.png");
            if (File.Exists(imagePath))
            {
                return imagePath;
            }

            string localizedName = GameNameResolver.LocalizeEquipment(seasonDirectory, equipmentName);
            if (!string.Equals(localizedName, equipmentName, StringComparison.Ordinal))
            {
                string localizedImagePath = Path.Combine(imagesFolderPath, $"{localizedName}.png");
                if (File.Exists(localizedImagePath))
                {
                    return localizedImagePath;
                }
            }

            return imagePath;
        }

        /// <summary>
        /// 从文件加载图片副本，避免 Image.FromFile 持续锁定源文件。
        /// </summary>
        private static Bitmap LoadImageCopy(string filePath)
        {
            using Image source = Image.FromFile(filePath);
            return new Bitmap(source);
        }

        /// <summary>
        /// 释放装备推荐映射中的所有图片。
        /// </summary>
        private void ReleaseEquipmentImages()
        {
            foreach (List<Image> images in EquipmentImageMap.Values)
            {
                foreach (Image image in images)
                {
                    image.Dispose();
                }

                images.Clear();
            }
        }
    }
}
