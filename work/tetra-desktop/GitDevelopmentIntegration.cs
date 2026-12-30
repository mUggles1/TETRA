using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

internal sealed partial class GitProjectBridge
{
    private static readonly Regex IntegrateIdRegex = new(@"^[a-z0-9][a-z0-9_-]{2,48}$", RegexOptions.Compiled);
    private static readonly Regex ConflictMarkerRegex = new(@"^(<{7}\s|={7}$|>{7}\s)", RegexOptions.Multiline | RegexOptions.Compiled);

    private static bool IsValidIntegrateId(string? id) =>
        !string.IsNullOrWhiteSpace(id) && IntegrateIdRegex.IsMatch(id.Trim());

    private sealed record TaskSpec(string TaskId, string Title, string InputCommit, string VerifiedCommit, string VerifiedRef, string[] Depends);

    private sealed record DiffFileEntry(string Path, string? OldPath, string Status, int Additions, int Deletions, bool Binary);

    private static async Task<(List<DiffFileEntry> Files, int TotalAdd, int TotalDel, string Patch, bool Truncated)>
        ComputeCommitDiffAsync(string git, string root, string fromCommit, string toCommit)
    {
        var files = new List<DiffFileEntry>();
        int totalAdd = 0, totalDel = 0;

        // Use -M to accurately surface renames alongside add/modify/delete/binary.
        var nameRes = await Run(git, root, ["diff-tree", "-r", "-M", "--name-status", "-z", fromCommit, toCommit]);
        var numRes = await Run(git, root, ["diff-tree", "-r", "-M", "--numstat", "-z", fromCommit, toCommit]);
        if (nameRes.ExitCode != 0 || numRes.ExitCode != 0 || nameRes.Truncated || numRes.Truncated)
            throw new GitProblem("不能完整列出本批变更文件，请检查快照或减少单批变更量。");

        var statusByPath = new Dictionary<string, (string Status, string? OldPath)>(StringComparer.Ordinal);
        if (nameRes.ExitCode == 0)
        {
            var tokens = nameRes.Output.Split('\0', StringSplitOptions.RemoveEmptyEntries);
            int i = 0;
            while (i < tokens.Length)
            {
                string code = tokens[i++];
                if (code.StartsWith('R') || code.StartsWith('C'))
                {
                    if (i + 1 >= tokens.Length) break;
                    string oldP = tokens[i++];
                    string newP = tokens[i++];
                    statusByPath[newP] = (code[..1], oldP);
                }
                else
                {
                    if (i >= tokens.Length) break;
                    string p = tokens[i++];
                    statusByPath[p] = (code[..1], null);
                }
            }
        }

        if (numRes.ExitCode == 0)
        {
            // With -z and -M, rename entries appear as: "<add>\t<del>\t\0<old>\0<new>\0"
            var raw = numRes.Output;
            int pos = 0;
            while (pos < raw.Length)
            {
                int nul = raw.IndexOf('\0', pos);
                if (nul < 0) break;
                string entry = raw[pos..nul];
                pos = nul + 1;
                if (string.IsNullOrEmpty(entry)) continue;
                var cols = entry.Split('\t');
                if (cols.Length < 3) continue;
                bool binary = cols[0] == "-" || cols[1] == "-";
                int add = binary ? 0 : (int.TryParse(cols[0], out int a) ? a : 0);
                int del = binary ? 0 : (int.TryParse(cols[1], out int d) ? d : 0);
                string path;
                string? oldPath = null;
                if (cols[2].Length == 0)
                {
                    // Rename entry: next two NUL-terminated strings are oldPath and newPath
                    int n1 = raw.IndexOf('\0', pos);
                    if (n1 < 0) break;
                    oldPath = raw[pos..n1];
                    pos = n1 + 1;
                    int n2 = raw.IndexOf('\0', pos);
                    if (n2 < 0) break;
                    path = raw[pos..n2];
                    pos = n2 + 1;
                }
                else
                {
                    path = cols[2];
                }
                totalAdd += add;
                totalDel += del;
                var st = statusByPath.TryGetValue(path, out var info)
                    ? (info.Status, info.OldPath ?? oldPath)
                    : (oldPath is not null ? "R" : "M", oldPath);
                files.Add(new DiffFileEntry(path, st.Item2, st.Item1, add, del, binary));
            }
        }

        var patchRes = await Run(git, root, [.. DiffArgs, "-M", "--src-prefix=a/", "--dst-prefix=b/", "--full-index", fromCommit, toCommit]);
        if (patchRes.ExitCode != 0) throw new GitProblem("无法生成集成差异，已阻止审查与采纳。");
        return (files, totalAdd, totalDel, patchRes.Output, patchRes.Truncated);
    }

