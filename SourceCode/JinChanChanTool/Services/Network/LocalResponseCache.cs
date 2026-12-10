using System.Diagnostics;
using System.Text;

namespace JinChanChanTool.Services.Network
{
    /// <summary>
    /// 网络响应文本的本地磁盘缓存。
    /// 作用有两个：
    /// 1. 静态翻译表体积大（约 1.3MB），每次更新都重下既慢又容易中途断流；
    ///    带上 ETag 做条件请求，命中 304 时直接复用本地副本。
    /// 2. 所有数据源都不可用时，仍能用上一次成功的内容完成更新，避免“断网就完全不能用”。
    /// 写入采用临时文件 + 覆盖移动，避免进程中断留下半截文件。
    /// </summary>
    public static class LocalResponseCache
    {
        /// <summary>
        /// 缓存目录名（位于安装目录 Resources 下）。
        /// </summary>
        private const string CacheDirectoryName = "Cache";

        /// <summary>
        /// 缓存正文文件扩展名。
        /// </summary>
        private const string ContentExtension = ".txt";

        /// <summary>
        /// 缓存元数据（ETag）文件扩展名。
        /// </summary>
        private const string MetadataExtension = ".meta";

        /// <summary>
        /// 临时文件扩展名。
        /// </summary>
        private const string TemporaryExtension = ".tmp";

        /// <summary>
        /// 缓存根目录的完整路径。
        /// </summary>
        private static readonly string _cacheDirectory = Path.Combine(
            AppDomain.CurrentDomain.BaseDirectory,
            "Resources",
            CacheDirectoryName);

        /// <summary>
        /// 缓存读写统一使用的编码（UTF-8 且不写 BOM）。
        /// </summary>
        private static readonly Encoding CacheEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);

        /// <summary>
        /// 读取缓存正文。
        /// </summary>
        /// <param name="cacheKey">缓存键，只允许字母数字与下划线</param>
        /// <param name="text">命中时的正文</param>
        /// <returns>是否命中</returns>
        public static bool TryReadText(string cacheKey, out string? text)
        {
            text = null;

            if (!IsValidCacheKey(cacheKey))
            {
                return false;
            }

            string contentPath = GetContentPath(cacheKey);
            if (!File.Exists(contentPath))
            {
                return false;
            }

            try
            {
                string content = File.ReadAllText(contentPath, CacheEncoding);
                if (content.Length == 0)
                {
                    return false;
                }

                text = content;
                return true;
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[LocalResponseCache] 读取缓存失败（{cacheKey}）：{ex.Message}");
                LogTool.Log($"[LocalResponseCache] 读取缓存失败（{cacheKey}）：{ex.Message}");
                return false;
            }
        }

        /// <summary>
        /// 读取缓存的 ETag，用于发起条件请求。
        /// </summary>
        /// <param name="cacheKey">缓存键</param>
        /// <returns>ETag 字符串；没有时返回 null</returns>
        public static string? TryReadETag(string cacheKey)
        {
            if (!IsValidCacheKey(cacheKey))
            {
                return null;
            }

            string metadataPath = GetMetadataPath(cacheKey);
            if (!File.Exists(metadataPath))
            {
                return null;
            }

            try
            {
                string etag = File.ReadAllText(metadataPath, CacheEncoding).Trim();
                return etag.Length == 0 ? null : etag;
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[LocalResponseCache] 读取缓存元数据失败（{cacheKey}）：{ex.Message}");
                return null;
            }
        }

        /// <summary>
        /// 写入缓存正文与 ETag。
        /// </summary>
        /// <param name="cacheKey">缓存键</param>
        /// <param name="text">正文</param>
        /// <param name="etag">响应的 ETag，可为 null</param>
        public static void WriteText(string cacheKey, string text, string? etag)
        {
            if (!IsValidCacheKey(cacheKey) || string.IsNullOrEmpty(text))
            {
                return;
            }

            try
            {
                Directory.CreateDirectory(_cacheDirectory);

                WriteAtomically(GetContentPath(cacheKey), text);
                WriteAtomically(GetMetadataPath(cacheKey), etag ?? string.Empty);
            }
            catch (Exception ex)
            {
                // 缓存写入失败只会让下次多下载一次，不应影响本次更新结果
                Debug.WriteLine($"[LocalResponseCache] 写入缓存失败（{cacheKey}）：{ex.Message}");
                LogTool.Log($"[LocalResponseCache] 写入缓存失败（{cacheKey}）：{ex.Message}");
            }
        }

        /// <summary>
        /// 删除指定缓存项。
        /// </summary>
        /// <param name="cacheKey">缓存键</param>
        public static void Remove(string cacheKey)
        {
            if (!IsValidCacheKey(cacheKey))
            {
                return;
            }

            TryDeleteFile(GetContentPath(cacheKey));
            TryDeleteFile(GetMetadataPath(cacheKey));
        }

        /// <summary>
        /// 先写临时文件再覆盖移动，避免进程中断留下半截文件。
        /// </summary>
        private static void WriteAtomically(string filePath, string content)
        {
            string temporaryPath = filePath + TemporaryExtension;
            File.WriteAllText(temporaryPath, content, CacheEncoding);
            File.Move(temporaryPath, filePath, overwrite: true);
        }

        /// <summary>
        /// 删除文件，不存在或失败时静默忽略。
        /// </summary>
        private static void TryDeleteFile(string filePath)
        {
            try
            {
                if (File.Exists(filePath))
                {
                    File.Delete(filePath);
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[LocalResponseCache] 删除缓存文件失败（{filePath}）：{ex.Message}");
            }
        }

        /// <summary>
        /// 缓存键只允许字母、数字与下划线，防止路径穿越。
        /// </summary>
        private static bool IsValidCacheKey(string cacheKey)
        {
            if (string.IsNullOrWhiteSpace(cacheKey))
            {
                return false;
            }

            foreach (char character in cacheKey)
            {
                if (!char.IsLetterOrDigit(character) && character != '_')
                {
                    return false;
                }
            }

            return true;
        }

        /// <summary>
        /// 获取缓存正文文件路径。
        /// </summary>
        private static string GetContentPath(string cacheKey)
        {
            return Path.Combine(_cacheDirectory, cacheKey + ContentExtension);
        }

        /// <summary>
        /// 获取缓存元数据文件路径。
        /// </summary>
        private static string GetMetadataPath(string cacheKey)
        {
            return Path.Combine(_cacheDirectory, cacheKey + MetadataExtension);
        }
    }
}
