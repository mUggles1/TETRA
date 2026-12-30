using System.Text;

internal sealed record PipelineStepSpec(
    string Id,
    string Agent,
    string Instruction,
    bool PauseAfter = false);

internal sealed record PipelineConfig(
    string HandoffMode, // "auto" | "manual"
    IReadOnlyList<PipelineStepSpec> Steps);

internal sealed record PipelineStepState(
    string Id,
    string Agent,
    string Instruction,
    bool PauseAfter,
    string Status, // "pending" | "running" | "waiting_receipt" | "done" | "failed" | "cancelled"
    string Output = "",
    string Error = "",
    string HandoffNote = "",
    long DurationMs = 0,
    int Attempts = 0);

internal sealed record PipelineRunState(
    string RunId,
    string Task,
    string HandoffMode,
    string ExecutionMode, // "cli" | "app"
    string Status, // "running" | "waiting_handoff" | "waiting_receipt" | "failed" | "cancelled" | "completed"
    int CurrentIndex,
    IReadOnlyList<PipelineStepState> Steps);

internal sealed record PipelinePromptBuildResult(
    string Prompt,
    bool CompleteContextPreserved,
    int IncludedPreviousSteps);

internal static class PipelineEngine
{
    internal static readonly string[] ValidAgents = ["gemini", "codex", "dsh", "claude"];
    internal const int MaxSteps = 12;
    internal const int MaxInstructionChars = 2000;
    internal const int DefaultPromptBudget = 11_600;

    internal static string AgentName(string agent) => agent switch
    {
        "gemini" => "哈基米",
        "codex" => "大白龙",
        "dsh" => "大肥鱼",
        "claude" => "大小姐",
        _ => agent
    };

    internal static string DefaultStepInstruction(string agent) => agent switch
    {
        "gemini" => "梳理需求目标、关键约束与分步实施方案。",
        "codex" => "根据前序方案完成具体实现、代码改动与自测说明。",
        "dsh" => "深入排查根因、边界风险与技术方案权衡。",
        "claude" => "审查代码质量、边界条件、安全隐患与回归测试覆盖。",
        _ => "基于前序上下文推进当前步骤并给出明确结论。"
    };

    internal static PipelineConfig NormalizeConfig(PipelineConfig? config)
    {
        string mode = string.Equals(config?.HandoffMode, "manual", StringComparison.OrdinalIgnoreCase)
            ? "manual"
            : "auto";
        var steps = new List<PipelineStepSpec>();
        if (config?.Steps is not null)
        {
            foreach (var step in config.Steps)
            {
                if (steps.Count >= MaxSteps) break;
                string agent = (step.Agent ?? "").Trim().ToLowerInvariant();
                if (!ValidAgents.Contains(agent, StringComparer.Ordinal)) continue;
                string id = string.IsNullOrWhiteSpace(step.Id) ? $"step-{steps.Count + 1}" : step.Id.Trim();
                string instruction = (step.Instruction ?? "").Trim();
                if (instruction.Length > MaxInstructionChars)
                    instruction = instruction[..MaxInstructionChars];
                steps.Add(new PipelineStepSpec(id, agent, instruction, step.PauseAfter));
            }
        }
        if (steps.Count == 0)
        {
            steps.AddRange([
                new PipelineStepSpec("step-1", "gemini", DefaultStepInstruction("gemini"), false),
                new PipelineStepSpec("step-2", "dsh", DefaultStepInstruction("dsh"), false),
                new PipelineStepSpec("step-3", "codex", DefaultStepInstruction("codex"), false),
                new PipelineStepSpec("step-4", "claude", DefaultStepInstruction("claude"), false),
            ]);
        }
        return new PipelineConfig(mode, steps);
    }

    internal static PipelineRunState CreateRun(
        string task,
        PipelineConfig? config,
        string executionMode = "cli",
        string? runId = null)
    {
        string cleanTask = (task ?? "").Trim();
        if (string.IsNullOrEmpty(cleanTask))
            throw new ArgumentException("流水线总任务不能为空。", nameof(task));
        var norm = NormalizeConfig(config);
        string execMode = string.Equals(executionMode, "app", StringComparison.OrdinalIgnoreCase) ? "app" : "cli";
        var steps = norm.Steps.Select(s => new PipelineStepState(
            s.Id,
            s.Agent,
            s.Instruction,
            s.PauseAfter,
            "pending")).ToList();
        return new PipelineRunState(
            string.IsNullOrWhiteSpace(runId) ? Guid.NewGuid().ToString("N") : runId,
            cleanTask,
            norm.HandoffMode,
            execMode,
            "running",
            0,
            steps);
    }

