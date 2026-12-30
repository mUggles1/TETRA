# TETRA 1.0.0 RC2 · 自动开发闭环

这个版本给接力流水线增加了三项能力。你可以用项目测试阻止错误交接，把明确的审查意见送回实现者，也可以在本机单独跑测试。

## 第一次使用

1. 打开项目，关联一个本地目录。建议先在独立 Git Worktree 试用，保留手头未提交的修改。
2. 打开「多成员接力流水线」，选择「独立测试」，输入项目本身的测试命令，确认路径并执行。以 TETRA 源码根目录为例，可用 `node work/tetra-desktop/verify-context.cjs`。这一步只运行本地命令，不需要模型账号。
3. 确认 Codex 与 Claude CLI 已在本机登录。将执行通道设为「CLI 直连」，确认「工作区写入」。Gemini 与 DSH 可以继续使用桌面模式。
4. 选择「自动开发闭环」，填写任务和验收要求。预设将大白龙设为实现者、大小姐设为只读审查者。若另行编排，最后两步须为不同成员实现与只读审查，之前的步骤须只读。使用自动交接并关闭逐步暂停。
5. 核对测试命令、单次超时和返工上限。启动后，在确认框里再次检查目录和命令。完成后查看返工记录、任务中心和 Git 差异，决定是否提交。

## 谁作出通过决定

| 环节 | 继续条件 | 其他结果 |
| --- | --- | --- |
| 实现 | CLI 正常返回 | 调用失败时保留现场 |
| 项目测试 | 命令实际启动并返回 0 | 可处理的非零退出码连同日志节选退回实现者 |
| 只读审查 | 收到附有依据的本轮明确通过标记 | 明确退回时发送意见，缺少结论或输出截断时暂停 |
| 最终复测 | 在相同目录重新执行已确认的命令，退出码为 0 | 失败仍会拦住完成状态 |

测试失败与审查退回共用一个返工上限。默认两次，可设为一至五次。两人预设按默认上限最多自动调用六次 CLI。额外手动启动或重试另计。命令超时、手动取消、目录切换或测试未能启动时，检查现场后再继续。手动重试审查会先重跑测试。

只需要测试把关时，可以开启「自动验收」并关闭「自动返工」。模型正常返回后仍要通过本地测试，失败时可选择「仅重跑测试」。普通桌面交接保留手动回执。

## 权限与数据

- 独立测试也以当前 Windows 用户权限执行命令。成员只读权限仅约束对应 CLI。测试脚本可以修改文件，可能调用外部服务。只运行已检查的脚本，避免将密钥写进命令、测试输出或项目上下文。
- 测试命令与超时按项目保存在本机。单次超时为 5 至 300 秒。每轮命令和目录在确认后锁定，重启不会自动继续写入。
- 独立测试保留当前窗口中本项目最近三次结果。流水线测试节选进入工作区的交接记录，必要部分会随任务交给下一位成员。日志会尝试遮盖常见敏感字段，仍需自行检查。
- 测试通过只说明这条命令在当次运行中成功。覆盖范围由项目测试决定。TETRA 不会因闭环通过而自动提交或推送代码。

## 安装与回退

Windows x64 需要 .NET 9 Desktop Runtime 与 Edge WebView2 Runtime。Git 功能还需要 Git for Windows。请核对 SHA256SUMS.txt。安装包与便携版未做 Authenticode 签名。安装程序会在所选位置新建 TETRA 目录，已存在同名目录时拒绝覆盖。

更换版本前退出托盘程序并备份 `%LOCALAPPDATA%\TETRA`，如设置过 `TETRA_DATA_DIR` 则备份相应目录。使用独立试用配置可分开保存不同版本的数据。回退时先退出新版，再用旧版及原数据副本启动。

## 从源码检查

在 Windows x64 的 PowerShell 7 中，使用 .NET 9 SDK、Git 和 Node.js 22 或更新版本。从源码根目录执行以下命令。

```powershell
node work/tetra-desktop/verify-context.cjs
node work/tetra-desktop/verify-loop.cjs
node work/tetra-desktop/verify-task-center.cjs
node work/tetra-desktop/build.cjs
dotnet run --project work/tetra-desktop.Tests -c Release
dotnet publish work/tetra-desktop/TETRA.csproj -c Release -o dist
.\work\tetra-desktop\verify-git-window.ps1 -Executable .\dist\TETRA.exe
```

窗口回归使用临时 Git 项目、受控模型回执与本机真实 Node 进程。它不会消耗模型额度。完整构建与安装检查可运行 `.\work\tetra-desktop\release.ps1`。要验证真实模型接力，请按「第一次使用」另行运行，并核对实际回执和工作目录。
