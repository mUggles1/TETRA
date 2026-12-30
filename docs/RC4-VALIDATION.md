# TETRA RC.4 rev3 加固版

[下载预发布版](https://github.com/mUggles1/TETRA/releases/tag/v1.0.0-rc.4-rev3) · [并行开发和恢复指南](RC4.md) · [稳定版 v0.6.0](https://github.com/mUggles1/TETRA/releases/tag/v0.6.0)

这个版本适合在有测试命令的本地 Git 项目上试用。你可以让大白龙（Codex）在隔离工作树中实现功能，让大小姐（Claude）只读审查。TETRA 会分别记录实现、测试和复测结果。采纳前可以预览总体差异，确认后写回目标工作区。提交和推送仍由你决定。

## 先在独立目录试用

Windows x64 需要 .NET 9 Desktop Runtime 和 WebView2 Runtime。使用工作树时还需要 Git for Windows。自动开发需要配置并登录相应的 CLI，实际测试命令所用的工具也需要本机安装。桌面模式支持手动交接，模型服务与额度由使用者自行提供。

1. 下载安装器或便携包，核对同一发布页提供的 `SHA256SUMS.txt`。安装器未签名。安装或解压至新目录。
2. 先退出已有的 TETRA，包括托盘实例。不同版本默认共用本机数据。切换版本前备份工作区和 `%LOCALAPPDATA%\TETRA`。已自定义数据目录的用户请备份该目录。
3. 如需独立试用，在解压目录或包含 `TETRA.exe` 的安装目录打开一个新的 PowerShell 窗口，执行以下命令。两个目录设置只作用于本次终端及它启动的子进程。

```powershell
$preview = Join-Path $env:LOCALAPPDATA 'TETRA-Preview\rc4-rev3'
$env:TETRA_DATA_DIR = Join-Path $preview 'data'
$env:TETRA_LOG_DIR = Join-Path $preview 'logs'
New-Item -ItemType Directory -Force -Path $env:TETRA_DATA_DIR,$env:TETRA_LOG_DIR | Out-Null
Start-Process -FilePath .\TETRA.exe
```

4. 选择有初始提交的干净测试仓库，检查分支、工具权限与项目测试命令。测试命令会在本机执行，只运行你信任的命令。工作树隔离文件改动，模型调用仍可能将任务和所选上下文发送到相应服务。
5. 回退时退出预览版，关闭试用终端，再启动原版本。若曾共享数据目录，请先保留新版数据副本，再恢复该版本对应的备份。

## 一个实际跑通的开发计划

以视频进度摘要为例。给定总时长 120 秒、进度 37.5%，需要得到 `进度 37.5% · 剩余 01:15`。先提供项目说明与验证器，然后将下列三项放入队列。

| 任务 | 验收条件 | 依赖 |
| --- | --- | --- |
| A · `clamp.cjs` | 将进度限制在 0 到 100 之间，保留小数 | 无 |
| B · `duration.cjs` | 将非负整数秒格式化为分秒，3,600 秒输出 `60:00` | 无 |
| C · `summary.cjs` | 调用 A、B，按四舍五入后的剩余秒数生成摘要 | A 和 B |

本次真实试验中，A 的审查与 B 的实施重叠 47.26 秒。C 在上游快照合成并通过前置测试后才启动。最终三项各经历一次实现、两次测试和一次只读审查，零返工。联合测试通过后，目标仓库只新增了三个预期文件，原始验证器和 HEAD 未改变。两次冷启动均保留采纳记录，恢复只读，未重复派单。

## 验证范围

2026 年 12 月 29 日在 Windows x64 完成。各项数字按各自测试范围统计。

| 检查 | 结果 |
| --- | --- |
| 长稳脚本 | 修正了按路径子串误计工作树的问题。原现场误报由 7 降为 0，8 组对照通过，含 5 个应拒绝场景 |
| 连续运行 | 单次窗口和引擎共同活动 4 小时 1 分 1.695 秒，483 次外部采样。之前中断的运行均未计入 |
| Git 与窗口 | 303 文件合成仓库，279 轮共 837 次任务及联合测试成功，另有 46 次预定取消。窗口完成 2,877 轮切换和 575 次重开 |
| 现场保留 | 55 个预期保留的冲突工作树，无泄漏任务工作树。仍保留 279 个空批次目录 |
| 专项回归 | 工作树保护 7 项、重启恢复 17 项、写盘恢复 40 项、冲突审查 79 项，共 143/143 通过 |
| 补充回归 | 8 组 JavaScript、27 项原生、26 项窗口检查通过 |
| 真实协作 | 最终一轮启动 3 次 Codex 与 3 次 Claude，48 项交叉核验通过。样例另通过 16 项行为约定和 9,746 项边界检查 |

**测试边界**　长稳没有连续调用模型。窗口与冲突专项回归使用可控的模型响应。真实协作使用预设的三项计划和隔离测试宿主，自动完成启用写入、启动队列、联合测试和采纳的预定确认。未覆盖其他模型、自动拆解任意需求、托盘及全局快捷键的所有场景。

**已知限制**　正式通过前，两次尝试分别遇到服务额度限制和 Windows CLI 运行环境不兼容，均未采纳改动。独立 Codex CLI 从桌面客户端继承注册标记时可能无法启动写入沙箱。最终仅调整测试子进程环境，保留工作区写入沙箱。建议从普通终端验证 CLI 能在一次性项目中实际写入文件。避免仅凭进程返回 0 就判定成功。

**计时说明**　第一次 Claude 调用的系统创建时间比应用记录的开始时间早约 2.61 秒，旧检查匹配 5/6。应用在 `Process.Start` 返回后记录开始时间。将启动前日志、Windows 进程创建、父子进程号、权限及退出记录对应后，六次调用均能核实。原始日志和个人工作区不在公开附件中。

## 构建和复查

发行版 `BUILD.txt` 记录了发布页 `TETRA-Source-1.0.0-rc.4-rev3.zip` 的 SHA-256。该附件是构建时使用的 112 个文件。GitHub 自动生成的源码压缩包还包含仓库元数据文件、本文和附加 QA 工具，压缩包校验值会不同。

使用 Windows x64、PowerShell 7、.NET 9 SDK、Git 与 Node.js 22 或更新版本。在仓库根目录运行以下命令。窗口检查需要交互式 Windows 桌面。附加脚本位于 Git 标签和 GitHub 自动源码包的 `work/tetra-qa`。

```powershell
$ErrorActionPreference = 'Stop'
foreach ($suite in 'context','loop','planner','queue','recovery','task-center','parallel','rev3') {
    node ".\work\tetra-desktop\verify-$suite.cjs"
    if ($LASTEXITCODE) { throw "Failed suite $suite" }
}
node .\work\tetra-desktop\build.cjs
if ($LASTEXITCODE) { throw 'UI build failed' }
dotnet run --project .\work\tetra-desktop.Tests -c Release
if ($LASTEXITCODE) { throw 'Native tests failed' }
$out = Join-Path ([IO.Path]::GetTempPath()) ("tetra-check-" + [guid]::NewGuid().ToString('N'))
dotnet publish .\work\tetra-desktop\TETRA.csproj -c Release -o $out
if ($LASTEXITCODE) { throw 'Publish failed' }
& .\work\tetra-qa\verify-git-window.ps1 -Executable "$out\TETRA.exe"
```

[窗口检查](../work/tetra-qa/verify-git-window.ps1)在 180 秒时核对当次进度。如果过去 90 秒已完成并行阶段、集成截图尚未生成，脚本会再等最多约 90 秒。收到顺序正确、非空且时间有效的集成截图后，最多再等 30 秒收尾。退出码、窗口字段和仓库状态均须通过。截图只用于判断是否有理由继续等待。

[计时对照脚本](../work/tetra-qa/window-guard-controls.ps1)覆盖正常结束、非零退出、过期或空截图、延迟生成和卡住等情况。[工作树测试](../work/tetra-qa/engine/Program.cs)包含用于该测试仓库结构的只读 `--audit` 模式。它按完整路径区分根仓库、保留冲突和遗留任务。请在专用测试目录中运行这些工具。

发布页的原始源码附件保留了构建时使用的窗口脚本。使用较慢的磁盘时，旧脚本可能在应用生成完整报告前超时。复查时建议使用 Git 标签中的附加脚本。
