using System.Text.Json;
using System.Text.RegularExpressions;

internal sealed partial class TetraWindow
{
    // The window only accepts evidence for the integration the native Git bridge
    // actually produced. A renderer boolean alone cannot authorize a manual merge.
    private sealed class IntegrationReview(string folder, string commit, string tree, string snapshot,
        string integrationId, bool manual, string patch, string digest, bool complete)
    {
        internal string Folder => folder;
        internal string Commit => commit;
        internal string Tree => tree;
        internal string Snapshot => snapshot;
        internal string Id => integrationId;
        internal bool Manual => manual;
        internal string Patch => patch;
        internal string Digest => digest;
        internal bool Complete => complete;
        internal bool Tested;
        internal bool Running;
        internal int Covered;
        internal int Next;
        internal int Count;
        internal HashSet<string> Tokens { get; } = new(StringComparer.Ordinal);
        internal bool Passed => !Manual || (Complete && Tested && !Running && Count > 0 &&
            Next == Count && Covered == Patch.Length && Tokens.Count == Count);
    }

    private IntegrationReview? currentIntegration;

    private static bool Flag(JsonElement data, string name) => data.ValueKind == JsonValueKind.Object &&
        data.TryGetProperty(name, out var item) && item.ValueKind == JsonValueKind.True;

    private static int ReadNumber(JsonElement data, string name) => data.ValueKind == JsonValueKind.Object &&
        data.TryGetProperty(name, out var item) && item.ValueKind == JsonValueKind.Number && item.TryGetInt32(out int n) ? n : -1;

    private async Task<object> HandleIntegrationAsync(string type, JsonElement body)
    {
        var active = currentIntegration;
        string folder = GetString(body, "folder") ?? "";
        bool refresh = type == "gitDevPreview" ||
            (type == "gitDevConflictWorktree" && string.Equals(GetString(body, "action")?.Trim(), "recheck", StringComparison.OrdinalIgnoreCase));
        if (refresh) currentIntegration = null;
        if (type is "gitDevAdoptPrepare" or "gitDevAdopt")
        {
            if (active is null || folder != active.Folder || GetString(body, "checkout") != folder ||
                GetString(body, "integrationCommit") != active.Commit || GetString(body, "integrationTree") != active.Tree ||
                GetString(body, "snapshotHash") != active.Snapshot || !active.Passed)
                return new { ok = false, drifted = true, status = "当前集成快照不匹配或缺少完整审查和联合测试，未写入目标文件。" };
            return await git.Handle(type, body);
        }
        bool testing = type == "gitDevIntegrationTest" && active?.Manual == true;
        if (testing) active!.Tested = false;
        var response = await git.Handle(type, body);
        if (!refresh && !testing) return response;
        var data = JsonSerializer.SerializeToElement(response, JsonFormat);
        if (!Flag(data, "ok") || Flag(data, "conflicted")) return response;
        if (testing)
        {
            active!.Tested = active == currentIntegration && folder == active.Folder &&
                GetString(body, "integrationId") == active.Id && GetString(data, "integrationCommit") == active.Commit &&
                Flag(data, "started") && ReadNumber(data, "exitCode") == 0 && !Flag(data, "cancelled") && !Flag(data, "timedOut");
            return response;
        }
        if (!data.TryGetProperty("overall", out var overall) || !Flag(overall, "hasChanges") ||
            GetString(data, "integrationCommit") is not string commit || GetString(data, "integrationTree") is not string tree ||
            GetString(data, "integrationId") is not string id || GetString(data, "snapshotHash") is not string snapshot) return response;
        bool manual = type == "gitDevConflictWorktree" || Flag(data, "requiresReview");
        string patch = manual ? GetString(overall, "patch") ?? "" : "";
        string digest = GetString(overall, "patchHash") ?? "";
        bool complete = manual && !Flag(overall, "truncated") && digest.Length == 64 &&
            patch.StartsWith("diff --git ", StringComparison.Ordinal) && patch.IndexOfAny(['\0', '\uFFFD']) < 0 &&
            overall.TryGetProperty("files", out var files) && files.ValueKind == JsonValueKind.Array &&
            files.GetArrayLength() == ReadNumber(overall, "fileCount") &&
            Regex.Matches(patch, "^diff --git ", RegexOptions.Multiline).Count == files.GetArrayLength() &&
            files.EnumerateArray().All(f => !Flag(f, "binary"));
        currentIntegration = new IntegrationReview(folder, commit, tree, snapshot, id, manual, patch, digest, complete);
        return response;
    }

    private async Task<object> ReviewSegmentAsync(JsonElement body, JsonElement segment)
    {
        var active = currentIntegration;
        if (active is not { Manual: true, Complete: true, Running: false } ||
            GetString(body, "agent") != "claude" || GetString(body, "permissionMode") != "readonly" ||
            GetString(body, "folder") != active.Folder || !Flag(body, "managedTask") || Flag(body, "enableSession") ||
            !string.IsNullOrEmpty(GetString(body, "sessionId")) || GetString(segment, "snapshotHash") != active.Snapshot ||
            GetString(segment, "integrationCommit") != active.Commit || GetString(segment, "patchHash") != active.Digest)
            return new { ok = false, status = "只读审查请求与实际快照、目录或运行权限不匹配。" };

        int index = ReadNumber(segment, "index"), count = ReadNumber(segment, "count");
        int start = ReadNumber(segment, "start"), end = ReadNumber(segment, "end"), offset = ReadNumber(segment, "offset");
        string token = GetString(segment, "token") ?? "";
        string prompt = GetString(body, "prompt") ?? "";
        if (index == 0)
        {
            active.Count = count;
            active.Next = active.Covered = 0;
            active.Tokens.Clear();
        }
        // Check the exact unmodified substring passed to the CLI, in order and
        // with no gaps. The cursor advances only on a fresh, successful verdict.
        if (index < 0 || index != active.Next || index >= count || count != active.Count ||
            start != active.Covered || end <= start || end > active.Patch.Length ||
            (end == active.Patch.Length) != (index + 1 == count) ||
            offset < 0 || offset > prompt.Length - (end - start) ||
            !prompt.AsSpan(offset, end - start).SequenceEqual(active.Patch.AsSpan(start, end - start)) ||
            !prompt.Contains(active.Commit, StringComparison.Ordinal) || !prompt.Contains(active.Snapshot, StringComparison.Ordinal) ||
            !Regex.IsMatch(token, @"\ATETRA_[0-9a-f]{32}\z") || !prompt.Contains(token, StringComparison.Ordinal) ||
            !active.Tokens.Add(token))
            return new { ok = false, status = "审查分段与原始 Git 差异不一致，已阻止采纳。" };

        active.Running = true;
        try
        {
            var response = await RunCliAsync(body);
            if (active != currentIntegration) return new { ok = false, status = "快照已更新，旧的审查回执无效。" };
            if (response is CliRunResult { Ok: true, ExitCode: 0, Cancelled: false, TimedOut: false, Truncated: false } result)
            {
                string text = result.Output.Trim();
                int last = text.LastIndexOf('\n');
                if (last > 0 && text[(last + 1)..].Trim() == token + " PASS" &&
                    !string.IsNullOrWhiteSpace(text[..last]) &&
                    !Regex.IsMatch(text[..last], @"TETRA_[a-f0-9]{32}\b", RegexOptions.IgnoreCase))
                {
                    active.Next++;
                    active.Covered = end;
                }
            }
            return response;
        }
        finally { active.Running = false; }
    }
}
