using JinChanChanTool.DataClass;
using JinChanChanTool.Forms;
using JinChanChanTool.Services.DataServices.Interface;
using JinChanChanTool.Services.LineupCrawling;
using JinChanChanTool.Services.RecommendedEquipment;
using JinChanChanTool.Services.RecommendedEquipment.Interface;
using System.Collections.Concurrent;
using System.Diagnostics;
using JinChanChanTool.Services.Localization;

namespace JinChanChanTool.Services.DataServices
{
    /// <summary>
    /// 自动更新服务实现类
    /// 负责在应用启动时检查并后台更新推荐装备和阵容数据。
    /// 所有网络请求已改为直连官方域名并带分类重试、分段下载与本地缓存；
    /// 写盘前会经过数据质量闸门，残缺数据不会覆盖已有数据。
    /// </summary>
    public class AutoUpdateService : IAutoUpdateService
    {
        private readonly IManualSettingsService _manualSettingsService;
        private readonly IAutomaticSettingsService _automaticSettingsService;
        private readonly IHeroEquipmentDataService _heroEquipmentDataService;
        private readonly IRecommendedLineUpService _recommendedLineUpService;
        private readonly ILineUpCodeDictionaryService _lineUpCodeDictionaryService;
        private readonly ConcurrentDictionary<string, Task<bool>> _lineUpCodeDictionaryTasks = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>
        /// 构造函数
        /// </summary>
        public AutoUpdateService(
            IManualSettingsService manualSettingsService,
            IAutomaticSettingsService automaticSettingsService,
            IHeroEquipmentDataService heroEquipmentDataService,
            IRecommendedLineUpService recommendedLineUpService,
            ILineUpCodeDictionaryService lineUpCodeDictionaryService)
        {
            _manualSettingsService = manualSettingsService;
            _automaticSettingsService = automaticSettingsService;
            _heroEquipmentDataService = heroEquipmentDataService;
            _recommendedLineUpService = recommendedLineUpService;
            _lineUpCodeDictionaryService = lineUpCodeDictionaryService;
        }

        /// <summary>
        /// 检查并在后台更新数据（如果需要）
        /// </summary>
        public async Task CheckAndUpdateAsync()
        {
            string selectedSeason = _automaticSettingsService.CurrentConfig.SelectedSeason;
            string mainSeason = _automaticSettingsService.CurrentConfig.MainSeason;

            // 主赛季按“赛季组”判定：S19_云顶 与 S19_金铲铲 都属于主赛季 S19，
            // 两者都能联网更新，但各自只写自己目录下的数据。
            if (!SeasonIdentity.IsMainSeason(selectedSeason, mainSeason))
            {
                OutputForm.Instance.WriteLineOutputMessage(LocalizationProvider.Get("RecommendUpdate.Msg.NonMainSeason", selectedSeason));
                _ = EnsureLineUpCodeDictionaryAsync(selectedSeason);
                return;
            }

            // 联网更新的目标目录始终是“当前选中的赛季目录”，而不是主赛季组名。
            string targetSeason = selectedSeason;

            // 检查是否需要更新装备数据
            bool needsEquipmentUpdate = _manualSettingsService.CurrentConfig.IsAutomaticUpdateEquipment &&
                                        _heroEquipmentDataService.NeedsUpdate(_manualSettingsService.CurrentConfig.UpdateEquipmentInterval);

            // 检查是否需要更新阵容数据
            bool needsLineupUpdate = _manualSettingsService.CurrentConfig.IsAutomaticUpdateLineup &&
                                     _recommendedLineUpService.NeedsUpdate(_manualSettingsService.CurrentConfig.UpdateLineupInterval);

            bool needsLineUpCodeDictionaryUpdate = _lineUpCodeDictionaryService.NeedsUpdate(targetSeason);
            // 如果都不需要更新，直接返回
            if (!needsEquipmentUpdate && !needsLineupUpdate && !needsLineUpCodeDictionaryUpdate)
            {
                OutputForm.Instance.WriteLineOutputMessage(LocalizationProvider.Get("RecommendUpdate.Msg.AllUpToDate"));
                return;
            }

            // 在后台异步更新
            _ = Task.Run(async () =>
            {
                try
                {
                    if (needsLineUpCodeDictionaryUpdate)
                    {
                        await EnsureLineUpCodeDictionaryAsync(targetSeason);
                    }

                    if (needsEquipmentUpdate || needsLineupUpdate)
                    {
                        // 装备与阵容共用同一个动态数据服务实例：初始化成功后只做一次，
                        // 避免重复下载全量翻译数据并减少一次超时机会。
                        DynamicGameDataService dynamicGameDataService = new DynamicGameDataService();

                        if (needsEquipmentUpdate)
                        {
                            await UpdateEquipmentDataAsync(targetSeason, dynamicGameDataService);
                        }

                        if (needsLineupUpdate)
                        {
                            await UpdateLineupDataAsync(targetSeason, dynamicGameDataService);
                        }
                    }
                }
                catch (Exception ex)
                {
                    // 静默失败，仅记录日志
                    OutputForm.Instance.WriteLineOutputMessage(LocalizationProvider.Get("RecommendUpdate.Msg.BackgroundFailed", ex.Message));
                    LogTool.Log($"[AutoUpdateService] 后台更新失败：{ex.Message}");
                }
            });

            // 立即返回，不阻塞启动流程
            OutputForm.Instance.WriteLineOutputMessage(LocalizationProvider.Get("RecommendUpdate.Msg.BackgroundStarted", targetSeason));
        }