    private static string PatchDigest(string patch) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(patch))).ToLowerInvariant();

    private static string ComputeSnapshotHash(string baseCommit, string integrationTree, IEnumerable<string> selectedTaskIds)
    {
        string payload = baseCommit + "|" + integrationTree + "|" + string.Join(",", selectedTaskIds);
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(payload))).ToLowerInvariant();
    }

    private static async Task<string> ReadBlobExcerptAsync(string git, string root, string commit, string path, int maxChars = 2400)
    {
        var res = await Run(git, root, ["show", $"{commit}:{path}"]);
        if (res.ExitCode != 0) return "(该侧无此文件)";
        string text = res.Output;
        if (text.Length <= maxChars) return text;
        return text[..maxChars] + "\n…[内容已节选]";
    }

    private static string ComputeFileSha256(string fullPath)
    {
        using var fs = File.OpenRead(fullPath);
        return Convert.ToHexString(SHA256.HashData(fs)).ToLowerInvariant();
    }

    // Git stores canonical blobs. git apply writes checkout bytes (attributes, EOL,
    // working-tree-encoding, etc). Stream those exact bytes without a text decoder.
    private static async Task<string?> CheckoutHashAsync(string git, string checkout, string commit,
        string path, Stream? destination = null, bool raw = false)
    {
        var start = new ProcessStartInfo(git)
        {
            WorkingDirectory = checkout, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = true
        };
        foreach (string arg in new[] { "--no-pager", "--no-optional-locks", "-c", "core.fsmonitor=false",
            "-c", "core.hooksPath=NUL", "cat-file", raw ? "blob" : "--filters" })
            start.ArgumentList.Add(arg);
        if (!raw) start.ArgumentList.Add("--path=" + path);
        start.ArgumentList.Add($"{commit}:{path}");
        foreach (string key in new[] { "GIT_DIR", "GIT_WORK_TREE", "GIT_COMMON_DIR", "GIT_INDEX_FILE",
            "GIT_NAMESPACE", "GIT_OBJECT_DIRECTORY", "GIT_ALTERNATE_OBJECT_DIRECTORIES", "GIT_PREFIX" })
            start.Environment.Remove(key);
        start.Environment["LC_ALL"] = "C";
        start.Environment["GIT_TERMINAL_PROMPT"] = "0";
        start.Environment["GIT_NO_LAZY_FETCH"] = "1";
        start.Environment["GIT_LFS_SKIP_SMUDGE"] = "1";
        using var proc = Process.Start(start);
        if (proc is null) return null;
        proc.StandardInput.Close();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        try
        {
            var drain = proc.StandardError.BaseStream.CopyToAsync(Stream.Null, timeout.Token);
            using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var buf = new byte[65536];
            int n;
            while ((n = await proc.StandardOutput.BaseStream.ReadAsync(buf, timeout.Token)) > 0)
            {
                sha.AppendData(buf, 0, n);
                if (destination is not null) await destination.WriteAsync(buf.AsMemory(0, n), timeout.Token);
            }
            await proc.WaitForExitAsync(timeout.Token);
            await drain;
            return proc.ExitCode == 0 ? Convert.ToHexString(sha.GetHashAndReset()).ToLowerInvariant() : null;
        }
        finally
        {
            try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); } catch { }
        }
    }

    // Restore only an exact match for the pre-adoption disk bytes. A clean file
    // may already be in canonical form even with core.autocrlf=true.
    private static async Task<bool> RestoreCheckoutFileAsync(string git, string checkout, string commit,
        string rel, string destPath, string? beforeHash, string? expectedCurrentHash)
    {
        if (string.IsNullOrEmpty(beforeHash)) return false;
        string tmp = destPath + ".tetra-restore-" + Guid.NewGuid().ToString("N");
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(destPath)!);
            await using (var stream = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                if (await CheckoutHashAsync(git, checkout, commit, rel, stream) != beforeHash)
                {
                    stream.SetLength(0);
                    stream.Position = 0;
                    if (await CheckoutHashAsync(git, checkout, commit, rel, stream, raw: true) != beforeHash) return false;
                }
            }
            if ((File.Exists(destPath) ? ComputeFileSha256(destPath) : null) != expectedCurrentHash) return false;
            File.Move(tmp, destPath, overwrite: expectedCurrentHash is not null);
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or OperationCanceledException) { return false; }
        finally { try { File.Delete(tmp); } catch { } }
    }

    private static async Task<bool> WriteGitMetaRefAsync(string git, string root, string refName, object payload)
    {
        if (!IsDevRefName(refName)) return false;
        string json = JsonSerializer.Serialize(payload);
        var start = new ProcessStartInfo(git)
        {
            WorkingDirectory = root,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        foreach (string arg in new[] { "--no-pager", "--no-optional-locks", "-c", "core.fsmonitor=false", "-c", "core.hooksPath=NUL", "hash-object", "-w", "--stdin" })
            start.ArgumentList.Add(arg);
        foreach (string key in new[] { "GIT_DIR", "GIT_WORK_TREE", "GIT_COMMON_DIR", "GIT_INDEX_FILE", "GIT_NAMESPACE", "GIT_OBJECT_DIRECTORY", "GIT_ALTERNATE_OBJECT_DIRECTORIES", "GIT_PREFIX" })
            start.Environment.Remove(key);
        using var proc = Process.Start(start);
        if (proc is null) return false;
        await using (var writer = new StreamWriter(proc.StandardInput.BaseStream, new UTF8Encoding(false)))
        {
            await writer.WriteAsync(json);
        }
        string hash = (await proc.StandardOutput.ReadToEndAsync()).Trim();
        await proc.WaitForExitAsync();
        if (proc.ExitCode != 0 || !IsCommitHash(hash)) return false;
        var upd = await Run(git, root, ["update-ref", refName, hash]);
        return upd.ExitCode == 0;
    }

    private static async Task<JsonDocument?> ReadGitMetaRefAsync(string git, string root, string refName)
    {
        if (!IsDevRefName(refName)) return null;
        var chk = await Run(git, root, ["show-ref", "--verify", "--", refName]);
        if (chk.ExitCode != 0) return null;
        var cat = await Run(git, root, ["cat-file", "blob", refName]);
        if (cat.ExitCode != 0 || string.IsNullOrWhiteSpace(cat.Output)) return null;
        try { return JsonDocument.Parse(cat.Output); } catch { return null; }
    }

    private static async Task<string?> ReadIndexBlobHashAsync(string git, string checkout, string relPath)
    {
        var res = await Run(git, checkout, ["ls-files", "--stage", "-z", "--", relPath]);
        if (res.ExitCode != 0 || res.Truncated) throw new GitProblem("无法完整读取暂存区，已停止文件操作。");
        if (string.IsNullOrEmpty(res.Output)) return null;
        // Format: "<mode> <hash> <stage>\t<path>\0"
        var entries = res.Output.Split('\0', StringSplitOptions.RemoveEmptyEntries);
        if (entries.Length == 0) return null;
        // Any unmerged stage (stage != 0) or multiple entries means conflict/modified index
        if (entries.Length > 1) return "UNMERGED";
        int tab = entries[0].IndexOf('\t');
        if (tab <= 0) return null;
        var parts = entries[0][..tab].Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 3 || parts[2] != "0") return "UNMERGED";
        return parts[1];
    }

    private static async Task<string?> ReadCommitTreeBlobHashAsync(string git, string checkout, string commit, string relPath)
    {
        var map = await ReadCommitTreeEntriesBatchAsync(git, checkout, commit, [relPath]);
        return map.TryGetValue(relPath, out var entry) ? entry.BlobHash : null;
    }

    // 批量读取指定提交中多路径的 (mode, blobHash)，大幅降低大项目采纳/回滚时的 Windows 进程创建开销。
    private static async Task<Dictionary<string, (string Mode, string BlobHash)>> ReadCommitTreeEntriesBatchAsync(
        string git, string checkout, string commit, IReadOnlyList<string> relPaths)
    {
        var result = new Dictionary<string, (string Mode, string BlobHash)>(StringComparer.Ordinal);
        if (relPaths.Count == 0) return result;
        var unique = relPaths.Where(IsValidRelativePath).Distinct(StringComparer.Ordinal).ToList();
        const int batchSize = 80;
        for (int i = 0; i < unique.Count; i += batchSize)
        {
            var args = new List<string> { "ls-tree", "-z", commit, "--" };
            for (int j = i; j < Math.Min(i + batchSize, unique.Count); j++) args.Add(unique[j]);
            var res = await Run(git, checkout, [.. args]);
            if (res.ExitCode != 0 || res.Truncated)
                throw new GitProblem("无法完整读取基线文件，已停止文件操作。");
            if (string.IsNullOrEmpty(res.Output)) continue;
            foreach (var raw in res.Output.Split('\0', StringSplitOptions.RemoveEmptyEntries))
            {
                int tab = raw.IndexOf('\t');
                if (tab <= 0 || tab + 1 >= raw.Length) continue;
                var parts = raw[..tab].Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length < 3 || parts[1] != "blob") continue;
                string rel = raw[(tab + 1)..];
                result[rel] = (parts[0], parts[2]);
            }
        }
        return result;
    }

    // 批量读取工作区当前暂存区多路径 blobHash；若某路径存在未合并冲突 (stage != 0 或多条 stage)，返回 "UNMERGED"。
    private static async Task<Dictionary<string, string>> ReadIndexBlobHashesBatchAsync(
        string git, string checkout, IReadOnlyList<string> relPaths)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        if (relPaths.Count == 0) return result;
        var unique = relPaths.Where(IsValidRelativePath).Distinct(StringComparer.Ordinal).ToList();
        const int batchSize = 80;
        for (int i = 0; i < unique.Count; i += batchSize)
        {
            var args = new List<string> { "ls-files", "--stage", "-z", "--" };
            for (int j = i; j < Math.Min(i + batchSize, unique.Count); j++) args.Add(unique[j]);
            var res = await Run(git, checkout, [.. args]);
            if (res.ExitCode != 0 || res.Truncated)
                throw new GitProblem("无法完整读取暂存区，已停止文件操作。");
            if (string.IsNullOrEmpty(res.Output)) continue;
            foreach (var raw in res.Output.Split('\0', StringSplitOptions.RemoveEmptyEntries))
            {
                int tab = raw.IndexOf('\t');
                if (tab <= 0 || tab + 1 >= raw.Length) continue;
                var parts = raw[..tab].Split(' ', StringSplitOptions.RemoveEmptyEntries);
                string rel = raw[(tab + 1)..];
                if (parts.Length < 3 || parts[2] != "0" || result.ContainsKey(rel))
                    result[rel] = "UNMERGED";
                else
                    result[rel] = parts[1];
            }
        }
        return result;
    }

    // 使用单次 git cat-file --batch -Z 流式扫描全部非二进制变更文件是否夹带冲突标记，替代逐文件 git show。
    private static async Task AssertNoConflictMarkersBatchAsync(
        string git, string root, string integrationCommit, IReadOnlyList<string> nonBinaryPaths)
    {
        if (nonBinaryPaths.Count == 0) return;
        var start = new ProcessStartInfo(git)
        {
            WorkingDirectory = root, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = true
        };
        foreach (string arg in new[] { "--no-pager", "--no-optional-locks", "-c", "core.fsmonitor=false",
            "-c", "core.hooksPath=NUL", "-c", "core.quotePath=false", "cat-file", "--batch", "-Z" })
            start.ArgumentList.Add(arg);
        foreach (string key in new[] { "GIT_DIR", "GIT_WORK_TREE", "GIT_COMMON_DIR", "GIT_INDEX_FILE",
            "GIT_NAMESPACE", "GIT_OBJECT_DIRECTORY", "GIT_ALTERNATE_OBJECT_DIRECTORIES", "GIT_PREFIX" })
            start.Environment.Remove(key);
        start.Environment["LC_ALL"] = "C";
        start.Environment["GIT_TERMINAL_PROMPT"] = "0";
        start.Environment["GIT_NO_LAZY_FETCH"] = "1";
        start.Environment["GIT_LFS_SKIP_SMUDGE"] = "1";

        using var proc = Process.Start(start) ?? throw new GitProblem("无法启动 Git 冲突扫描进程。");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var payload = new MemoryStream();
        foreach (var rel in nonBinaryPaths)
        {
            var b = Encoding.UTF8.GetBytes($"{integrationCommit}:{rel}\0");
            payload.Write(b, 0, b.Length);
        }
        var writeTask = Task.Run(async () =>
        {
            try
            {
                await proc.StandardInput.BaseStream.WriteAsync(payload.ToArray(), timeout.Token);
                await proc.StandardInput.BaseStream.FlushAsync(timeout.Token);
            }
            catch { }
            finally { try { proc.StandardInput.Close(); } catch { } }
        }, timeout.Token);
        var drainErr = proc.StandardError.BaseStream.CopyToAsync(Stream.Null, timeout.Token);

        try
        {
            using var reader = new BufferedStream(proc.StandardOutput.BaseStream, 65536);
            var headerBuf = new List<byte>(128);
            var chunkBuf = new byte[65536];
            foreach (var rel in nonBinaryPaths)
            {
                headerBuf.Clear();
                while (true)
                {
                    int b = reader.ReadByte();
                    if (b < 0) break;
                    if (b == 0) break;
                    headerBuf.Add((byte)b);
                }
                if (headerBuf.Count == 0) break;
                string header = Encoding.UTF8.GetString(headerBuf.ToArray());
                var parts = header.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length < 3 || parts[1] != "blob" || !long.TryParse(parts[2], out long remaining))
                    continue;

                string tailCarry = "";
                while (remaining > 0)
                {
                    int toRead = (int)Math.Min(chunkBuf.Length, remaining);
                    int n = await reader.ReadAsync(chunkBuf.AsMemory(0, toRead), timeout.Token);
                    if (n <= 0) break;
                    remaining -= n;
                    string piece = Encoding.UTF8.GetString(chunkBuf, 0, n);
                    string window = tailCarry + piece;
                    if (ConflictMarkerRegex.IsMatch(window))
                        throw new GitProblem($"集成结果文件「{rel}」中存在冲突标记，已拒绝写入目标工作区。");
                    tailCarry = window.Length > 64 ? window[^64..] : window;
                }
                // Consume trailing NUL separator after object content
                _ = reader.ReadByte();
            }
            await Task.WhenAll(writeTask, drainErr, proc.WaitForExitAsync(timeout.Token));
        }
        finally
        {
            try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); } catch { }
        }
    }

    // 批量通过临时索引 + git checkout-index -a -f --prefix=<tmp>/ 一次性按目标仓库真实属性/EOL/filters 计算多文件实际检出字节 SHA-256。
    private static async Task<Dictionary<string, string>> CheckoutHashesBatchAsync(
        string git, string checkout, string commit, Dictionary<string, (string Mode, string BlobHash)> entries)
    {
        var hashes = new Dictionary<string, string>(StringComparer.Ordinal);
        if (entries.Count == 0) return hashes;

        string tmpRoot = Path.Combine(Path.GetTempPath(), $"tetra-co-{Guid.NewGuid():N}");
        string tmpIdx = Path.Combine(tmpRoot, "idx");
        string outDir = Path.Combine(tmpRoot, "out");
        try
        {
            Directory.CreateDirectory(outDir);
            var env = new Dictionary<string, string>(StringComparer.Ordinal) { ["GIT_INDEX_FILE"] = tmpIdx };
            var sb = new StringBuilder();
            foreach (var kv in entries)
            {
                if (kv.Value.Mode == "160000") continue;
                sb.Append(kv.Value.Mode).Append(' ').Append(kv.Value.BlobHash).Append('\t').Append(kv.Key).Append('\0');
            }
            if (sb.Length == 0) return hashes;

            var upd = await RunWithStdinAsync(git, checkout, ["update-index", "-z", "--index-info"], Encoding.UTF8.GetBytes(sb.ToString()), env);
            if (upd.ExitCode == 0)
            {
                string prefix = outDir.Replace('\\', '/').TrimEnd('/') + "/";
                var co = await Run(git, checkout, ["checkout-index", "-a", "-f", "--prefix=" + prefix], env);
                if (co.ExitCode == 0)
                {
                    foreach (var rel in entries.Keys)
                    {
                        string filePath = Path.Combine(outDir, rel.Replace('/', Path.DirectorySeparatorChar));
                        if (File.Exists(filePath))
                            hashes[rel] = ComputeFileSha256(filePath);
                    }
                }
            }
        }
        finally
        {
            try { if (Directory.Exists(tmpRoot)) Directory.Delete(tmpRoot, true); } catch { }
        }

        // 任何未能从临时检出命中（如特殊模式）的路径安全回退单文件 CheckoutHashAsync，保证 100% 零遗漏。
        foreach (var rel in entries.Keys)
        {
            if (!hashes.ContainsKey(rel))
            {
                string? fallback = await CheckoutHashAsync(git, checkout, commit, rel);
                if (fallback is not null) hashes[rel] = fallback;
            }
        }
        return hashes;
    }

    // 清理过早的历史临时预览集成引用，保留最新 keepCount 条，避免长时间运行后 refs/tetra/dev/integrate/* 无限膨胀。
    private static async Task PruneOldIntegrationRefsAsync(string git, string root, int keepCount = 24)
    {
        try
        {
            var list = await Run(git, root, ["for-each-ref", "--sort=-committerdate", "--format=%(refname)", "refs/tetra/dev/integrate/"]);
            if (list.ExitCode != 0 || string.IsNullOrWhiteSpace(list.Output)) return;
            var refs = list.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(s => s.Trim()).Where(IsDevRefName).ToList();
            for (int i = keepCount; i < refs.Count; i++)
            {
                await Run(git, root, ["update-ref", "--no-deref", "-d", refs[i]]);
            }
        }
        catch { }
    }

    private static List<TaskSpec> ParseTaskSpecs(JsonElement body)
    {
        var list = new List<TaskSpec>();
        if (!body.TryGetProperty("tasks", out var el) || el.ValueKind != JsonValueKind.Array) return list;
        foreach (var item in el.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object) continue;
            string taskId = Field(item, "taskId") ?? "";
            string title = Field(item, "title") ?? taskId;
            string inputCommit = (Field(item, "inputCommit") ?? "").Trim();
            string verifiedCommit = (Field(item, "verifiedCommit") ?? "").Trim();
            string verifiedRef = (Field(item, "verifiedRef") ?? "").Trim();
            var deps = new List<string>();
            if (item.TryGetProperty("depends", out var depEl) && depEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var d in depEl.EnumerateArray())
                    if (d.ValueKind == JsonValueKind.String && !string.IsNullOrEmpty(d.GetString()))
                        deps.Add(d.GetString()!);
            }
            if (!string.IsNullOrEmpty(taskId))
                list.Add(new TaskSpec(taskId, title, inputCommit, verifiedCommit, verifiedRef, deps.ToArray()));
        }
        return list;
    }

    private sealed record ConflictContinuation(
        string BaseCommit,
        string LeftCommit,
        string RightCommit,
        string ConflictTaskId,
        string ConflictTaskTitle,
        string[] AppliedTaskIds,
        string[] AppliedTitles,
        TaskSpec[] RemainingTasks,
        TaskSpec[] AllSelectedTasks);

    private static string ConflictPairRef(string leftCommit, string rightCommit)
    {
        string key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(leftCommit + "|" + rightCommit))).ToLowerInvariant()[..16];
        return $"refs/tetra/dev/conflicts/pair-{key}";
    }

    private sealed record SynthesisOutcome(
        bool Ok,
        bool Conflicted,
        string Status,
        string? IntegrationId = null,
        string? IntegrationRef = null,
        string? IntegrationCommit = null,
        string? IntegrationTree = null,
        string? SnapshotHash = null,
        string[]? SelectedTaskIds = null,
        object? Overall = null,
        string? ConflictLeftCommit = null,
        string? ConflictRightCommit = null,
        string? ConflictTaskId = null,
        string? ConflictTaskTitle = null,
        int RemainingCount = 0,
        object[]? Conflicts = null,
        bool ResolvedByHuman = false);

    private static async Task<SynthesisOutcome> SynthesizeRemainingAsync(
        string git,
        string root,
        string baseCommit,
        string startCommit,
        List<string> appliedIds,
        List<string> appliedTitles,
        IReadOnlyList<TaskSpec> remainingTasks,
        IReadOnlyList<TaskSpec> allSelectedTasks,
        bool resolvedByHuman)
    {
        string currentCommit = startCommit;
        for (int idx = 0; idx < remainingTasks.Count; idx++)
        {
            var task = remainingTasks[idx];
            var alreadyIn = await Run(git, root, ["merge-base", "--is-ancestor", task.VerifiedCommit, currentCommit]);
            if (alreadyIn.ExitCode == 0)
            {
                if (!appliedIds.Contains(task.TaskId, StringComparer.Ordinal)) appliedIds.Add(task.TaskId);
                appliedTitles.Add(task.Title);
                continue;
            }
            var canFf = await Run(git, root, ["merge-base", "--is-ancestor", currentCommit, task.VerifiedCommit]);
            if (canFf.ExitCode == 0)
            {
                currentCommit = task.VerifiedCommit;
                if (!appliedIds.Contains(task.TaskId, StringComparer.Ordinal)) appliedIds.Add(task.TaskId);
                appliedTitles.Add(task.Title);
                continue;
            }

            var mergeRes = await Run(git, root, ["merge-tree", "--write-tree", "--name-only", "--no-messages", currentCommit, task.VerifiedCommit]);
            if (mergeRes.ExitCode != 0)
            {
                var conflictFiles = mergeRes.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries)
                    .Skip(1)
                    .Select(l => l.Trim())
                    .Where(l => l.Length > 0 && !l.StartsWith("CONFLICT", StringComparison.Ordinal))
                    .Distinct(StringComparer.Ordinal)
                    .ToArray();

                var conflictDetails = new List<object>();
                foreach (string cf in conflictFiles.Take(12))
                {
                    string ours = await ReadBlobExcerptAsync(git, root, currentCommit, cf);
                    string theirs = await ReadBlobExcerptAsync(git, root, task.VerifiedCommit, cf);
                    conflictDetails.Add(new
                    {
                        path = cf,
                        leftLabel = appliedTitles.Count > 0 ? string.Join(" + ", appliedTitles) : "基线",
                        rightLabel = task.Title,
                        leftContent = ours,
                        rightContent = theirs
                    });
                }

                // 保存完整的剩余合成进度到受管引用，确保解决完本轮冲突后自动继续合并后续全部任务（支持连续冲突）
                var restAfterThis = remainingTasks.Skip(idx + 1).ToArray();
                var cont = new ConflictContinuation(
                    baseCommit,
                    currentCommit,
                    task.VerifiedCommit,
                    task.TaskId,
                    task.Title,
                    appliedIds.ToArray(),
                    appliedTitles.ToArray(),
                    restAfterThis,
                    allSelectedTasks.ToArray());
                await WriteGitMetaRefAsync(git, root, ConflictPairRef(currentCommit, task.VerifiedCommit), cont);

                return new SynthesisOutcome(
                    Ok: true,
                    Conflicted: true,
                    Status: $"合并任务「{task.Title}」时发现 {conflictFiles.Length} 个文件冲突（后续尚有 {restAfterThis.Length} 项待合成），已保留双方内容。请先解决冲突并复检，绝不会自动覆盖或遗漏后续任务。",
                    ConflictLeftCommit: currentCommit,
                    ConflictRightCommit: task.VerifiedCommit,
                    ConflictTaskId: task.TaskId,
                    ConflictTaskTitle: task.Title,
                    RemainingCount: restAfterThis.Length,
                    Conflicts: conflictDetails.ToArray(),
                    ResolvedByHuman: resolvedByHuman);
            }

            string mergedTree = mergeRes.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries)[0].Trim();
            if (!IsCommitHash(mergedTree))
                return new SynthesisOutcome(false, false, "合成集成树哈希异常。");
            var commitRes = await Require(git, root, [
                "-c", "user.name=TETRA Integrate", "-c", "user.email=tetra-integrate@local",
                "commit-tree", mergedTree, "-p", currentCommit, "-p", task.VerifiedCommit,
                "-m", $"tetra-dev-integrate: {task.Title}"
            ]);
            currentCommit = commitRes.Output.Trim();
            if (!appliedIds.Contains(task.TaskId, StringComparer.Ordinal)) appliedIds.Add(task.TaskId);
            appliedTitles.Add(task.Title);
        }

        // 数学级防漏项门禁：逐项验证每个已选任务的 verifiedCommit 均真实进入最终集成提交的祖先链
        foreach (var spec in allSelectedTasks)
        {
            var anc = await Run(git, root, ["merge-base", "--is-ancestor", spec.VerifiedCommit, currentCommit]);
            if (anc.ExitCode != 0)
                return new SynthesisOutcome(false, false, $"集成完整性校验失败：已选任务「{spec.Title}」的成果未进入最终集成快照，已阻止继续。");
        }

        string integrationId = "int-" + DateTime.UtcNow.ToString("HHmmss") + "-" + Guid.NewGuid().ToString("N")[..6];
        string integrationRef = $"refs/tetra/dev/integrate/{integrationId}/tree";
        await Require(git, root, ["update-ref", integrationRef, currentCommit]);
        await PruneOldIntegrationRefsAsync(git, root);
        var treeRes = await Require(git, root, ["rev-parse", currentCommit + "^{tree}"]);
        string integrationTree = treeRes.Output.Trim();
        string[] selectedIds = allSelectedTasks.Select(t => t.TaskId).ToArray();
        string snapshotHash = ComputeSnapshotHash(baseCommit, integrationTree, selectedIds);

        var (overallFiles, overallAdd, overallDel, overallPatch, overallTrunc) =
            await ComputeCommitDiffAsync(git, root, baseCommit, currentCommit);

        return new SynthesisOutcome(
            Ok: true,
            Conflicted: false,
            Status: resolvedByHuman
                ? $"冲突已解决并完成全部 {allSelectedTasks.Count} 项任务合成（+{overallAdd} / -{overallDel}）。请先由大小姐只读审查人工改动并运行联合测试后再采纳。"
                : $"汇总无冲突，共影响 {overallFiles.Count} 个文件（+{overallAdd} / -{overallDel}）。请运行联合测试后再确认采纳。",
            IntegrationId: integrationId,
            IntegrationRef: integrationRef,
            IntegrationCommit: currentCommit,
            IntegrationTree: integrationTree,
            SnapshotHash: snapshotHash,
            SelectedTaskIds: selectedIds,
            Overall: new
            {
                additions = overallAdd,
                deletions = overallDel,
                fileCount = overallFiles.Count,
                hasChanges = overallFiles.Count > 0,
                truncated = overallTrunc,
                files = overallFiles.Select(f => new { path = f.Path, oldPath = f.OldPath, status = f.Status, additions = f.Additions, deletions = f.Deletions, binary = f.Binary }).ToArray(),
                patch = overallPatch,
                patchHash = PatchDigest(overallPatch)
            },
            ResolvedByHuman: resolvedByHuman);
    }

    private static async Task<object> DevPreview(string git, string root, string checkout, JsonElement body)
    {
        var allTasks = ParseTaskSpecs(body);
        if (allTasks.Count == 0) return Failure("没有可汇总的已通过任务。");

        var selectedIds = new HashSet<string>(StringComparer.Ordinal);
        if (body.TryGetProperty("selectedTaskIds", out var selEl) && selEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var s in selEl.EnumerateArray())
                if (s.ValueKind == JsonValueKind.String && !string.IsNullOrEmpty(s.GetString()))
                    selectedIds.Add(s.GetString()!);
        }
        if (selectedIds.Count == 0)
        {
            foreach (var t in allTasks) selectedIds.Add(t.TaskId);
        }

        var byId = allTasks.ToDictionary(t => t.TaskId, StringComparer.Ordinal);
        // 校验依赖完整性：如果选择部分任务，不能缺少任何必需前置依赖
        var missingDeps = new List<string>();
        foreach (string sid in selectedIds)
        {
            if (!byId.TryGetValue(sid, out var spec)) return Failure($"选中的任务 {sid} 不存在或尚未验收通过。");
            foreach (string depId in spec.Depends)
            {
                if (!selectedIds.Contains(depId))
                {
                    string depTitle = byId.TryGetValue(depId, out var dSpec) ? dSpec.Title : depId;
                    missingDeps.Add($"任务「{spec.Title}」依赖前置任务「{depTitle}」");
                }
            }
        }
        if (missingDeps.Count > 0)
        {
            return new
            {
                ok = false,
                missingDependencies = missingDeps.ToArray(),
                status = "所选任务缺少必需前置依赖，禁止跳步集成：" + string.Join("；", missingDeps)
            };
        }

        // 拓扑排序选中任务，确保按确定性依赖顺序合成
        var ordered = new List<TaskSpec>();
        var visited = new HashSet<string>(StringComparer.Ordinal);
        var visiting = new HashSet<string>(StringComparer.Ordinal);
        void Visit(string id)
        {
            if (visited.Contains(id)) return;
            if (!visiting.Add(id)) throw new GitProblem("任务依赖存在循环，无法集成。");
            var spec = byId[id];
            foreach (string depId in spec.Depends)
                if (selectedIds.Contains(depId)) Visit(depId);
            visiting.Remove(id);
            visited.Add(id);
            ordered.Add(spec);
        }
        foreach (var t in allTasks)
            if (selectedIds.Contains(t.TaskId)) Visit(t.TaskId);

        // 读取目标工作区当前分支与 HEAD
        var headRes = await Run(git, checkout, ["rev-parse", "--verify", "HEAD^{commit}"]);
        if (headRes.ExitCode != 0) return Failure("目标工作区缺少有效的 HEAD 提交。");
        string currentHead = headRes.Output.Trim();
        var brRes = await Run(git, checkout, ["symbolic-ref", "--quiet", "HEAD"]);
        string? currentBranch = brRes.ExitCode == 0 ? BranchName(brRes.Output.Trim()) : null;

        string baseCommit = (Field(body, "baseCommit") ?? "").Trim();
        if (!IsCommitHash(baseCommit)) baseCommit = currentHead;
        bool targetDrifted = !string.Equals(baseCommit, currentHead, StringComparison.OrdinalIgnoreCase);

        // 1. 计算每个任务的独立增量差异
        var perTask = new List<object>();
        foreach (var task in ordered)
        {
            if (!IsCommitHash(task.InputCommit) || !IsCommitHash(task.VerifiedCommit))
                return Failure($"任务「{task.Title}」缺少完整的隔离输入或验收快照，无法汇总。");
            var chk = await Run(git, root, ["rev-parse", "--verify", task.VerifiedCommit + "^{commit}"]);
            if (chk.ExitCode != 0)
                return Failure($"任务「{task.Title}」的验收快照已丢失，请重新验证。");
            var (files, add, del, patch, trunc) = await ComputeCommitDiffAsync(git, root, task.InputCommit, task.VerifiedCommit);
            perTask.Add(new
            {
                taskId = task.TaskId,
                title = task.Title,
                inputCommit = task.InputCommit,
                verifiedCommit = task.VerifiedCommit,
                additions = add,
                deletions = del,
                fileCount = files.Count,
                truncated = trunc,
                files = files.Select(f => new { path = f.Path, oldPath = f.OldPath, status = f.Status, additions = f.Additions, deletions = f.Deletions, binary = f.Binary }).ToArray(),
                patch
            });
        }

        // 2. 按依赖顺序合成整体提交（自动去重共同祖先，遇冲突自动保存剩余任务进度）
        var synth = await SynthesizeRemainingAsync(
            git, root, baseCommit, baseCommit,
            new List<string>(), new List<string>(),
            ordered, ordered, resolvedByHuman: false);

        if (!synth.Ok) return Failure(synth.Status);
        if (synth.Conflicted)
        {
            return new
            {
                ok = true,
                conflicted = true,
                baseCommit,
                currentHead,
                currentBranch,
                targetDrifted,
                perTask,
                conflictLeftCommit = synth.ConflictLeftCommit,
                conflictRightCommit = synth.ConflictRightCommit,
                conflictTaskId = synth.ConflictTaskId,
                conflictTaskTitle = synth.ConflictTaskTitle,
                remainingCount = synth.RemainingCount,
                conflicts = synth.Conflicts,
                status = synth.Status
            };
        }

        return new
        {
            ok = true,
            conflicted = false,
            integrationId = synth.IntegrationId,
            integrationRef = synth.IntegrationRef,
            integrationCommit = synth.IntegrationCommit,
            integrationTree = synth.IntegrationTree,
            snapshotHash = synth.SnapshotHash,
            baseCommit,
            currentHead,
            currentBranch,
            targetDrifted,
            selectedTaskIds = synth.SelectedTaskIds,
            requiresReview = false,
            perTask,
            overall = synth.Overall,
            status = targetDrifted
                ? "汇总完成，但目标工作区 HEAD 已发生变化，采纳前请先核对。"
                : synth.Status
        };
    }

    private sealed record IntegrationTestPrep(bool Ok, string? Error = null, string? IntDir = null, string? IntegrationCommit = null, string? Command = null, int TimeoutSeconds = 90);

    private static async Task<IntegrationTestPrep> DevIntegrationTestPrepareAsync(string git, string root, JsonElement body)
    {
        string? integrationId = Field(body, "integrationId")?.Trim().ToLowerInvariant();
        string? integrationCommit = Field(body, "integrationCommit")?.Trim();
        string? command = Field(body, "command")?.Trim();
        int timeoutSeconds = body.TryGetProperty("timeoutSeconds", out var toEl) && toEl.TryGetInt32(out int t) ? t : 90;

        if (!IsValidIntegrateId(integrationId) || !IsCommitHash(integrationCommit))
            return new(false, "缺少有效的集成快照标识。");
        if (string.IsNullOrWhiteSpace(command) || command.Length > 800 || command.Any(char.IsControl))
            return new(false, "请提供有效的单行联合测试命令。");
        if (timeoutSeconds is < 5 or > 300)
            return new(false, "联合测试超时须为 5 到 300 秒。");

        var verify = await Run(git, root, ["rev-parse", "--verify", integrationCommit + "^{commit}"]);
        if (verify.ExitCode != 0)
            return new(false, "集成快照提交已不存在，请重新生成预览。");

        string devParent = GetDevParentDirectory(root);
        if (string.IsNullOrEmpty(devParent)) return new(false, "无法定位隔离工作树目录。");
        string intDir = Path.Combine(devParent, "integrate", integrationId!);
        if (Directory.Exists(intDir))
            return new(false, "临时集成测试目录已存在，请刷新预览后重试。");

        Directory.CreateDirectory(Path.GetDirectoryName(intDir)!);
        await Require(git, root, ["worktree", "add", "--detach", "--", intDir, integrationCommit]);
        return new(true, IntDir: intDir, IntegrationCommit: integrationCommit, Command: command, TimeoutSeconds: timeoutSeconds);
    }

    private static async Task<object> DevConflictWorktree(string git, string root, JsonElement body)
    {
        string action = (Field(body, "action") ?? "create").Trim().ToLowerInvariant();
        string devParent = GetDevParentDirectory(root);
        if (string.IsNullOrEmpty(devParent)) return Failure("无法定位隔离工作树目录。");

        if (action == "create")
        {
            string? leftCommit = Field(body, "leftCommit")?.Trim();
            string? rightCommit = Field(body, "rightCommit")?.Trim();
            if (!IsCommitHash(leftCommit) || !IsCommitHash(rightCommit))
                return Failure("缺少冲突双方的提交标识。");

            string conflictId = "cfl-" + DateTime.UtcNow.ToString("HHmmss") + "-" + Guid.NewGuid().ToString("N")[..6];
            string dir = Path.Combine(devParent, "conflicts", conflictId);
            Directory.CreateDirectory(Path.GetDirectoryName(dir)!);
            await Require(git, root, ["worktree", "add", "--detach", "--", dir, leftCommit]);
            // Run merge --no-commit --no-ff to materialize standard conflict markers ONLY inside the isolated conflict worktree
            await Run(git, dir, ["merge", "--no-commit", "--no-ff", rightCommit]);
            var unmerged = await Run(git, dir, ["diff", "--name-only", "--diff-filter=U"]);
            var files = unmerged.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(s => s.Trim()).ToArray();

            // 将 DevPreview 记录的剩余任务进度绑定到本次 conflictId，防止后续任务遗漏
            using var pairDoc = await ReadGitMetaRefAsync(git, root, ConflictPairRef(leftCommit, rightCommit));
            if (pairDoc is not null)
            {
                await WriteGitMetaRefAsync(git, root, $"refs/tetra/dev/conflicts/{conflictId}", pairDoc.RootElement);
            }
            return new
            {
                ok = true,
                conflictId,
                workDir = Path.GetFullPath(dir),
                leftCommit,
                rightCommit,
                files,
                status = $"已在隔离目录生成冲突解决现场（{files.Length} 个文件），请手动修改保存后点击「重新检测冲突」。"
            };
        }

        if (action == "cancel")
        {
            string? workDir = Field(body, "workDir");
            return new
            {
                ok = true,
                preservedWorkDir = workDir ?? "",
                status = string.IsNullOrWhiteSpace(workDir)
                    ? "已取消冲突解决。"
                    : $"已取消本次冲突解决，冲突隔离现场已完整保留在：{workDir}"
            };
        }

        if (action == "recheck")
        {
            string? conflictId = Field(body, "conflictId")?.Trim().ToLowerInvariant();
            string? workDir = Field(body, "workDir");
            string? baseCommit = Field(body, "baseCommit")?.Trim();
            string? leftCommit = Field(body, "leftCommit")?.Trim();
            string? rightCommit = Field(body, "rightCommit")?.Trim();
            var selectedIds = new List<string>();
            if (body.TryGetProperty("selectedTaskIds", out var sEl) && sEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var x in sEl.EnumerateArray())
                    if (x.ValueKind == JsonValueKind.String && !string.IsNullOrEmpty(x.GetString()))
                        selectedIds.Add(x.GetString()!);
            }
            if (!IsValidIntegrateId(conflictId) || string.IsNullOrWhiteSpace(workDir) || !Directory.Exists(workDir) ||
                !IsCommitHash(baseCommit) || !IsCommitHash(leftCommit) || !IsCommitHash(rightCommit))
                return Failure("冲突现场参数无效或目录不存在。");
            string expectedDir = Path.GetFullPath(Path.Combine(devParent, "conflicts", conflictId!));
            if (!WindowsPath.Equals(Path.GetFullPath(workDir), expectedDir))
                return Failure("冲突目录路径未通过安全边界校验。");

            // 检查工作区变更文件是否存在残留冲突标记（从 leftCommit 初始化临时索引，保留已跟踪忽略文件）
            var (treeHash, changedPaths) = await ComputeWorktreeTreeAsync(git, expectedDir, baseCommit, leftCommit);
            var markerHits = new List<string>();
            foreach (string rel in changedPaths)
            {
                string full = Path.Combine(expectedDir, rel.Replace('/', Path.DirectorySeparatorChar));
                if (!File.Exists(full)) continue;
                var info = new FileInfo(full);
                if (info.Length > 2_000_000) continue;
                string content = await File.ReadAllTextAsync(full);
                if (ConflictMarkerRegex.IsMatch(content))
                    markerHits.Add(rel);
            }
            if (markerHits.Count > 0)
            {
                return new
                {
                    ok = false,
                    remainingConflicts = markerHits.ToArray(),
                    status = $"以下文件仍存在未清理的冲突标记：{string.Join("、", markerHits.Take(6))}，请全部解决保存后再复检。"
                };
            }

            var commitRes = await Require(git, root, [
                "-c", "user.name=TETRA Resolve", "-c", "user.email=tetra-resolve@local",
                "commit-tree", treeHash, "-p", leftCommit, "-p", rightCommit,
                "-m", $"tetra-dev-resolved: {conflictId}"
            ]);
            string resolvedCommit = commitRes.Output.Trim();

            // 读取剩余任务合成上下文，继续合并 Z 及全部后续任务（绝不允许丢弃或漏掉已选任务！）
            using var contDoc = await ReadGitMetaRefAsync(git, root, $"refs/tetra/dev/conflicts/{conflictId}")
                ?? await ReadGitMetaRefAsync(git, root, ConflictPairRef(leftCommit, rightCommit));

            ConflictContinuation? cont = null;
            if (contDoc is not null)
            {
                try { cont = JsonSerializer.Deserialize<ConflictContinuation>(contDoc.RootElement.GetRawText()); }
                catch { cont = null; }
            }

        // A user-editable resolution directory can contain ignored notes, staged changes and locks.
        // Rechecking publishes only the resolved tree. It is never consent to delete that directory.
        string retained = $" 已保留手动处理目录 {expectedDir}。";

            if (cont is not null)
            {
                var appliedIds = new List<string>(cont.AppliedTaskIds);
                if (!appliedIds.Contains(cont.ConflictTaskId, StringComparer.Ordinal)) appliedIds.Add(cont.ConflictTaskId);
                var appliedTitles = new List<string>(cont.AppliedTitles) { cont.ConflictTaskTitle };

                var synth = await SynthesizeRemainingAsync(
                    git, root, cont.BaseCommit, resolvedCommit,
                    appliedIds, appliedTitles,
                    cont.RemainingTasks, cont.AllSelectedTasks,
                    resolvedByHuman: true);

                if (!synth.Ok) return Failure(synth.Status);
                if (synth.Conflicted)
                {
                    return new
                    {
                        ok = true,
                        conflicted = true,
                        requiresReview = true,
                        baseCommit = cont.BaseCommit,
                        conflictLeftCommit = synth.ConflictLeftCommit,
                        conflictRightCommit = synth.ConflictRightCommit,
                        conflictTaskId = synth.ConflictTaskId,
                        conflictTaskTitle = synth.ConflictTaskTitle,
                        remainingCount = synth.RemainingCount,
                        conflicts = synth.Conflicts,
                        preservedWorkDir = expectedDir,
                        status = "当前冲突已解决，但继续合成后续任务时发现新冲突：" + synth.Status + retained
                    };
                }

                return new
                {
                    ok = true,
                    conflicted = false,
                    requiresReview = true,
                    integrationId = synth.IntegrationId,
                    integrationRef = synth.IntegrationRef,
                    integrationCommit = synth.IntegrationCommit,
                    integrationTree = synth.IntegrationTree,
                    snapshotHash = synth.SnapshotHash,
                    selectedTaskIds = synth.SelectedTaskIds,
                    overall = synth.Overall,
                    preservedWorkDir = expectedDir,
                    status = synth.Status + retained
                };
            }

            // 缺少续接上下文但选中任务超过 2 项时，绝对拒绝跳过剩余任务
            if (selectedIds.Count > 2)
                return Failure("缺少剩余任务的合成上下文，无法证明全部已选任务均已进入快照，已阻止继续。请刷新预览重新开始。");

            string integrationId = "int-" + DateTime.UtcNow.ToString("HHmmss") + "-" + Guid.NewGuid().ToString("N")[..6];
            string integrationRef = $"refs/tetra/dev/integrate/{integrationId}/tree";
            await Require(git, root, ["update-ref", integrationRef, resolvedCommit]);
            await PruneOldIntegrationRefsAsync(git, root);
            string snapshotHash = ComputeSnapshotHash(baseCommit, treeHash, selectedIds);
            var (overallFiles, overallAdd, overallDel, overallPatch, overallTrunc) =
                await ComputeCommitDiffAsync(git, root, baseCommit, resolvedCommit);

            return new
            {
                ok = true,
                conflicted = false,
                requiresReview = true,
                integrationId,
                integrationRef,
                integrationCommit = resolvedCommit,
                integrationTree = treeHash,
                snapshotHash,
                selectedTaskIds = selectedIds.ToArray(),
                overall = new
                {
                    additions = overallAdd,
                    deletions = overallDel,
                    fileCount = overallFiles.Count,
                    hasChanges = overallFiles.Count > 0,
                    truncated = overallTrunc,
                    files = overallFiles.Select(f => new { path = f.Path, oldPath = f.OldPath, status = f.Status, additions = f.Additions, deletions = f.Deletions, binary = f.Binary }).ToArray(),
                    patch = overallPatch,
                    patchHash = PatchDigest(overallPatch)
                },
                preservedWorkDir = expectedDir,
                status = "冲突标记已全部清除并生成新集成快照。请先由大小姐只读审查人工改动并运行联合测试后再确认采纳。" + retained
            };
        }

        return Failure("不支持的冲突操作。");
    }

    // 两阶段采纳第 1 步（只读预检 + 预写 WAL 计划）：绝不向目标磁盘写入任何文件，
    // 计算全部采纳前文件指纹和预期采纳后文件指纹，由前端先行持久化到 workspace.json 后才允许进入写入阶段。
    private sealed record PlannedFile(string path, string status, bool existedBefore, string? beforeHash,
        string? baseBlobHash, bool existsAfter, string? afterHash);

    private static async Task<List<PlannedFile>> PlanFilesAsync(string git, string checkout, string baseCommit,
        string integrationCommit, List<DiffFileEntry> changes)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var targets = new List<(string Rel, string Status)>();
        foreach (var change in changes)
        {
            if (!IsValidRelativePath(change.Path) || !seen.Add(change.Path))
                throw new GitProblem("补丁路径无效或存在大小写冲突，请先拆分相关改动。");
            targets.Add((change.Path, change.Status));
            if (change.OldPath is not null && change.Status == "R")
            {
                if (!IsValidRelativePath(change.OldPath) || !seen.Add(change.OldPath))
                    throw new GitProblem("补丁路径无效或存在大小写冲突，请先拆分相关改动。");
                targets.Add((change.OldPath, "D"));
            }
        }

        var allRelPaths = targets.Select(t => t.Rel).ToList();
        var afterRelPaths = targets.Where(t => t.Status != "D").Select(t => t.Rel).ToList();

        // 一次性批量查询基线树、暂存区与目标集成树（替代逐文件 O(N) 子进程风暴），严格保持与单文件校验相同的字节级精确语义。
        var baseEntries = await ReadCommitTreeEntriesBatchAsync(git, checkout, baseCommit, allRelPaths);
        var indexHashes = await ReadIndexBlobHashesBatchAsync(git, checkout, allRelPaths);
        var intEntries = await ReadCommitTreeEntriesBatchAsync(git, checkout, integrationCommit, afterRelPaths);

        var existingBaseEntries = new Dictionary<string, (string Mode, string BlobHash)>(StringComparer.Ordinal);
        foreach (var (rel, _) in targets)
        {
            string full = Path.Combine(checkout, rel.Replace('/', Path.DirectorySeparatorChar));
            if (File.Exists(full) && baseEntries.TryGetValue(rel, out var be))
                existingBaseEntries[rel] = be;
        }
        var baseCheckoutHashes = await CheckoutHashesBatchAsync(git, checkout, baseCommit, existingBaseEntries);
        var afterCheckoutHashes = await CheckoutHashesBatchAsync(git, checkout, integrationCommit, intEntries);

        var plan = new List<PlannedFile>(targets.Count);
        foreach (var (rel, status) in targets)
        {
            string full = Path.Combine(checkout, rel.Replace('/', Path.DirectorySeparatorChar));
            bool existed = File.Exists(full);
            string? before = existed ? ComputeFileSha256(full) : null;
            string? baseBlob = baseEntries.TryGetValue(rel, out var be) ? be.BlobHash : null;
            string? indexBlob = indexHashes.TryGetValue(rel, out var ib) ? ib : null;
            if (existed != (baseBlob is not null) || baseBlob != indexBlob)
                throw new GitProblem($"「{rel}」与基线或暂存区不一致，已停止采纳。");
            if (existed)
            {
                string? expectedFiltered = baseCheckoutHashes.TryGetValue(rel, out var bh) ? bh : null;
                if (before != expectedFiltered && before != await CheckoutHashAsync(git, checkout, baseCommit, rel, raw: true))
                    throw new GitProblem($"不能按当前 Git 规则精确还原「{rel}」的原始内容，已停止采纳。");
            }
            string? after = status == "D" ? null : (afterCheckoutHashes.TryGetValue(rel, out var ah) ? ah : null);
            if (status != "D" && after is null)
                throw new GitProblem($"无法读取「{rel}」的预期写入内容，已停止采纳。");
            plan.Add(new(rel, status, existed, before, baseBlob, status != "D", after));
        }
        return plan;
    }

    private static async Task<object> DevAdoptPrepare(string git, string root, string checkout, JsonElement body)
    {
        string? integrationCommit = Field(body, "integrationCommit")?.Trim();
        string? expectedTree = Field(body, "integrationTree")?.Trim();
        string? expectedSnapshotHash = Field(body, "snapshotHash")?.Trim();
        string? expectedBaseCommit = Field(body, "baseCommit")?.Trim();
        string? expectedBranch = Field(body, "expectedBranch");
        bool integrationTestPassed = body.TryGetProperty("integrationTestPassed", out var tpEl) && tpEl.ValueKind == JsonValueKind.True;

        var selectedIds = new List<string>();
        if (body.TryGetProperty("selectedTaskIds", out var sEl) && sEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var x in sEl.EnumerateArray())
                if (x.ValueKind == JsonValueKind.String && !string.IsNullOrEmpty(x.GetString()))
                    selectedIds.Add(x.GetString()!);
        }

        if (!integrationTestPassed)
            return Failure("联合测试尚未通过，已拒绝准备采纳。");
        if (!IsCommitHash(integrationCommit) || !IsCommitHash(expectedTree) || !IsCommitHash(expectedBaseCommit) || string.IsNullOrWhiteSpace(expectedSnapshotHash))
            return Failure("采纳参数缺少有效的快照绑定信息，请重新预览并运行联合测试。");

        var treeRes = await Run(git, root, ["rev-parse", "--verify", integrationCommit + "^{tree}"]);
        if (treeRes.ExitCode != 0) return Failure("集成快照已失效，请重新生成预览与联合测试。");
        string actualTree = treeRes.Output.Trim();
        string actualSnapshotHash = ComputeSnapshotHash(expectedBaseCommit, actualTree, selectedIds);
        if (!string.Equals(actualTree, expectedTree, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(actualSnapshotHash, expectedSnapshotHash, StringComparison.OrdinalIgnoreCase))
            return new { ok = false, drifted = true, status = "待采纳的集成快照已与确认内容不一致，请重新预览并测试。" };

        var inProgress = await DetectInProgressGitOpsAsync(git, checkout);
        if (inProgress.Count > 0)
            return new { ok = false, drifted = true, status = "目标工作区存在进行中的 Git 操作（" + string.Join("、", inProgress) + "），已中止采纳。" };

        var headRes = await Run(git, checkout, ["rev-parse", "--verify", "HEAD^{commit}"]);
        if (headRes.ExitCode != 0) return Failure("无法读取目标工作区当前 HEAD。");
        string currentHead = headRes.Output.Trim();
        if (!string.Equals(currentHead, expectedBaseCommit, StringComparison.OrdinalIgnoreCase))
            return new { ok = false, drifted = true, status = $"目标工作区 HEAD 已变化（当前 {currentHead[..7]}，预期 {expectedBaseCommit[..7]}），请刷新预览并重新验证。" };

        var brRes = await Run(git, checkout, ["symbolic-ref", "--quiet", "HEAD"]);
        string? currentBranch = brRes.ExitCode == 0 ? BranchName(brRes.Output.Trim()) : null;
        if (!string.Equals(currentBranch ?? "", expectedBranch ?? "", StringComparison.Ordinal))
            return new { ok = false, drifted = true, status = $"目标分支已变更（当前 {currentBranch ?? "detached"}，预期 {expectedBranch ?? "detached"}），请刷新预览并重新确认。" };

        var dirtyRes = await Require(git, checkout, StatusArgs);
        if (dirtyRes.Output.Length > 0)
            return new { ok = false, drifted = true, status = "目标工作区存在未提交或未跟踪改动，已中止采纳以保护现有文件。" };

        var (diffFiles, totalAdd, totalDel, _, _) = await ComputeCommitDiffAsync(git, root, expectedBaseCommit, integrationCommit);
        if (diffFiles.Count == 0)
            return Failure("所选任务相对目标基线没有任何可采纳的文件改动。");

        await AssertNoConflictMarkersBatchAsync(git, root, integrationCommit,
            diffFiles.Where(f => f.Status != "D" && !f.Binary).Select(f => f.Path).ToList());

        // 先执行只读 git apply --check，确认不写磁盘即可通过完整补丁预检
        string tempPatch = Path.Combine(Path.GetTempPath(), $"tetra-dev-prep-{Guid.NewGuid():N}.patch");
        try
        {
            var gen = await Run(git, root, ["diff", "--binary", "--no-ext-diff", "--no-textconv", "--no-color",
                $"--output={tempPatch}", expectedBaseCommit, integrationCommit]);
            if (gen.ExitCode != 0 || !File.Exists(tempPatch) || new FileInfo(tempPatch).Length == 0)
                return Failure("生成完整集成补丁失败：" + gen.Error.Trim());
            var check = await Run(git, checkout, ["apply", "--check", "--", tempPatch]);
            if (check.ExitCode != 0)
                return new { ok = false, drifted = true, status = "目标工作区补丁预检未通过，未写入任何文件：" + check.Error.Trim() };
        }
        finally
        {
            try { if (File.Exists(tempPatch)) File.Delete(tempPatch); } catch { }
        }

        var plannedFiles = await PlanFilesAsync(git, checkout, expectedBaseCommit, integrationCommit, diffFiles);

        string adoptionId = "adopt-" + DateTime.UtcNow.ToString("yyyyMMdd-HHmmss") + "-" + Guid.NewGuid().ToString("N")[..6];
        string normCheckout = Path.TrimEndingDirectorySeparator(Path.GetFullPath(checkout));
        return new
        {
            ok = true,
            adoptionId,
            folder = normCheckout,
            branch = currentBranch ?? "",
            baseCommit = expectedBaseCommit,
            integrationCommit,
            integrationTree = actualTree,
            snapshotHash = actualSnapshotHash,
            selectedTaskIds = selectedIds.ToArray(),
            fileCount = diffFiles.Count,
            additions = totalAdd,
            deletions = totalDel,
            plannedFiles = plannedFiles.ToArray(),
            status = "采纳前预检通过，待持久化操作记录后写入目标工作区。"
        };
    }

    // 重启恢复核验未完成采纳记录（status === 'applying'）：只读比对每个目标文件的磁盘与索引现状，绝不静默写入或覆盖。
    private static async Task<object> DevInspectAdoption(string git, string checkout, JsonElement body)
    {
        string? baseCommit = Field(body, "baseCommit")?.Trim();
        string? expectedBranch = body.TryGetProperty("expectedBranch", out var eb) && eb.ValueKind == JsonValueKind.String ? eb.GetString() : null;
        if (!IsCommitHash(baseCommit)) return Failure("缺少有效的采纳基线提交。");

        var headRes = await Run(git, checkout, ["rev-parse", "--verify", "HEAD^{commit}"]);
        string currentHead = headRes.ExitCode == 0 ? headRes.Output.Trim() : "";
        var brRes = await Run(git, checkout, ["symbolic-ref", "--quiet", "HEAD"]);
        string currentBranch = brRes.ExitCode == 0 ? BranchName(brRes.Output.Trim()) : "";
        bool headOk = string.Equals(currentHead, baseCommit, StringComparison.OrdinalIgnoreCase);
        bool branchOk = expectedBranch is null || string.Equals(currentBranch, expectedBranch, StringComparison.Ordinal);

        int writtenCount = 0, notWrittenCount = 0, externalModifiedCount = 0;
        var details = new List<object>();
        var parsedItems = new List<(string Rel, bool ExistedBefore, bool ExistsAfter, string? BeforeHash, string? AfterHash)>();
        if (body.TryGetProperty("adoptedFiles", out var filesEl) && filesEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in filesEl.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object) continue;
                string? rel = Field(item, "path");
                if (!IsValidRelativePath(rel)) continue;
                bool existedBefore = item.TryGetProperty("existedBefore", out var ebF) && ebF.ValueKind == JsonValueKind.True;
                bool existsAfter = item.TryGetProperty("existsAfter", out var eaF) && eaF.ValueKind == JsonValueKind.True;
                parsedItems.Add((rel, existedBefore, existsAfter, Field(item, "beforeHash"), Field(item, "afterHash")));
            }
        }
        var inspectPaths = parsedItems.Select(x => x.Rel).ToList();
        var inspectBaseEntries = await ReadCommitTreeEntriesBatchAsync(git, checkout, baseCommit, inspectPaths);
        var inspectIndexHashes = await ReadIndexBlobHashesBatchAsync(git, checkout, inspectPaths);
        foreach (var (rel, existedBefore, existsAfter, beforeHash, afterHash) in parsedItems)
        {
            string full = Path.Combine(checkout, rel.Replace('/', Path.DirectorySeparatorChar));
            bool existsNow = File.Exists(full);
            string? nowHash = existsNow ? ComputeFileSha256(full) : null;
            string? expectedIndexBlob = existedBefore && inspectBaseEntries.TryGetValue(rel, out var be) ? be.BlobHash : null;
            string? currentIndexBlob = inspectIndexHashes.TryGetValue(rel, out var ib) ? ib : null;
            bool indexUntouched = string.Equals(currentIndexBlob ?? "", expectedIndexBlob ?? "", StringComparison.OrdinalIgnoreCase);

            bool matchesAfter = indexUntouched && (existsAfter ? (existsNow && string.Equals(nowHash, afterHash, StringComparison.OrdinalIgnoreCase)) : !existsNow);
            bool matchesBefore = indexUntouched && (existedBefore ? (existsNow && string.Equals(nowHash, beforeHash, StringComparison.OrdinalIgnoreCase)) : !existsNow);

            string state;
            if (matchesAfter) { state = "written_expected"; writtenCount++; }
            else if (matchesBefore) { state = "not_written"; notWrittenCount++; }
            else { state = "modified_externally"; externalModifiedCount++; }
            details.Add(new { path = rel, state, existsNow, indexUntouched });
        }

        string overall = (!headOk || !branchOk || externalModifiedCount > 0) ? "drifted"
            : (writtenCount > 0 && notWrittenCount == 0) ? "all_written"
            : (writtenCount == 0 && notWrittenCount > 0) ? "none_written"
            : "partial_written";

        return new
        {
            ok = true,
            overall,
            headOk,
            branchOk,
            currentHead,
            currentBranch,
            writtenCount,
            notWrittenCount,
            externalModifiedCount,
            files = details.ToArray(),
            status = overall switch
            {
                "all_written" => $"检测到上次采纳已完整写入全部 {writtenCount} 个文件但尚未完成状态登记，可选择完成登记或安全回滚。",
                "none_written" => "检测到上次采纳在写入前中断，目标工作区尚未改动，可安全清除未完成记录。",
                "partial_written" => $"检测到上次采纳写入中断（已写 {writtenCount} 个、未写 {notWrittenCount} 个），请先安全回滚已写文件后再重新预览采纳。",
                _ => "检测到上次未完成采纳且目标工作区已出现外部变化，已保留现场，请手动核对后再决定是否安全回滚未修改项。"
            }
        };
    }

    private static async Task<object> DevAdopt(string git, string root, string checkout, JsonElement body)
    {
        string? integrationCommit = Field(body, "integrationCommit")?.Trim();
        string? expectedTree = Field(body, "integrationTree")?.Trim();
        string? expectedSnapshotHash = Field(body, "snapshotHash")?.Trim();
        string? expectedBaseCommit = Field(body, "baseCommit")?.Trim();
        string? expectedBranch = Field(body, "expectedBranch");
        bool integrationTestPassed = body.TryGetProperty("integrationTestPassed", out var tpEl) && tpEl.ValueKind == JsonValueKind.True;

        var selectedIds = new List<string>();
        if (body.TryGetProperty("selectedTaskIds", out var sEl) && sEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var x in sEl.EnumerateArray())
                if (x.ValueKind == JsonValueKind.String && !string.IsNullOrEmpty(x.GetString()))
                    selectedIds.Add(x.GetString()!);
        }

        if (!integrationTestPassed)
            return Failure("联合测试尚未通过，已拒绝采纳到目标工作区。");
        if (!IsCommitHash(integrationCommit) || !IsCommitHash(expectedTree) || !IsCommitHash(expectedBaseCommit) || string.IsNullOrWhiteSpace(expectedSnapshotHash))
            return Failure("采纳参数缺少有效的快照绑定信息，请重新预览并运行联合测试。");

        // 1. 校验集成提交快照与预期完全一致
        var treeRes = await Run(git, root, ["rev-parse", "--verify", integrationCommit + "^{tree}"]);
        if (treeRes.ExitCode != 0)
            return Failure("集成快照已失效，请重新生成预览与联合测试。");
        string actualTree = treeRes.Output.Trim();
        string actualSnapshotHash = ComputeSnapshotHash(expectedBaseCommit, actualTree, selectedIds);
        if (!string.Equals(actualTree, expectedTree, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(actualSnapshotHash, expectedSnapshotHash, StringComparison.OrdinalIgnoreCase))
        {
            return new { ok = false, drifted = true, status = "待采纳的集成快照已与确认内容不一致，请重新预览并测试。" };
        }

        // 2. 采纳前强制重检目标工作区：分支、HEAD、进行中操作、脏文件均不得漂移
        var inProgress = await DetectInProgressGitOpsAsync(git, checkout);
        if (inProgress.Count > 0)
            return new { ok = false, drifted = true, status = "目标工作区存在进行中的 Git 操作（" + string.Join("、", inProgress) + "），已中止采纳。" };

        var headRes = await Run(git, checkout, ["rev-parse", "--verify", "HEAD^{commit}"]);
        if (headRes.ExitCode != 0)
            return Failure("无法读取目标工作区当前 HEAD。");
        string currentHead = headRes.Output.Trim();
        if (!string.Equals(currentHead, expectedBaseCommit, StringComparison.OrdinalIgnoreCase))
            return new { ok = false, drifted = true, status = $"目标工作区 HEAD 已变化（当前 {currentHead[..7]}，预期 {expectedBaseCommit[..7]}），请刷新预览并重新验证。" };

        var brRes = await Run(git, checkout, ["symbolic-ref", "--quiet", "HEAD"]);
        string? currentBranch = brRes.ExitCode == 0 ? BranchName(brRes.Output.Trim()) : null;
        if (!string.Equals(currentBranch ?? "", expectedBranch ?? "", StringComparison.Ordinal))
            return new { ok = false, drifted = true, status = $"目标分支已变更（当前 {currentBranch ?? "detached"}，预期 {expectedBranch ?? "detached"}），请刷新预览并重新确认。" };

        var dirtyRes = await Require(git, checkout, StatusArgs);
        if (dirtyRes.Output.Length > 0)
            return new { ok = false, drifted = true, status = "目标工作区在确认后出现未提交或未跟踪改动，已中止采纳以保护现有文件。请处理后刷新预览。" };

        // 3. 获取完整变更文件列表与完整无截断二进制安全补丁（绝不使用展示用截断补丁）
        var (diffFiles, totalAdd, totalDel, _, _) = await ComputeCommitDiffAsync(git, root, expectedBaseCommit, integrationCommit);
        if (diffFiles.Count == 0)
            return Failure("所选任务相对目标基线没有任何可采纳的文件改动。");

        // 检查集成结果文件中是否误夹带冲突标记
        await AssertNoConflictMarkersBatchAsync(git, root, integrationCommit,
            diffFiles.Where(f => f.Status != "D" && !f.Binary).Select(f => f.Path).ToList());

        // Bind the second phase to the exact plan already persisted by the UI.
        var adoptedFiles = await PlanFilesAsync(git, checkout, expectedBaseCommit, integrationCommit, diffFiles);
        // The direct native single-step API remains supported. Every journaled
        // call, including every WebView adoption, must supply the exact plan.
        bool hasJournal = body.TryGetProperty("plannedFiles", out var journal);
        if ((hasJournal || body.TryGetProperty("adoptionId", out _)) &&
            (journal.ValueKind != JsonValueKind.Array || !JsonElement.DeepEquals(journal, JsonSerializer.SerializeToElement(adoptedFiles))))
            return new { ok = false, drifted = true, status = "预写清单与当前磁盘或换行规则不一致，已停止采纳，请重新预览。" };

        // 直接使用 git diff --binary --output=<tempPatch> 写出完整无截断补丁（不受内存输出上限截断！）
        string tempPatch = Path.Combine(Path.GetTempPath(), $"tetra-dev-adopt-{Guid.NewGuid():N}.patch");
        try
        {
            var gen = await Run(git, root, ["diff", "--binary", "--no-ext-diff", "--no-textconv", "--no-color",
                $"--output={tempPatch}", expectedBaseCommit, integrationCommit]);
            if (gen.ExitCode != 0 || !File.Exists(tempPatch) || new FileInfo(tempPatch).Length == 0)
                return Failure("生成完整集成补丁失败：" + gen.Error.Trim());

            var check = await Run(git, checkout, ["apply", "--check", "--", tempPatch]);
            if (check.ExitCode != 0)
                return new { ok = false, drifted = true, status = "目标工作区补丁预检未通过（可能存在路径或内容冲突），未写入任何文件：" + check.Error.Trim() };

            // 仅写入目标工作区，不自动 git add、不 git commit、不 git push
            var apply = await Run(git, checkout, ["apply", "--", tempPatch]);
            if (apply.ExitCode != 0)
                return new { ok = false, interrupted = true, status = "写入目标工作区中断，请核对未完成记录：" + apply.Error.Trim() };

            // Never turn a concurrent edit into a trusted rollback fingerprint.
            var postIndexHashes = await ReadIndexBlobHashesBatchAsync(git, checkout, adoptedFiles.Select(x => x.path).ToList());
            foreach (var entry in adoptedFiles)
            {
                string full = Path.Combine(checkout, entry.path.Replace('/', Path.DirectorySeparatorChar));
                string? actual = File.Exists(full) ? ComputeFileSha256(full) : null;
                string? postIndexBlob = postIndexHashes.TryGetValue(entry.path, out var pib) ? pib : null;
                if (actual != entry.afterHash || postIndexBlob != entry.baseBlobHash)
                    return new { ok = false, interrupted = true, status = $"「{entry.path}」的写入内容或暂存区已变化，已保留现场。" };
            }

            string? requestedAdoptionId = Field(body, "adoptionId")?.Trim().ToLowerInvariant();
            string adoptionId = !string.IsNullOrEmpty(requestedAdoptionId) && IsDevRefName($"refs/tetra/dev/adoptions/{requestedAdoptionId}")
                ? requestedAdoptionId
                : "adopt-" + DateTime.UtcNow.ToString("yyyyMMdd-HHmmss") + "-" + Guid.NewGuid().ToString("N")[..6];
            string normCheckout = Path.TrimEndingDirectorySeparator(Path.GetFullPath(checkout));
            var adoptionMeta = new
            {
                adoptionId,
                folder = normCheckout,
                branch = currentBranch ?? "",
                baseCommit = expectedBaseCommit,
                integrationCommit,
                integrationTree = actualTree,
                snapshotHash = actualSnapshotHash,
                selectedTaskIds = selectedIds.ToArray()
            };
            await WriteGitMetaRefAsync(git, root, $"refs/tetra/dev/adoptions/{adoptionId}", adoptionMeta);
            await WriteGitMetaRefAsync(git, root, "refs/tetra/dev/adoptions/latest", adoptionMeta);

            return new
            {
                ok = true,
                adoptionId,
                folder = normCheckout,
                baseCommit = expectedBaseCommit,
                branch = currentBranch ?? "",
                integrationCommit,
                integrationTree = actualTree,
                snapshotHash = actualSnapshotHash,
                selectedTaskIds = selectedIds.ToArray(),
                fileCount = diffFiles.Count,
                additions = totalAdd,
                deletions = totalDel,
                adoptedFiles = adoptedFiles.ToArray(),
                adoptedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                status = $"已采纳到目标工作区（影响 {diffFiles.Count} 个文件，+{totalAdd} / -{totalDel}）。未自动提交或推送，请审阅后自行提交。"
            };
        }
        finally
        {
            try { if (File.Exists(tempPatch)) File.Delete(tempPatch); } catch { }
        }
    }

    private static async Task<object> DevRollback(string git, string root, string checkout, JsonElement body)
    {
        string? baseCommit = Field(body, "baseCommit")?.Trim();
        string? adoptionId = Field(body, "adoptionId")?.Trim().ToLowerInvariant();
        string? expectedBranch = body.TryGetProperty("expectedBranch", out var ebEl) && ebEl.ValueKind == JsonValueKind.String
            ? ebEl.GetString() : null;
        string? expectedFolder = Field(body, "expectedFolder");

        if (!IsCommitHash(baseCommit))
            return Failure("缺少有效的采纳基线提交，无法执行安全回滚。");

        // 若调用方未显式传入分支或目录，从本仓库受管采纳元数据引用中补全强制校验基准
        string? recordedRef = !string.IsNullOrEmpty(adoptionId) && IsDevRefName($"refs/tetra/dev/adoptions/{adoptionId}")
            ? $"refs/tetra/dev/adoptions/{adoptionId}"
            : "refs/tetra/dev/adoptions/latest";
        // An interrupted adoption may never have created its reference. An older
        // "latest" in the same repository is not proof of ownership.
        using var metaDoc = await ReadGitMetaRefAsync(git, root, recordedRef);
        if (metaDoc is not null)
        {
            var mRoot = metaDoc.RootElement;
            string? mBase = Field(mRoot, "baseCommit");
            if (string.Equals(mBase, baseCommit, StringComparison.OrdinalIgnoreCase))
            {
                expectedBranch ??= Field(mRoot, "branch");
                expectedFolder ??= Field(mRoot, "folder");
                if (string.IsNullOrEmpty(adoptionId)) adoptionId = Field(mRoot, "adoptionId");
            }
        }

        string normCheckout = Path.TrimEndingDirectorySeparator(Path.GetFullPath(checkout));
        if (!string.IsNullOrEmpty(expectedFolder))
        {
            string normExpected = Path.TrimEndingDirectorySeparator(Path.GetFullPath(expectedFolder));
            if (!WindowsPath.Equals(normCheckout, normExpected))
                return Failure($"当前工作树（{normCheckout}）与采纳目标工作树（{normExpected}）不一致，已拒绝回滚。");
        }

        // 1. 检查无进行中 Git 操作
        var inProgress = await DetectInProgressGitOpsAsync(git, checkout);
        if (inProgress.Count > 0)
            return Failure("目标工作区存在进行中的 Git 操作（" + string.Join("、", inProgress) + "），已拒绝自动回滚。");

        // 2. 强校验当前 HEAD 与当前分支（哪怕 HEAD 相同，切到其他分支如 personal-branch 也必须拒绝！）
        var headRes = await Run(git, checkout, ["rev-parse", "--verify", "HEAD^{commit}"]);
        if (headRes.ExitCode != 0) return Failure("无法读取目标工作区 HEAD。");
        string currentHead = headRes.Output.Trim();
        if (!string.Equals(currentHead, baseCommit, StringComparison.OrdinalIgnoreCase))
            return Failure($"目标工作区 HEAD 已推进至 {currentHead[..7]}（采纳基线为 {baseCommit[..7]}），为保护后续提交已拒绝自动回滚。");

        var brRes = await Run(git, checkout, ["symbolic-ref", "--quiet", "HEAD"]);
        string currentBranch = brRes.ExitCode == 0 ? BranchName(brRes.Output.Trim()) : "";
        if (expectedBranch is null)
            return Failure("缺少采纳时的原分支绑定记录，为避免跨分支误回滚已拒绝执行。");
        if (!string.Equals(currentBranch, expectedBranch, StringComparison.Ordinal))
            return Failure($"当前分支为「{(string.IsNullOrEmpty(currentBranch) ? "Detached HEAD" : currentBranch)}」，与采纳时原分支「{(string.IsNullOrEmpty(expectedBranch) ? "Detached HEAD" : expectedBranch)}」不一致，已拒绝回滚。");

        if (!body.TryGetProperty("adoptedFiles", out var filesEl) || filesEl.ValueKind != JsonValueKind.Array)
            return Failure("缺少采纳文件指纹清单，无法执行作用域回滚。");

        var reverted = new List<string>();
        var preservedUserEdits = new List<string>();
        var skipped = new List<string>();
        var remainingFiles = new List<JsonElement>();

        var rbItems = new List<JsonElement>();
        var rbPaths = new List<string>();
        foreach (var item in filesEl.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object) continue;
            string? rel = Field(item, "path");
            if (!IsValidRelativePath(rel)) continue;
            rbItems.Add(item);
            rbPaths.Add(rel);
        }
        var rbBaseEntries = await ReadCommitTreeEntriesBatchAsync(git, checkout, baseCommit, rbPaths);
        var rbIndexHashes = await ReadIndexBlobHashesBatchAsync(git, checkout, rbPaths);

        foreach (var item in rbItems)
        {
            string rel = Field(item, "path")!;
            bool existedBefore = item.TryGetProperty("existedBefore", out var eb) && eb.ValueKind == JsonValueKind.True;
            bool existsAfter = item.TryGetProperty("existsAfter", out var ea) && ea.ValueKind == JsonValueKind.True;
            string? afterHash = Field(item, "afterHash");

            // 3. 逐路径核验暂存区（Index）：采纳只写工作区、从不修改暂存区；
            //    若用户在暂存区对该路径有增/改/删，绝不能覆盖暂存区或工作区！
            string? expectedIndexBlob = existedBefore && rbBaseEntries.TryGetValue(rel, out var be) ? be.BlobHash : null;
            string? currentIndexBlob = rbIndexHashes.TryGetValue(rel, out var ib) ? ib : null;
            if (!string.Equals(currentIndexBlob ?? "", expectedIndexBlob ?? "", StringComparison.OrdinalIgnoreCase))
            {
                preservedUserEdits.Add($"{rel}（暂存区存在用户修改，已完整保留暂存区与工作区）");
                remainingFiles.Add(item.Clone());
                continue;
            }

            // 4. 逐路径核验工作区磁盘内容是否仍严格匹配采纳时指纹
            string full = Path.Combine(checkout, rel.Replace('/', Path.DirectorySeparatorChar));
            bool existsNow = File.Exists(full);
            string? beforeHash = Field(item, "beforeHash");
            if (existedBefore == existsNow && (!existsNow || ComputeFileSha256(full) == beforeHash))
                continue; // Never written, or already restored. No operation is needed.
            if (existsAfter)
            {
                if (!existsNow)
                {
                    preservedUserEdits.Add($"{rel}（采纳后已被手动删除，保留现状）");
                    remainingFiles.Add(item.Clone());
                    continue;
                }
                string currentHash = ComputeFileSha256(full);
                if (!string.Equals(currentHash, afterHash, StringComparison.OrdinalIgnoreCase))
                {
                    preservedUserEdits.Add($"{rel}（采纳后存在手工修改，已保留未覆盖）");
                    remainingFiles.Add(item.Clone());
                    continue;
                }
            }
            else if (existsNow)
            {
                preservedUserEdits.Add($"{rel}（采纳删除后又被手动新建，已保留未覆盖）");
                remainingFiles.Add(item.Clone());
                continue;
            }

            // 5. 安全恢复单个磁盘文件：绝不使用 git checkout <commit> -- <path>（防改写索引），绝不执行 git reset --hard / git clean
            if (!existedBefore)
            {
                try
                {
                    if (existsNow) File.Delete(full);
                    reverted.Add(rel);
                }
                catch (Exception ex)
                {
                    skipped.Add($"{rel}（删除失败：{ex.Message}）");
                    remainingFiles.Add(item.Clone());
                }
            }
            else
            {
                bool okWrite = await RestoreCheckoutFileAsync(git, checkout, baseCommit, rel, full, beforeHash, afterHash);
                if (okWrite) reverted.Add(rel);
                else
                {
                    skipped.Add($"{rel}（恢复工作区文件失败）");
                    remainingFiles.Add(item.Clone());
                }
            }
        }

        bool fullyReverted = preservedUserEdits.Count == 0 && skipped.Count == 0;
        if (fullyReverted && !string.IsNullOrEmpty(adoptionId) && metaDoc is not null &&
            Field(metaDoc.RootElement, "adoptionId") == adoptionId && Field(metaDoc.RootElement, "baseCommit") == baseCommit)
        {
            foreach (string reference in new[] { $"refs/tetra/dev/adoptions/{adoptionId}", "refs/tetra/dev/adoptions/latest" })
            {
                if (!IsDevRefName(reference)) continue;
                var lookup = await Run(git, root, ["show-ref", "--verify", "--hash", "--", reference]);
                string oid = lookup.Output.Trim();
                if (lookup.ExitCode != 0 || !IsCommitHash(oid)) continue;
                var payload = await Run(git, root, ["cat-file", "blob", oid]);
                if (payload.ExitCode == 0 && !payload.Truncated && payload.Output.Trim() == metaDoc.RootElement.GetRawText())
                    await Run(git, root, ["update-ref", "--no-deref", "-d", reference, oid]);
            }
        }

        string summary = $"已安全回滚 {reverted.Count} 个本批采纳文件" +
            (preservedUserEdits.Count > 0 ? $"，保留 {preservedUserEdits.Count} 个用户修改文件（含暂存区或工作区改动）" : "") +
            (skipped.Count > 0 ? $"，跳过 {skipped.Count} 项" : "") + "。";

        return new
        {
            ok = skipped.Count == 0,
            fullyReverted,
            revertedFiles = reverted.ToArray(),
            preservedUserEdits = preservedUserEdits.ToArray(),
            skippedFiles = skipped.ToArray(),
            remainingFiles = remainingFiles.ToArray(),
            status = summary
        };
    }
}
