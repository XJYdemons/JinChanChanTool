using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Authentication;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using JinChanChanTool.Services.Localization;

namespace JinChanChanTool.Services.Network
{
    /// <summary>
    /// 网络请求的失败分类。
    /// 区分失败原因是为了让上层能给出可执行的提示（例如时钟/证书/源不可达），
    /// 而不是一律显示“连接失败”。
    /// </summary>
    public enum NetworkFailureKind
    {
        /// <summary>没有失败。</summary>
        None,

        /// <summary>单次请求超时（含响应体传输中途停滞）。</summary>
        Timeout,

        /// <summary>连接失败、连接被重置或读流中断。</summary>
        ConnectionFailed,

        /// <summary>TLS 证书校验失败，通常是 DNS 被劫持或中间人代理。</summary>
        TlsFailure,

        /// <summary>服务端返回 403，重试无意义。</summary>
        Forbidden,

        /// <summary>服务端返回 404，重试无意义。</summary>
        NotFound,

        /// <summary>服务端返回 5xx 或其它非预期状态码。</summary>
        ServerError,

        /// <summary>响应内容不是预期的 JSON（例如被劫持返回了 HTML 错误页）。</summary>
        InvalidContent,

        /// <summary>调用方主动取消。</summary>
        Cancelled
    }

    /// <summary>
    /// 一次网络文本请求的结果。
    /// 用结果对象而不是抛异常，是为了让“某个英雄/某个阵容失败”不影响整体流程，
    /// 同时把失败原因一路带到用户可见的输出里。
    /// </summary>
    public sealed class NetworkTextResult
    {
        private NetworkTextResult(string? content, NetworkFailureKind failureKind, string failureMessage, bool isFromCache)
        {
            Content = content;
            FailureKind = failureKind;
            FailureMessage = failureMessage;
            IsFromCache = isFromCache;
        }

        /// <summary>
        /// 响应正文；失败时为 null。
        /// </summary>
        public string? Content { get; }

        /// <summary>
        /// 失败分类。
        /// </summary>
        public NetworkFailureKind FailureKind { get; }

        /// <summary>
        /// 失败原因描述，可直接展示给用户。
        /// </summary>
        public string FailureMessage { get; }

        /// <summary>
        /// 内容是否来自本地缓存（说明本次网络请求没有成功）。
        /// </summary>
        public bool IsFromCache { get; }

        /// <summary>
        /// 是否拿到了可用内容（含缓存兜底）。
        /// </summary>
        public bool IsSuccess => Content != null;

        /// <summary>
        /// 构造成功结果。
        /// </summary>
        public static NetworkTextResult Success(string content, bool isFromCache)
        {
            return new NetworkTextResult(content, NetworkFailureKind.None, string.Empty, isFromCache);
        }

        /// <summary>
        /// 构造失败结果。
        /// </summary>
        public static NetworkTextResult Failure(NetworkFailureKind kind, string message)
        {
            return new NetworkTextResult(null, kind, message, false);
        }

        /// <summary>
        /// 把失败原因转成面向用户的中文提示。
        /// </summary>
        public string GetUserFacingMessage()
        {
            return FailureKind switch
            {
                NetworkFailureKind.Timeout => LocalizationProvider.Get("Network.Failure.Timeout"),
                NetworkFailureKind.ConnectionFailed => LocalizationProvider.Get("Network.Failure.ConnectionFailed"),
                NetworkFailureKind.TlsFailure => LocalizationProvider.Get("Network.Failure.TlsFailure"),
                NetworkFailureKind.Forbidden => LocalizationProvider.Get("Network.Failure.Forbidden"),
                NetworkFailureKind.NotFound => LocalizationProvider.Get("Network.Failure.NotFound"),
                NetworkFailureKind.ServerError => LocalizationProvider.Get("Network.Failure.ServerError"),
                NetworkFailureKind.InvalidContent => LocalizationProvider.Get("Network.Failure.InvalidContent"),
                NetworkFailureKind.Cancelled => LocalizationProvider.Get("Network.Failure.Cancelled"),
                _ => LocalizationProvider.Get("Network.Failure.Unknown")
            };
        }
    }

