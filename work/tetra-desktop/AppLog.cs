using System.Text;

internal static class AppLog
{
    private const int RetentionDays = 14;
    private static readonly object Sync = new();
    private static bool cleaned;

    internal static string LogDirectory =>
        Environment.GetEnvironmentVariable("TETRA_LOG_DIR") is { Length: > 0 } custom
            ? custom
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "TETRA", "logs");

    public static void Info(string area, string message) => Write("INFO", area, message, null);
    public static void Warn(string area, string message) => Write("WARN", area, message, null);
    public static void Error(string area, string message, Exception? ex = null) => Write("ERROR", area, message, ex);

    private static void Write(string level, string area, string message, Exception? ex)
    {
        try
        {
            lock (Sync)
            {
                string dir = LogDirectory;
                Directory.CreateDirectory(dir);
                if (!cleaned)
                {
                    cleaned = true;
                    PruneOldLogs(dir);
                }
                string file = Path.Combine(dir, $"tetra-{DateTime.Now:yyyyMMdd}.log");
                var sb = new StringBuilder(160);
                sb.Append(DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff"))
                  .Append(" [").Append(level).Append("] [").Append(area).Append("] ")
                  .AppendLine(message);
                if (ex is not null)
                {
                    sb.Append("  ").Append(ex.GetType().Name).Append(": ").AppendLine(ex.Message);
                    if (!string.IsNullOrWhiteSpace(ex.StackTrace))
                        sb.AppendLine(ex.StackTrace);
                }
                File.AppendAllText(file, sb.ToString(), Encoding.UTF8);
            }
        }
        catch
        {
            // 日志写入失败时静默降级，避免影响主流程
        }
    }

    private static void PruneOldLogs(string dir)
    {
        try
        {
            DateTime cutoff = DateTime.UtcNow.AddDays(-RetentionDays);
            foreach (string path in Directory.EnumerateFiles(dir, "tetra-*.log"))
            {
                if (File.GetLastWriteTimeUtc(path) < cutoff)
                    File.Delete(path);
            }
        }
        catch
        {
            // 清理旧日志失败不影响运行
        }
    }
}