    internal static PipelineRunState MarkStepRunning(PipelineRunState run, int index)
    {
        ValidateStepIndex(run, index);
        var next = run.Steps.ToList();
        var cur = next[index];
        next[index] = cur with
        {
            Status = run.ExecutionMode == "app" ? "waiting_receipt" : "running",
            Error = "",
            Attempts = cur.Attempts + 1
        };
        return run with
        {
            Status = run.ExecutionMode == "app" ? "waiting_receipt" : "running",
            CurrentIndex = index,
            Steps = next
        };
    }

    internal static PipelineRunState CompleteStep(PipelineRunState run, int index, string output, long durationMs = 0)
    {
        ValidateStepIndex(run, index);
        var next = run.Steps.ToList();
        var cur = next[index];
        next[index] = cur with
        {
            Status = "done",
            Output = (output ?? "").Trim(),
            Error = "",
            DurationMs = Math.Max(0, durationMs)
        };
        bool hasNext = index + 1 < next.Count;
        if (!hasNext)
            return run with { Status = "completed", CurrentIndex = index, Steps = next };

        bool pauseForManual = run.HandoffMode == "manual" || cur.PauseAfter;
        return run with
        {
            Status = pauseForManual ? "waiting_handoff" : "running",
            CurrentIndex = index + 1,
            Steps = next
        };
    }

    internal static PipelineRunState AdvanceManualHandoff(PipelineRunState run, string? handoffNote = null)
    {
        if (run.Status != "waiting_handoff")
            throw new InvalidOperationException("当前流水线未处于等待手动交接状态。");
        int prevIndex = run.CurrentIndex - 1;
        var next = run.Steps.ToList();
        if (prevIndex >= 0 && prevIndex < next.Count && !string.IsNullOrWhiteSpace(handoffNote))
        {
            next[prevIndex] = next[prevIndex] with { HandoffNote = handoffNote.Trim() };
        }
        return MarkStepRunning(run with { Steps = next }, run.CurrentIndex);
    }

    internal static PipelineRunState FailStep(PipelineRunState run, int index, string error, string partialOutput = "", long durationMs = 0)
    {
        ValidateStepIndex(run, index);
        var next = run.Steps.ToList();
        var cur = next[index];
        next[index] = cur with
        {
            Status = "failed",
            Output = string.IsNullOrWhiteSpace(partialOutput) ? cur.Output : partialOutput.Trim(),
            Error = string.IsNullOrWhiteSpace(error) ? "步骤执行失败。" : error.Trim(),
            DurationMs = Math.Max(0, durationMs)
        };
        return run with { Status = "failed", CurrentIndex = index, Steps = next };
    }

    internal static PipelineRunState CancelRun(PipelineRunState run, string reason = "用户已取消流水线。")
    {
        var next = run.Steps.ToList();
        if (run.CurrentIndex >= 0 && run.CurrentIndex < next.Count)
        {
            var cur = next[run.CurrentIndex];
            if (cur.Status is "running" or "waiting_receipt" or "pending")
            {
                next[run.CurrentIndex] = cur with { Status = "cancelled", Error = reason };
            }
        }
        return run with { Status = "cancelled", Steps = next };
    }

    internal static PipelineRunState RetryStep(PipelineRunState run, int index, string? updatedInstruction = null)
    {
        ValidateStepIndex(run, index);
        var target = run.Steps[index];
        if (target.Status is not ("failed" or "cancelled"))
            throw new InvalidOperationException("仅失败或已取消的步骤支持原地重试。");
        // 要求前序步骤均已完成，确保完整上下文连贯
        for (int i = 0; i < index; i++)
        {
            if (run.Steps[i].Status != "done")
                throw new InvalidOperationException($"前序第 {i + 1} 步尚未完成，无法跳过重试。");
        }
        var next = run.Steps.ToList();
        string instruction = updatedInstruction is null ? target.Instruction : updatedInstruction.Trim();
        if (instruction.Length > MaxInstructionChars) instruction = instruction[..MaxInstructionChars];
        next[index] = target with
        {
            Instruction = instruction,
            Status = "pending",
            Error = ""
        };
        return MarkStepRunning(run with { Steps = next }, index);
    }