    /// <summary>
    /// 带“单次超时 + 分类重试 + 完整读取 + 本地缓存”的 HTTP 文本请求器。
    /// 设计要点：
    /// 1. 单次请求设置超时，避免一个卡住的请求拖到 HttpClient 全局超时；
    /// 2. 只有可恢复的错误才重试，403/404 立即放弃，避免白等；
    /// 3. 大文件（静态翻译表）优先整传，失败后退化为按 Range 分段下载，
    ///    这样“传一半卡死”只会丢掉一小段，而不是整次更新失败；
    /// 4. 所有请求失败时用本地缓存兜底，保证断网也能完成更新。
    /// </summary>
    public static class ResilientHttpClient
    {
        /// <summary>单次下载大文件时每段的字节数。实测整传会在 80KB 附近停滞，32KB 分段可稳定完成。</summary>
        private const int LargeFileChunkSizeBytes = 32 * 1024;

        /// <summary>单个分段的最大尝试次数。</summary>
        private const int ChunkMaxAttempts = 4;

        /// <summary>分段之间的退避基数（毫秒）。</summary>
        private const int ChunkRetryDelayMilliseconds = 500;

        /// <summary>允许的最大大文件字节数，防止异常的 Content-Range 把内存撑爆。</summary>
        private const long MaxLargeFileBytes = 32L * 1024L * 1024L;

        /// <summary>gzip 魔数的第一个字节。</summary>
        private const byte GzipMagicFirstByte = 0x1F;

        /// <summary>gzip 魔数的第二个字节。</summary>
        private const byte GzipMagicSecondByte = 0x8B;

        /// <summary>JSON 内容的最小有效长度（"{}" 或 "[]"）。</summary>
        private const int MinimumJsonLength = 2;

        /// <summary>
        /// 获取小体积 JSON 文本（统计类接口）。
        /// </summary>
        /// <param name="url">请求地址</param>
        /// <param name="policy">请求策略</param>
        /// <param name="cacheKey">缓存键；传 null 表示不缓存</param>
        /// <param name="cancellationToken">取消令牌</param>
        public static async Task<NetworkTextResult> GetSmallTextAsync(
            string url,
            NetworkRequestPolicy policy,
            string? cacheKey,
            CancellationToken cancellationToken)
        {
            string? cachedText = null;
            string? cachedETag = null;
            if (!string.IsNullOrEmpty(cacheKey) && LocalResponseCache.TryReadText(cacheKey, out string? cached))
            {
                cachedText = cached;
                cachedETag = LocalResponseCache.TryReadETag(cacheKey);
            }

            NetworkFailureKind lastFailureKind = NetworkFailureKind.None;
            string lastFailureMessage = string.Empty;

            for (int attempt = 1; attempt <= policy.MaxAttempts; attempt++)
            {
                if (cancellationToken.IsCancellationRequested)
                {
                    return NetworkTextResult.Failure(NetworkFailureKind.Cancelled, "请求已取消");
                }

                NetworkTextResult attemptResult = await TryGetSmallTextOnceAsync(
                    url,
                    policy,
                    cacheKey,
                    cachedText,
                    cachedETag,
                    cancellationToken).ConfigureAwait(false);

                if (attemptResult.IsSuccess)
                {
                    return attemptResult;
                }

                if (attemptResult.FailureKind == NetworkFailureKind.Cancelled)
                {
                    return attemptResult;
                }

                lastFailureKind = attemptResult.FailureKind;
                lastFailureMessage = attemptResult.FailureMessage;

                // 403/404 属于确定性拒绝，重试只会白白拉长等待时间
                if (lastFailureKind == NetworkFailureKind.Forbidden ||
                    lastFailureKind == NetworkFailureKind.NotFound)
                {
                    break;
                }

                if (attempt < policy.MaxAttempts)
                {
                    await Task.Delay(policy.GetRetryDelayMilliseconds(attempt), cancellationToken).ConfigureAwait(false);
                }
            }

            return BuildFinalFailure(url, lastFailureKind, lastFailureMessage, cachedText);
        }