        /// <summary>
        /// 确保指定赛季的阵容码字典存在，沿用动态游戏数据服务的网络请求链路与缓存。
        /// </summary>
        public Task<bool> EnsureLineUpCodeDictionaryAsync(string season)
        {
            if (_lineUpCodeDictionaryService.LoadSeasonDictionary(season))
            {
                return Task.FromResult(true);
            }

            Task<bool> task = _lineUpCodeDictionaryTasks.GetOrAdd(season, DownloadLineUpCodeDictionaryAsync);
            _ = task.ContinueWith(completedTask =>
            {
                if (_lineUpCodeDictionaryTasks.TryGetValue(season, out Task<bool>? currentTask) &&
                    ReferenceEquals(currentTask, completedTask))
                {
                    _lineUpCodeDictionaryTasks.TryRemove(season, out _);
                }
            }, TaskScheduler.Default);
            return task;
        }

        private async Task<bool> DownloadLineUpCodeDictionaryAsync(string targetSeason)
        {
            try
            {
                OutputForm.Instance.WriteLineOutputMessage(LocalizationProvider.Get("RecommendUpdate.Msg.LineUpCodeStart", targetSeason));

                DynamicGameDataService dynamicGameDataService = new DynamicGameDataService();
                IReadOnlyDictionary<string, string> codeToName =
                    await dynamicGameDataService.GetLineUpCodeToNameAsync(targetSeason);

                bool updated = _lineUpCodeDictionaryService.UpdateDataFromCrawling(targetSeason, codeToName);
                if (updated)
                {
                    OutputForm.Instance.WriteLineOutputMessage(LocalizationProvider.Get("RecommendUpdate.Msg.LineUpCodeSucceeded", targetSeason, _lineUpCodeDictionaryService.CodeToName.Count));
                }
                else
                {
                    OutputForm.Instance.WriteLineOutputMessage(LocalizationProvider.Get("RecommendUpdate.Msg.LineUpCodeEmpty", targetSeason));
                }

                return updated;
            }
            catch (Exception ex)
            {
                OutputForm.Instance.WriteLineOutputMessage(LocalizationProvider.Get("RecommendUpdate.Msg.LineUpCodeFailed", targetSeason, ex.Message));
                LogTool.Log($"[AutoUpdateService] 阵容码字典更新失败：{targetSeason}，{ex.Message}");
                return false;
            }
        }

