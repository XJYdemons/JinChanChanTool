using System.Diagnostics;

namespace JinChanChanTool.Services.Localization
{
    /// <summary>
    /// 全局本地化入口。
    /// 主程序启动时把已经加载好的本地化服务注入这里，供以下两类代码取用户可见文案：
    /// 1. 静态类（例如 <see cref="Network.ResilientHttpClient"/>），它们没有构造函数可以接收依赖；
    /// 2. 由其它服务在内部 new 出来的服务实例（例如 <see cref="RecommendedEquipment.DynamicGameDataService"/>）。
    /// 未注入时返回键名本身，与 <see cref="LocalizationService.Get(string)"/> 的兜底行为一致，不会抛异常，
    /// 因此单元测试或更新子进程这类没有初始化本地化的场景也能安全调用。
    /// 注入发生在 Program.Main 中，早于任何后台更新任务，之后只读不写，不存在并发写问题。
    /// </summary>
    public static class LocalizationProvider
    {
        /// <summary>
        /// 当前生效的本地化服务；未注入时为 null。
        /// volatile：注入在主线程、读取可能发生在后台更新线程。
        /// </summary>
        private static volatile ILocalizationService? _localizationService;

        /// <summary>
        /// 是否已经注入本地化服务。
        /// </summary>
        public static bool IsInitialized => _localizationService != null;

        /// <summary>
        /// 注入本地化服务。重复注入时以最后一次为准，便于切换语言后重新注入。
        /// </summary>
        /// <param name="localizationService">已加载语言文件的本地化服务</param>
        public static void Initialize(ILocalizationService localizationService)
        {
            if (localizationService == null)
            {
                Debug.WriteLine("[LocalizationProvider] 传入的本地化服务为 null，已忽略。");
                return;
            }

            _localizationService = localizationService;
        }

        /// <summary>
        /// 按键取文案。
        /// </summary>
        /// <param name="key">翻译键</param>
        /// <returns>翻译文本；未注入或缺少该键时返回键名本身</returns>
        public static string Get(string key)
        {
            ILocalizationService? service = _localizationService;
            if (service == null || string.IsNullOrEmpty(key))
            {
                return key ?? string.Empty;
            }

            return service.Get(key);
        }

        /// <summary>
        /// 按键取文案并填充占位符。
        /// </summary>
        /// <param name="key">翻译键</param>
        /// <param name="args">格式化参数</param>
        /// <returns>格式化后的文本；未注入或格式化失败时返回原始模板</returns>
        public static string Get(string key, params object[] args)
        {
            ILocalizationService? service = _localizationService;
            if (service == null || string.IsNullOrEmpty(key))
            {
                return key ?? string.Empty;
            }

            return service.Get(key, args);
        }
    }
}
