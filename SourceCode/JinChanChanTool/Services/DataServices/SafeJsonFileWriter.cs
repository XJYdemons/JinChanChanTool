using System.Text;

namespace JinChanChanTool.Services.DataServices
{
    /// <summary>
    /// 数据文件的原子写入工具。
    /// 原来是直接 File.WriteAllText 覆盖目标文件：一旦在写入过程中崩溃或断电，
    /// 用户拿到的就是一个半截 JSON，下次启动会报“文件格式错误”。
    /// 这里改为“写临时文件 → 备份旧文件 → 覆盖移动”，保证目标文件要么是旧内容，要么是完整新内容。
    /// </summary>
    public static class SafeJsonFileWriter
    {
        /// <summary>
        /// 写入过程中的临时文件扩展名。
        /// </summary>
        private const string TemporaryExtension = ".tmp";

        /// <summary>
        /// 上一版内容的备份文件扩展名。
        /// </summary>
        private const string BackupExtension = ".bak";

        /// <summary>
        /// 以 UTF-8（无 BOM）原子写入文本。
        /// </summary>
        /// <param name="filePath">目标文件路径</param>
        /// <param name="content">文件内容</param>
        public static void WriteAllText(string filePath, string content)
        {
            if (string.IsNullOrWhiteSpace(filePath))
            {
                throw new ArgumentException("目标文件路径不能为空。", nameof(filePath));
            }

            string? directory = Path.GetDirectoryName(filePath);
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }

            string temporaryPath = filePath + TemporaryExtension;

            // 1. 先把新内容完整写进同目录临时文件（同目录才能保证 Move 是原子替换）
            File.WriteAllText(temporaryPath, content, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));

            // 2. 目标已存在时保留一份上一版备份，便于出问题时人工回退
            if (File.Exists(filePath))
            {
                TryBackup(filePath);
            }

            // 3. 用临时文件覆盖目标文件
            File.Move(temporaryPath, filePath, overwrite: true);
        }

        /// <summary>
        /// 备份目标文件；备份失败不影响主流程。
        /// </summary>
        /// <param name="filePath">目标文件路径</param>
        private static void TryBackup(string filePath)
        {
            try
            {
                File.Copy(filePath, filePath + BackupExtension, overwrite: true);
            }
            catch (Exception ex)
            {
                // 备份失败只会少一份回退副本，不应阻止本次数据更新
                System.Diagnostics.Debug.WriteLine($"[SafeJsonFileWriter] 备份失败（{filePath}）：{ex.Message}");
                LogTool.Log($"[SafeJsonFileWriter] 备份失败（{filePath}）：{ex.Message}");
            }
        }
    }
}
