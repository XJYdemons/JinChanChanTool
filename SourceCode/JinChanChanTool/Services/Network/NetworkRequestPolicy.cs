namespace JinChanChanTool.Services.Network
{
    /// <summary>
    /// 单个数据接口的请求策略（尝试次数、单次超时、退避间隔）。
    /// 集中定义，避免各爬取服务各自散落不同的超时与重试数字。
    /// 注意：并发数属于各爬取服务自身的业务决策，不放在这里。
    /// </summary>
    public sealed class NetworkRequestPolicy
    {
        /// <summary>
        /// 小体积统计接口（英雄列表、阵容统计、阵容详情、英雄出装）。
        /// 实测单请求 1~3 秒，给 12 秒单次超时已足够宽松。
        /// </summary>
        public static readonly NetworkRequestPolicy SmallStatistics = new NetworkRequestPolicy(
            maxAttempts: 3,
            perAttemptTimeoutSeconds: 12,
            initialRetryDelayMilliseconds: 1500);

        /// <summary>
        /// 中等体积统计接口（阵容基础数据，约 74KB）。
        /// </summary>
        public static readonly NetworkRequestPolicy MediumStatistics = new NetworkRequestPolicy(
            maxAttempts: 3,
            perAttemptTimeoutSeconds: 20,
            initialRetryDelayMilliseconds: 2000);

        /// <summary>
        /// 静态翻译表（大文件，走分段下载）。
        /// 单次超时放宽，但分段后每段都很小，实际不会用满。
        /// </summary>
        public static readonly NetworkRequestPolicy LargeStaticData = new NetworkRequestPolicy(
            maxAttempts: 2,
            perAttemptTimeoutSeconds: 30,
            initialRetryDelayMilliseconds: 2000);

        private NetworkRequestPolicy(int maxAttempts, int perAttemptTimeoutSeconds, int initialRetryDelayMilliseconds)
        {
            MaxAttempts = maxAttempts;
            PerAttemptTimeoutSeconds = perAttemptTimeoutSeconds;
            InitialRetryDelayMilliseconds = initialRetryDelayMilliseconds;
        }

        /// <summary>
        /// 最多尝试次数（含首次）。
        /// </summary>
        public int MaxAttempts { get; }

        /// <summary>
        /// 单次尝试的超时秒数。
        /// </summary>
        public int PerAttemptTimeoutSeconds { get; }

        /// <summary>
        /// 首次重试前的等待毫秒数，后续按尝试次数线性递增。
        /// </summary>
        public int InitialRetryDelayMilliseconds { get; }

        /// <summary>
        /// 计算第 N 次重试前应等待的毫秒数（线性退避）。
        /// </summary>
        /// <param name="retryIndex">第几次重试，从 1 开始</param>
        public int GetRetryDelayMilliseconds(int retryIndex)
        {
            int normalizedIndex = retryIndex < 1 ? 1 : retryIndex;
            return InitialRetryDelayMilliseconds * normalizedIndex;
        }
    }
}