        /// <summary>
        /// 获取大体积文本（静态翻译表）。
        /// 先尝试整传（一次请求最省时间），失败后退化为 Range 分段下载。
        /// </summary>
        /// <param name="url">请求地址</param>
        /// <param name="policy">请求策略</param>
        /// <param name="cacheKey">缓存键；传 null 表示不缓存</param>
        /// <param name="cancellationToken">取消令牌</param>
        public static async Task<NetworkTextResult> GetLargeTextAsync(
            string url,
            NetworkRequestPolicy policy,
            string? cacheKey,
            CancellationToken cancellationToken)
        {
            string? cachedText = null;
            string? cachedETag = null;
            if (!string.IsNullOrEmpty(cacheKey) && LocalResponseCache.TryReadText(cacheKey, out string? cached))
            {
                cachedText = cached;
                cachedETag = LocalResponseCache.TryReadETag(cacheKey);
            }

            NetworkFailureKind lastFailureKind = NetworkFailureKind.None;
            string lastFailureMessage = string.Empty;

            // 第一优先：整传 + 条件请求（命中 304 时几乎零成本）
            NetworkTextResult wholeResult = await TryGetLargeTextWholeAsync(
                url,
                policy,
                cacheKey,
                cachedText,
                cachedETag,
                cancellationToken).ConfigureAwait(false);

            if (wholeResult.IsSuccess)
            {
                return wholeResult;
            }

            if (wholeResult.FailureKind == NetworkFailureKind.Cancelled)
            {
                return wholeResult;
            }

            lastFailureKind = wholeResult.FailureKind;
            lastFailureMessage = wholeResult.FailureMessage;

            // 第二优先：Range 分段下载，把“传一半卡死”压缩成“丢一小段”
            NetworkTextResult chunkedResult = await TryGetLargeTextByChunksAsync(
                url,
                policy,
                cacheKey,
                cancellationToken).ConfigureAwait(false);

            if (chunkedResult.IsSuccess)
            {
                return chunkedResult;
            }

            if (chunkedResult.FailureKind == NetworkFailureKind.Cancelled)
            {
                return chunkedResult;
            }

            if (lastFailureKind == NetworkFailureKind.None)
            {
                lastFailureKind = chunkedResult.FailureKind;
                lastFailureMessage = chunkedResult.FailureMessage;
            }

            return BuildFinalFailure(url, lastFailureKind, lastFailureMessage, cachedText);
        }

        /// <summary>
        /// 单次尝试获取小体积 JSON。
        /// </summary>
        private static async Task<NetworkTextResult> TryGetSmallTextOnceAsync(
            string url,
            NetworkRequestPolicy policy,
            string? cacheKey,
            string? cachedText,
            string? cachedETag,
            CancellationToken cancellationToken)
        {
            try
            {
                using CancellationTokenSource timeoutSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                timeoutSource.CancelAfter(TimeSpan.FromSeconds(policy.PerAttemptTimeoutSeconds));

                using HttpRequestMessage request = new HttpRequestMessage(HttpMethod.Get, url);
                // 只有在确实持有缓存正文时才发条件请求：否则服务端返回 304 时没有可复用的内容
                if (!string.IsNullOrEmpty(cachedETag) && cachedText != null)
                {
                    request.Headers.TryAddWithoutValidation("If-None-Match", cachedETag);
                }

                using HttpResponseMessage response = await HttpProvider.Client
                    .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeoutSource.Token)
                    .ConfigureAwait(false);

                if (response.StatusCode == HttpStatusCode.NotModified && cachedText != null)
                {
                    Debug.WriteLine($"[ResilientHttpClient] 命中 304，复用缓存：{url}");
                    return NetworkTextResult.Success(cachedText, isFromCache: true);
                }

                if (!response.IsSuccessStatusCode)
                {
                    NetworkFailureKind statusKind = ClassifyStatusCode(response.StatusCode);
                    return NetworkTextResult.Failure(statusKind, $"HTTP {(int)response.StatusCode}");
                }

                string body = await response.Content.ReadAsStringAsync(timeoutSource.Token).ConfigureAwait(false);
                if (!LooksLikeJson(body))
                {
                    return NetworkTextResult.Failure(
                        NetworkFailureKind.InvalidContent,
                        $"响应不是有效 JSON（长度 {body.Length}）");
                }

                if (!string.IsNullOrEmpty(cacheKey))
                {
                    LocalResponseCache.WriteText(cacheKey, body, response.Headers.ETag?.Tag);
                }

                return NetworkTextResult.Success(body, isFromCache: false);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                return NetworkTextResult.Failure(NetworkFailureKind.Timeout, "单次请求超时");
            }
            catch (OperationCanceledException)
            {
                return NetworkTextResult.Failure(NetworkFailureKind.Cancelled, "请求已取消");
            }
            catch (HttpRequestException ex)
            {
                return NetworkTextResult.Failure(ClassifyException(ex), ex.Message);
            }
            catch (IOException ex)
            {
                return NetworkTextResult.Failure(NetworkFailureKind.ConnectionFailed, ex.Message);
            }
        }

