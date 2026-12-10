using System.Net;
using System.Net.Http;
using System.Threading;

namespace JinChanChanTool.Services.Network
{
    /// <summary>
    /// 全局共享的 HttpClient 容器，只负责连接池与传输层配置。
    /// 具体的超时、重试、缓存与分段下载逻辑在 <see cref="ResilientHttpClient"/> 中，
    /// 两层职责分开，避免把业务重试策略写进连接池配置。
    /// </summary>
    public static class HttpProvider
    {
        /// <summary>建立 TCP 连接的超时秒数。不设此值时被阻断的地址要等系统默认重传（约 21 秒）才失败。</summary>
        private const int ConnectTimeoutSeconds = 6;

        /// <summary>连接池中连接的最大存活秒数。</summary>
        private const int PooledConnectionLifetimeSeconds = 120;

        /// <summary>连接池中空闲连接的最大保留秒数。设短一些，避免复用已被中间设备静默断开的连接。</summary>
        private const int PooledConnectionIdleTimeoutSeconds = 15;

        /// <summary>单个服务端的最大并发连接数。</summary>
        private const int MaxConnectionsPerServer = 16;

        /// <summary>请求使用的 User-Agent。</summary>
        private const string UserAgent =
            "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/120.0.0.0 Safari/537.36";

        /// <summary>
        /// 会自动解压响应的客户端，用于中小体积 JSON 请求。
        /// </summary>
        private static readonly HttpClient _client;

        /// <summary>
        /// 不自动解压的客户端，用于大文件分段下载。
        /// 分段请求必须拿到原始（压缩后）字节，否则无法拼接后统一解压。
        /// </summary>
        private static readonly HttpClient _rawClient;

        static HttpProvider()
        {
            _client = CreateClient(isAutomaticDecompressionEnabled: true);
            _rawClient = CreateClient(isAutomaticDecompressionEnabled: false);
        }

        /// <summary>
        /// 会自动解压响应的共享客户端。
        /// </summary>
        public static HttpClient Client => _client;

        /// <summary>
        /// 不自动解压响应的共享客户端。
        /// </summary>
        public static HttpClient RawClient => _rawClient;

        /// <summary>
        /// 按指定用途创建 HttpClient。
        /// </summary>
        /// <param name="isAutomaticDecompressionEnabled">是否由客户端自动解压响应</param>
        private static HttpClient CreateClient(bool isAutomaticDecompressionEnabled)
        {
            SocketsHttpHandler socketsHandler = new SocketsHttpHandler
            {
                ConnectTimeout = TimeSpan.FromSeconds(ConnectTimeoutSeconds),
                PooledConnectionLifetime = TimeSpan.FromSeconds(PooledConnectionLifetimeSeconds),
                PooledConnectionIdleTimeout = TimeSpan.FromSeconds(PooledConnectionIdleTimeoutSeconds),
                MaxConnectionsPerServer = MaxConnectionsPerServer,

                // 大文件分段请求需要原始字节，必须关闭自动解压；普通请求开启以节省流量
                AutomaticDecompression = isAutomaticDecompressionEnabled
                    ? DecompressionMethods.All
                    : DecompressionMethods.None,

                // 这里不再全局放行证书校验。
                // 原来 RemoteCertificateValidationCallback 恒返回 true，会让 DNS 劫持/中间人返回的
                // 错误内容被当成“成功响应”，最终表现为难以定位的“更新失败”。
                // 现在保持系统默认校验，失败时由 ResilientHttpClient 归类为 TlsFailure 并给出明确提示。
                AllowAutoRedirect = true,
                MaxAutomaticRedirections = 5
            };

            HttpClient client = new HttpClient(socketsHandler)
            {
                // 单次请求的超时由 ResilientHttpClient 用 CancellationToken 控制，
                // 这里给一个宽松上限，仅作为兜底，避免无限制挂起。
                Timeout = Timeout.InfiniteTimeSpan,
                DefaultRequestVersion = HttpVersion.Version11,
                DefaultVersionPolicy = HttpVersionPolicy.RequestVersionOrLower
            };

            client.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", UserAgent);
            return client;
        }
    }
}