        /// <summary>
        /// 更新装备数据
        /// </summary>
        /// <param name="targetSeason">目标赛季目录名</param>
        /// <param name="dynamicGameDataService">与其他更新步骤共用的动态数据服务</param>
        private async Task UpdateEquipmentDataAsync(string targetSeason, DynamicGameDataService dynamicGameDataService)
        {
            try
            {
                OutputForm.Instance.WriteLineOutputMessage(LocalizationProvider.Get("RecommendUpdate.Msg.EquipmentStart"));

                // 动态数据服务在多次更新间共用，InitializeAsync 内部已初始化时直接返回
                await dynamicGameDataService.InitializeAsync();

                // 目标赛季恒等于当前选中赛季（见 CheckAndUpdateAsync），
                // 因此内存中的数据就是“上一次的推荐装备”，可用于抓取失败时继承。
                IReadOnlyDictionary<string, List<string>> previousEquipments = _heroEquipmentDataService.HeroEquipments
                    .Where(item => !string.IsNullOrWhiteSpace(item.HeroName) && item.Equipments != null)
                    .GroupBy(item => item.HeroName)
                    .ToDictionary(group => group.Key, group => group.First().Equipments);

                CrawlingService crawlingService = new CrawlingService(dynamicGameDataService, previousEquipments);

                // 创建进度报告器
                Progress<Tuple<int, string>> progress = new Progress<Tuple<int, string>>(tuple =>
                {
                    OutputForm.Instance.WriteLineOutputMessage(LocalizationProvider.Get("RecommendUpdate.Msg.EquipmentProgress", tuple.Item2, tuple.Item1));
                });

                // 执行爬取
                List<DataClass.RecommendedEquipment> crawledData = await crawlingService.GetEquipmentsAsync(progress);

                int existingCount = _heroEquipmentDataService.HeroEquipments.Count;
                if (!UpdateDataValidator.IsEquipmentUpdateAcceptable(crawledData, existingCount, out string reason))
                {
                    OutputForm.Instance.WriteLineOutputMessage(LocalizationProvider.Get("RecommendUpdate.Msg.EquipmentRejected", reason));
                    LogTool.Log($"[AutoUpdateService] 装备数据未通过质量闸门：{reason}（旧数据 {existingCount} 条）");
                    return;
                }

                _heroEquipmentDataService.UpdateDataFromCrawling(crawledData, targetSeason);

                // 重新加载数据使其立即生效
                if (string.Equals(
                        _automaticSettingsService.CurrentConfig.SelectedSeason,
                        targetSeason,
                        StringComparison.OrdinalIgnoreCase))
                {
                    _heroEquipmentDataService.ReLoad();
                }

                OutputForm.Instance.WriteLineOutputMessage(LocalizationProvider.Get("RecommendUpdate.Msg.EquipmentSucceeded", crawledData.Count));
            }
            catch (Exception ex)
            {
                OutputForm.Instance.WriteLineOutputMessage(LocalizationProvider.Get("RecommendUpdate.Msg.EquipmentFailed", ex.Message));
                LogTool.Log($"[AutoUpdateService] 装备数据更新失败：{ex.Message}");
            }
        }

        /// <summary>
        /// 更新阵容数据
        /// </summary>
        /// <param name="targetSeason">目标赛季目录名</param>
        /// <param name="dynamicGameDataService">与其他更新步骤共用的动态数据服务</param>
        private async Task UpdateLineupDataAsync(string targetSeason, DynamicGameDataService dynamicGameDataService)
        {
            try
            {
                OutputForm.Instance.WriteLineOutputMessage(LocalizationProvider.Get("RecommendUpdate.Msg.LineupStart"));

                // 动态数据服务在多次更新间共用，InitializeAsync 内部已初始化时直接返回
                await dynamicGameDataService.InitializeAsync();

                LineupCrawlingService lineupCrawlingService = new LineupCrawlingService(dynamicGameDataService, targetSeason);

                // 创建进度报告器
                Progress<Tuple<int, string>> progress = new Progress<Tuple<int, string>>(tuple =>
                {
                    OutputForm.Instance.WriteLineOutputMessage(LocalizationProvider.Get("RecommendUpdate.Msg.LineupProgress", tuple.Item2, tuple.Item1));
                });

                // 执行爬取
                List<RecommendedLineUp> crawledLineups = await lineupCrawlingService.GetRecommendedLineUpsAsync(progress);

                if (lineupCrawlingService.DetailFailureCount > 0)
                {
                    OutputForm.Instance.WriteLineOutputMessage(LocalizationProvider.Get("RecommendUpdate.Msg.LineupDetailPartial", lineupCrawlingService.DetailFailureCount));
                }

                int existingCount = _recommendedLineUpService.GetCount();
                if (!UpdateDataValidator.IsLineupUpdateAcceptable(crawledLineups, existingCount, out string reason))
                {
                    OutputForm.Instance.WriteLineOutputMessage(LocalizationProvider.Get("RecommendUpdate.Msg.LineupRejected", reason));
                    LogTool.Log($"[AutoUpdateService] 阵容数据未通过质量闸门：{reason}（旧数据 {existingCount} 条）");
                    return;
                }

                int addedCount = _recommendedLineUpService.UpdateDataFromCrawling(crawledLineups, targetSeason);

                // 重新加载数据使其立即生效
                if (string.Equals(
                        _automaticSettingsService.CurrentConfig.SelectedSeason,
                        targetSeason,
                        StringComparison.OrdinalIgnoreCase))
                {
                    _recommendedLineUpService.ReLoad();
                }

                OutputForm.Instance.WriteLineOutputMessage(LocalizationProvider.Get("RecommendUpdate.Msg.LineupSucceeded", addedCount));
            }
            catch (Exception ex)
            {
                OutputForm.Instance.WriteLineOutputMessage(LocalizationProvider.Get("RecommendUpdate.Msg.LineupFailed", ex.Message));
                LogTool.Log($"[AutoUpdateService] 阵容数据更新失败：{ex.Message}");
            }
        }
    }
}
