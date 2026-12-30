using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;

internal sealed record TestOutcome(
    bool Ok, string Status, int ExitCode = -1, long DurationMs = 0, string Output = "",
    bool TimedOut = false, bool Cancelled = false, bool Truncated = false, bool Started = false,
    int ProcessId = 0, string? StartedAtUtc = null, string? EndedAtUtc = null,
    string? TaskId = null, string? RunId = null, string? Folder = null);

// No model, agent permission or arena slot is involved. Callers must validate the
// checkout and authorize the exact command before reaching this local process.
internal static class ProjectTestRunner
{
    internal static async Task<TestOutcome> ExecuteAsync(string folder, string command,
        int timeoutSeconds, CancellationToken cancellation, int logLimit = 6000,
        IReadOnlyDictionary<string, string>? extraEnv = null)
    {
        var watch = Stopwatch.StartNew();
        if (cancellation.IsCancellationRequested) return new(false, "测试已取消。", Cancelled:true);
        if (timeoutSeconds is < 5 or > 300 || command.Length > 800 || string.IsNullOrWhiteSpace(command) ||
            command.Any(char.IsControl) || !Path.IsPathFullyQualified(folder) || !Directory.Exists(folder))
            return new(false, "测试命令、超时或工作目录无效。");

        var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "cmd.exe"))
        {
            WorkingDirectory = folder, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = true,
            StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8,
            // /S removes the outside pair of quotes without changing quoted arguments.
            Arguments = $"/d /s /c \"{command}\""
        };
        foreach (string key in new[] { "GIT_DIR", "GIT_WORK_TREE", "GIT_COMMON_DIR", "GIT_INDEX_FILE" })
            start.Environment.Remove(key);
        start.Environment["CI"] = "1";
        start.Environment["NO_COLOR"] = "1";
        if (extraEnv is not null)
        {
            foreach (var kv in extraEnv)
                if (!string.IsNullOrWhiteSpace(kv.Key) && kv.Key.StartsWith("TETRA_", StringComparison.Ordinal))
                    start.Environment[kv.Key] = kv.Value ?? "";
        }
        using var process = new Process {StartInfo = start};
        bool started = false;
        int processId = 0;
        string startedAtUtc = DateTimeOffset.UtcNow.ToString("O");
        void StopTree()
        {
            try { if (started && !process.HasExited) process.Kill(entireProcessTree:true); }
            catch (Exception ex) { AppLog.Warn("TestRunner", "停止进程失败 " + ex.GetType().Name); }
        }
        try
        {
            using var job = new ChildProcessJob();
            started = process.Start();
            if (!started) return new(false,"测试进程未启动。", StartedAtUtc: startedAtUtc, EndedAtUtc: DateTimeOffset.UtcNow.ToString("O"), Folder: folder);
            startedAtUtc = DateTimeOffset.UtcNow.ToString("O");
            try { processId = process.Id; } catch { }
            job.Attach(process);
            process.StandardInput.Close();
            using var timer = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            timer.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds));
            using var stop = timer.Token.Register(StopTree);
            var stdout = new LogBuffer();
            var stderr = new LogBuffer();
            var output = stdout.ReadAsync(process.StandardOutput);
            var errors = stderr.ReadAsync(process.StandardError);
            var finished = Task.WhenAll(output,errors,process.WaitForExitAsync());
            try
            {
                await finished.WaitAsync(timer.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                StopTree();
                try { await finished.WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false); }
                catch (Exception) { /* A process that detached may still hold a pipe. */ }
            }
            bool cancelled = cancellation.IsCancellationRequested;
            bool timeout = !cancelled && timer.IsCancellationRequested;
            int code = cancelled || timeout ? -1 : process.ExitCode;
            bool ok = code == 0;
            var (log,cut) = Combine(output.IsCompletedSuccessfully ? stdout : null,
                errors.IsCompletedSuccessfully ? stderr : null,logLimit);
            var status = cancelled ? "测试已取消。" : timeout ? $"测试超时（{timeoutSeconds}s）"
                : $"{(ok ? "通过" : "失败")}（退出码 {code} · {watch.Elapsed.TotalSeconds:F1}s）";
            return new(ok,status,code,watch.ElapsedMilliseconds,log,timeout,cancelled,cut,true,
                processId,startedAtUtc,DateTimeOffset.UtcNow.ToString("O"),Folder:folder);
        }
        catch (Exception ex)
        {
            StopTree();
            AppLog.Warn("TestRunner", "测试执行中断 " + ex.GetType().Name);
            return new(false, "测试进程异常，未通过验收。",DurationMs:watch.ElapsedMilliseconds,
                Cancelled:cancellation.IsCancellationRequested,Started:started,
                ProcessId:processId,StartedAtUtc:startedAtUtc,EndedAtUtc:DateTimeOffset.UtcNow.ToString("O"),Folder:folder);
        }
    }

    // Drain both pipes to EOF with bounded memory. Keep the first and last
    // portions of each stream independently, including the final assertion.
    private sealed class LogBuffer
    {
        private const int Half = 32_768;
        private readonly char[] head = new char[Half], tail = new char[Half];
        private int length, cursor;
        public bool Truncated { get; private set; }

        public async Task ReadAsync(StreamReader reader)
        {
            var chunk = new char[4096];
            int count;
            while ((count = await reader.ReadAsync(chunk.AsMemory()).ConfigureAwait(false)) != 0)
            {
                int take = Math.Min(Math.Max(Half-length,0),count);
                if (take>0) Array.Copy(chunk,0,head,length,take);
                int rest = count-take;
                int first = Math.Min(rest, Half-cursor);
                Array.Copy(chunk,take,tail,cursor,first);
                Array.Copy(chunk,take+first,tail,0,rest-first);
                cursor = (cursor + rest) % Half;
                Truncated |= length + count > 2*Half;
                length = Math.Min(2*Half,length+count);
            }
        }

        public string Text()
        {
            string start = new(head,0,Math.Min(length,Half));
            if (length<=Half) return start;
            if (!Truncated) return start + new string(tail,0,length-Half);
            return Join(start,new string(tail,cursor,Half-cursor) + new string(tail,0,cursor));
        }
    }

    private const string Gap = "\n…[测试日志已节选]…\n";
    private static string Join(string a, string b) =>
        (char.IsHighSurrogate(a[^1]) ? a[..^1] : a) + Gap + (char.IsLowSurrogate(b[0]) ? b[1..] : b);

    private static string Limit(string text, int max)
    {
        if (text.Length <= max) return text;
        int keep = max - Gap.Length;
        int first = keep/3;
        return Join(text[..first],text[^(keep-first)..]);
    }

    private static (string,bool) Combine(LogBuffer? stdout, LogBuffer? stderr, int max)
    {
        string a = Scrub(stdout?.Text().Trim() ?? "");
        string b = Scrub(stderr?.Text().Trim() ?? "");
        string divider = a.Length != 0 && b.Length != 0 ? "\n--- stderr ---\n" : "";
        int space = max-divider.Length;
        bool cut = stdout is null || stderr is null || stdout.Truncated || stderr.Truncated || a.Length+b.Length>space;
        int outMax = Math.Max(space/2,space-b.Length);
        int errMax = Math.Max(space/2,space-a.Length);
        return (Limit(a,outMax) + divider + Limit(b,errMax),cut);
    }

    private static string Scrub(string text) => Regex.Replace(text,
        @"(?im)(\b(?:authorization|api[_-]?key|password|access[_-]?token|token|secret)\b[""']?\s*[:=]\s*|bearer\s+)[^\r\n]+|(?:sk-[\w-]{12,}|gh[pousr]_[\w-]{12,}|github_pat_[\w-]+)",
        "[已隐去敏感值]", RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(200));
}