        /// <summary>
        /// 单次尝试整传获取大体积文本。
        /// </summary>
        private static async Task<NetworkTextResult> TryGetLargeTextWholeAsync(
            string url,
            NetworkRequestPolicy policy,
            string? cacheKey,
            string? cachedText,
            string? cachedETag,
            CancellationToken cancellationToken)
        {
            try
            {
                using CancellationTokenSource timeoutSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                timeoutSource.CancelAfter(TimeSpan.FromSeconds(policy.PerAttemptTimeoutSeconds));

                using HttpRequestMessage request = CreateCompressedRequest(
                    url,
                    cachedText != null ? cachedETag : null);

                using HttpResponseMessage response = await HttpProvider.RawClient
                    .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeoutSource.Token)
                    .ConfigureAwait(false);

                if (response.StatusCode == HttpStatusCode.NotModified && cachedText != null)
                {
                    Debug.WriteLine($"[ResilientHttpClient] 大文件命中 304，复用缓存：{url}");
                    return NetworkTextResult.Success(cachedText, isFromCache: true);
                }

                if (!response.IsSuccessStatusCode)
                {
                    NetworkFailureKind statusKind = ClassifyStatusCode(response.StatusCode);
                    return NetworkTextResult.Failure(statusKind, $"HTTP {(int)response.StatusCode}");
                }

                byte[] payload = await response.Content.ReadAsByteArrayAsync(timeoutSource.Token).ConfigureAwait(false);
                string text = DecodePayload(payload);

                if (!LooksLikeJson(text))
                {
                    return NetworkTextResult.Failure(
                        NetworkFailureKind.InvalidContent,
                        $"响应不是有效 JSON（长度 {text.Length}）");
                }

                if (!string.IsNullOrEmpty(cacheKey))
                {
                    LocalResponseCache.WriteText(cacheKey, text, response.Headers.ETag?.Tag);
                }

                return NetworkTextResult.Success(text, isFromCache: false);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                return NetworkTextResult.Failure(NetworkFailureKind.Timeout, "整传超时");
            }
            catch (OperationCanceledException)
            {
                return NetworkTextResult.Failure(NetworkFailureKind.Cancelled, "请求已取消");
            }
            catch (HttpRequestException ex)
            {
                return NetworkTextResult.Failure(ClassifyException(ex), ex.Message);
            }
            catch (IOException ex)
            {
                return NetworkTextResult.Failure(NetworkFailureKind.ConnectionFailed, ex.Message);
            }
        }

        /// <summary>
        /// 用 HTTP Range 分段下载大体积文本，每段独立超时与重试。
        /// </summary>
        private static async Task<NetworkTextResult> TryGetLargeTextByChunksAsync(
            string url,
            NetworkRequestPolicy policy,
            string? cacheKey,
            CancellationToken cancellationToken)
        {
            long totalLength = -1;
            long receivedLength = 0;
            string? responseETag = null;
            NetworkFailureKind lastFailureKind = NetworkFailureKind.None;
            string lastFailureMessage = string.Empty;

            using MemoryStream buffer = new MemoryStream();

            while (totalLength < 0 || receivedLength < totalLength)
            {
                if (cancellationToken.IsCancellationRequested)
                {
                    return NetworkTextResult.Failure(NetworkFailureKind.Cancelled, "请求已取消");
                }

                long rangeEnd = totalLength > 0
                    ? Math.Min(receivedLength + LargeFileChunkSizeBytes - 1, totalLength - 1)
                    : receivedLength + LargeFileChunkSizeBytes - 1;

                bool isChunkCompleted = false;

                for (int chunkAttempt = 1; chunkAttempt <= ChunkMaxAttempts && !isChunkCompleted; chunkAttempt++)
                {
                    if (cancellationToken.IsCancellationRequested)
                    {
                        return NetworkTextResult.Failure(NetworkFailureKind.Cancelled, "请求已取消");
                    }

                    try
                    {
                        using CancellationTokenSource timeoutSource =
                            CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                        timeoutSource.CancelAfter(TimeSpan.FromSeconds(policy.PerAttemptTimeoutSeconds));

                        using HttpRequestMessage request = CreateCompressedRequest(url, etag: null);
                        request.Headers.Range = new RangeHeaderValue(receivedLength, rangeEnd);

                        using HttpResponseMessage response = await HttpProvider.RawClient
                            .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeoutSource.Token)
                            .ConfigureAwait(false);

                        // 服务端忽略 Range 直接返回整份文件时，重新开始累积
                        if (response.StatusCode == HttpStatusCode.OK)
                        {
                            byte[] wholePayload = await response.Content
                                .ReadAsByteArrayAsync(timeoutSource.Token)
                                .ConfigureAwait(false);

                            buffer.SetLength(0);
                            buffer.Write(wholePayload, 0, wholePayload.Length);
                            receivedLength = wholePayload.Length;
                            totalLength = wholePayload.Length;
                            isChunkCompleted = true;
                            break;
                        }

                        if (response.StatusCode != HttpStatusCode.PartialContent)
                        {
                            lastFailureKind = ClassifyStatusCode(response.StatusCode);
                            lastFailureMessage = $"分段请求返回 HTTP {(int)response.StatusCode}";
                            break;
                        }

                        long? reportedTotalLength = response.Content.Headers.ContentRange?.Length;
                        if (reportedTotalLength.HasValue && reportedTotalLength.Value > 0)
                        {
                            if (reportedTotalLength.Value > MaxLargeFileBytes)
                            {
                                return NetworkTextResult.Failure(
                                    NetworkFailureKind.InvalidContent,
                                    $"文件体积异常（{reportedTotalLength.Value} 字节）");
                            }

                            totalLength = reportedTotalLength.Value;
                        }

                        // 记下 ETag，写入缓存后下次就能用条件请求命中 304，不必再整传
                        if (responseETag == null && response.Headers.ETag != null)
                        {
                            responseETag = response.Headers.ETag.Tag;
                        }

                        byte[] chunk = await response.Content
                            .ReadAsByteArrayAsync(timeoutSource.Token)
                            .ConfigureAwait(false);

                        if (chunk.Length == 0)
                        {
                            lastFailureKind = NetworkFailureKind.InvalidContent;
                            lastFailureMessage = "分段内容为空";
                            break;
                        }

                        buffer.Write(chunk, 0, chunk.Length);
                        receivedLength += chunk.Length;
                        isChunkCompleted = true;
                    }
                    catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                    {
                        lastFailureKind = NetworkFailureKind.Timeout;
                        lastFailureMessage = "分段下载超时";
                    }
                    catch (OperationCanceledException)
                    {
                        return NetworkTextResult.Failure(NetworkFailureKind.Cancelled, "请求已取消");
                    }
                    catch (HttpRequestException ex)
                    {
                        lastFailureKind = ClassifyException(ex);
                        lastFailureMessage = ex.Message;
                    }
                    catch (IOException ex)
                    {
                        lastFailureKind = NetworkFailureKind.ConnectionFailed;
                        lastFailureMessage = ex.Message;
                    }

                    if (!isChunkCompleted && chunkAttempt < ChunkMaxAttempts)
                    {
                        await Task.Delay(ChunkRetryDelayMilliseconds * chunkAttempt, cancellationToken)
                            .ConfigureAwait(false);
                    }
                }

                if (!isChunkCompleted)
                {
                    break;
                }
            }

            if (receivedLength == 0 || (totalLength > 0 && receivedLength < totalLength))
            {
                string message = lastFailureMessage.Length > 0
                    ? $"{lastFailureMessage}（已收到 {receivedLength}/{Math.Max(totalLength, 0)} 字节）"
                    : $"分段下载未完成（已收到 {receivedLength}/{Math.Max(totalLength, 0)} 字节）";

                return NetworkTextResult.Failure(
                    lastFailureKind == NetworkFailureKind.None ? NetworkFailureKind.ConnectionFailed : lastFailureKind,
                    message);
            }

            try
            {
                string text = DecodePayload(buffer.ToArray());
                if (!LooksLikeJson(text))
                {
                    return NetworkTextResult.Failure(
                        NetworkFailureKind.InvalidContent,
                        $"分段内容不是有效 JSON（长度 {text.Length}）");
                }

                if (!string.IsNullOrEmpty(cacheKey))
                {
                    // 分段响应可能带 ETag，一并写入以便下次命中 304
                    LocalResponseCache.WriteText(cacheKey, text, responseETag);
                }

                return NetworkTextResult.Success(text, isFromCache: false);
            }
            catch (InvalidDataException ex)
            {
                return NetworkTextResult.Failure(NetworkFailureKind.InvalidContent, $"解压失败：{ex.Message}");
            }
        }

        /// <summary>
        /// 创建显式声明 gzip 的请求。
        /// 必须手动声明 Accept-Encoding：这样 .NET 不会自动解压，
        /// 分段响应才能被当作原始字节拼装后一次性解压。
        /// </summary>
        private static HttpRequestMessage CreateCompressedRequest(string url, string? etag)
        {
            HttpRequestMessage request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.TryAddWithoutValidation("Accept-Encoding", "gzip");
            if (!string.IsNullOrEmpty(etag))
            {
                request.Headers.TryAddWithoutValidation("If-None-Match", etag);
            }

            return request;
        }

        /// <summary>
        /// 把原始响应字节解码成文本：gzip 先解压，其余按 UTF-8 处理。
        /// </summary>
        private static string DecodePayload(byte[] payload)
        {
            if (payload.Length >= MinimumJsonLength &&
                payload[0] == GzipMagicFirstByte &&
                payload[1] == GzipMagicSecondByte)
            {
                using MemoryStream compressedStream = new MemoryStream(payload);
                using GZipStream gzipStream = new GZipStream(compressedStream, CompressionMode.Decompress);
                using StreamReader reader = new StreamReader(gzipStream, Encoding.UTF8);
                return reader.ReadToEnd();
            }

            return Encoding.UTF8.GetString(payload);
        }

        /// <summary>
        /// 判断文本是否是 JSON（防止被劫持后把 HTML 错误页当成数据）。
        /// </summary>
        private static bool LooksLikeJson(string? text)
        {
            if (string.IsNullOrWhiteSpace(text) || text.Length < MinimumJsonLength)
            {
                return false;
            }

            string trimmed = text.TrimStart('\uFEFF', ' ', '\t', '\r', '\n');
            return trimmed.Length > 0 && (trimmed[0] == '{' || trimmed[0] == '[');
        }

        /// <summary>
        /// 把 HTTP 状态码映射为失败分类。
        /// </summary>
        private static NetworkFailureKind ClassifyStatusCode(HttpStatusCode statusCode)
        {
            return statusCode switch
            {
                HttpStatusCode.Forbidden => NetworkFailureKind.Forbidden,
                HttpStatusCode.NotFound => NetworkFailureKind.NotFound,
                HttpStatusCode.RequestTimeout => NetworkFailureKind.Timeout,
                _ => NetworkFailureKind.ServerError
            };
        }

        /// <summary>
        /// 把异常映射为失败分类。
        /// </summary>
        private static NetworkFailureKind ClassifyException(HttpRequestException exception)
        {
            for (Exception? current = exception; current != null; current = current.InnerException)
            {
                if (current is AuthenticationException)
                {
                    return NetworkFailureKind.TlsFailure;
                }
            }

            return NetworkFailureKind.ConnectionFailed;
        }

        /// <summary>
        /// 全部尝试失败后的收尾：有缓存就用缓存兜底，否则返回失败原因。
        /// </summary>
        private static NetworkTextResult BuildFinalFailure(
            string url,
            NetworkFailureKind failureKind,
            string failureMessage,
            string? cachedText)
        {
            if (cachedText != null)
            {
                LogTool.Log(
                    $"[ResilientHttpClient] 网络请求失败，已使用本地缓存兜底：{url}（{failureKind}：{failureMessage}）");
                Debug.WriteLine($"[ResilientHttpClient] 网络请求失败，已使用本地缓存兜底：{url}（{failureKind}）");
                return NetworkTextResult.Success(cachedText, isFromCache: true);
            }

            LogTool.Log($"[ResilientHttpClient] 网络请求失败：{url}（{failureKind}：{failureMessage}）");
            Debug.WriteLine($"[ResilientHttpClient] 网络请求失败：{url}（{failureKind}：{failureMessage}）");

            return NetworkTextResult.Failure(
                failureKind == NetworkFailureKind.None ? NetworkFailureKind.ConnectionFailed : failureKind,
                failureMessage);
        }
    }
}