    /// <summary>
    /// 为流水线第 stepIndex 步组装完整上下文交接 Prompt。
    /// 优先保留全部前序步骤的完整输出原文；仅当总长度超过协议硬预算（默认 11600 字符）时，
    /// 才对最早步骤做温和尾部/中部保护并明确标注 CompleteContextPreserved=false。
    /// </summary>
    internal static PipelinePromptBuildResult BuildStepPrompt(
        PipelineRunState run,
        int stepIndex,
        string? projectContext = null,
        int maxChars = DefaultPromptBudget)
    {
        ValidateStepIndex(run, stepIndex);
        int budget = Math.Clamp(maxChars, 1200, CliProviderBridge.MaxPromptLength);
        var current = run.Steps[stepIndex];
        string stepInstruction = string.IsNullOrWhiteSpace(current.Instruction)
            ? DefaultStepInstruction(current.Agent)
            : current.Instruction.Trim();

        var header = new StringBuilder();
        if (!string.IsNullOrWhiteSpace(projectContext))
        {
            header.AppendLine(projectContext.Trim());
            header.AppendLine();
        }
        header.AppendLine($"[多成员接力流水线 · 第 {stepIndex + 1}/{run.Steps.Count} 步 · 当前负责：{AgentName(current.Agent)}]");
        header.AppendLine("总任务：");
        header.AppendLine(run.Task);
        header.AppendLine();
        header.AppendLine("成员次序：" + string.Join(" → ", run.Steps.Select((s, i) =>
            $"{i + 1}.{AgentName(s.Agent)}" + (i == stepIndex ? "（当前）" : s.Status == "done" ? "（已完成）" : ""))));

        var footer = new StringBuilder();
        footer.AppendLine();
        footer.AppendLine($"[本步指令（第 {stepIndex + 1} 步 · {AgentName(current.Agent)}）]");
        footer.AppendLine(stepInstruction);
        if (stepIndex > 0 && !string.IsNullOrWhiteSpace(run.Steps[stepIndex - 1].HandoffNote))
        {
            footer.AppendLine();
            footer.AppendLine("[人工交接补充说明]");
            footer.AppendLine(run.Steps[stepIndex - 1].HandoffNote);
        }
        footer.AppendLine();
        footer.Append("请基于以上上下文直接产出本步结果，供后续交接或最终汇总使用。");

        var prevDone = new List<(int Index, PipelineStepState Step)>();
        for (int i = 0; i < stepIndex; i++)
        {
            if (run.Steps[i].Status == "done")
                prevDone.Add((i, run.Steps[i]));
        }

        string required = (header.ToString() + footer.ToString()).Trim();
        if (required.Length > budget)
            throw new InvalidOperationException($"第 {stepIndex + 1} 步必需内容共 {required.Length} 字，超过 {budget} 字。请缩短任务、指令或交接说明。");
        if (prevDone.Count == 0)
            return new(required, true, 0);

        static string FormatPrevBlock(int idx, PipelineStepState step, string body)
        {
            string instr = string.IsNullOrWhiteSpace(step.Instruction)
                ? DefaultStepInstruction(step.Agent)
                : step.Instruction;
            var sb = new StringBuilder();
            sb.AppendLine($"--- 第 {idx + 1} 步 · {AgentName(step.Agent)}（指令：{instr}）---");
            sb.AppendLine(body);
            if (!string.IsNullOrWhiteSpace(step.HandoffNote))
            {
                sb.AppendLine($"[交接补充] {step.HandoffNote}");
            }
            return sb.ToString().TrimEnd();
        }

        var fullPrevSection = new StringBuilder();
        fullPrevSection.AppendLine();
        fullPrevSection.AppendLine("[前序步骤完整上下文]");
        foreach (var (idx, step) in prevDone)
        {
            fullPrevSection.AppendLine(FormatPrevBlock(idx, step, step.Output));
        }

        string fullPrompt = (header.ToString() + fullPrevSection.ToString() + footer.ToString()).Trim();
        if (fullPrompt.Length <= budget)
            return new PipelinePromptBuildResult(fullPrompt, true, prevDone.Count);

        string notice = Environment.NewLine + "[前序上下文已裁剪，原文保留在流水线面板]";
        int remaining = budget - required.Length - notice.Length;
        if (remaining < 0)
            return new(required, false, prevDone.Count);

        string separator = Environment.NewLine;
        string marker = separator + "…[已省略]…" + separator;
        var trimmed = new StringBuilder(notice);
        for (int i = 0; i < prevDone.Count; i++)
        {
            var (idx, step) = prevDone[i];
            string body = FormatPrevBlock(idx, step, step.Output);
            int cap = remaining / (prevDone.Count - i) - separator.Length;
            if (cap < marker.Length + 2) continue;
            if (body.Length > cap)
            {
                int keep = cap - marker.Length;
                int head = (keep + 1) / 2;
                int tail = body.Length - keep / 2;
                if (char.IsHighSurrogate(body[head - 1])) head--;
                if (char.IsLowSurrogate(body[tail])) tail++;
                body = body[..head] + marker + body[tail..];
            }
            trimmed.Append(separator).Append(body);
            remaining -= body.Length + separator.Length;
        }
        return new((header.ToString() + trimmed.ToString() + footer.ToString()).Trim(), false, prevDone.Count);
    }

    private static void ValidateStepIndex(PipelineRunState run, int index)
    {
        if (index < 0 || index >= run.Steps.Count)
            throw new ArgumentOutOfRangeException(nameof(index), "流水线步骤序号越界。");
    }
}
