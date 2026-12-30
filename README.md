[![TETRA · 点击下载 1080p 宣传片](docs/eclipse.jpg)](https://github.com/mUggles1/TETRA/releases/download/v0.6.0/TETRA-Promo-1080p.mp4)

# TETRA · 四体协作工作台

在 Windows 上把同一个任务交给多个 AI，接着审查代码、运行测试，最后选择要采纳的改动。

**稳定版 v0.6.0**　[下载 Windows x64 便携版](https://github.com/mUggles1/TETRA/releases/download/v0.6.0/TETRA-Windows-x64-v0.6.0.zip)　·　[宣传片 · 41 秒 / 1080p](https://github.com/mUggles1/TETRA/releases/download/v0.6.0/TETRA-Promo-1080p.mp4)　·　[版本与校验文件](https://github.com/mUggles1/TETRA/releases/tag/v0.6.0)

**预发布版 v1.0.0-rc.4-rev3 加固版**　[安装包与便携版](https://github.com/mUggles1/TETRA/releases/tag/v1.0.0-rc.4-rev3)　·　[完整源码](https://github.com/mUggles1/TETRA/tree/v1.0.0-rc.4-rev3)　·　[独立试用与验收结果](https://github.com/mUggles1/TETRA/blob/v1.0.0-rc.4-rev3/docs/RC4-VALIDATION.md)

RC.4 支持按依赖并行开发。每项任务使用独立 Git 工作树，实施、测试、只读审查和复测通过后，再汇总差异、运行联合测试，由你确认采纳。首次试用建议使用新目录和独立数据目录。下文的下载说明、演示与构建命令对应 `main` 分支的稳定版。

[![TETRA 的四体星盘与四位成员 · 点击查看原尺寸星盘](docs/preview.webp)](docs/orbit.jpg)

## 从一个任务开始

假设播放器偶尔显示 101% 的进度。你可以在输入框里写下这条任务。

> @Codex @Claude 把播放进度限制在 0 到 100 之间，保留小数。先说明你的方案和边界测试。

- **并行任务**　让两位成员分别回答，在同一个侧栏查看各自的回执。
- **接力流水线**　先让大白龙实现，再把输出交给大小姐审查。可逐步确认，也可自动继续。长历史会标明裁剪，必需内容超限时会提示你精简。
- **隔离竞技**　关联 Git 仓库后，在独立 Worktree 中让成员各写一版。运行同一条测试命令，并排查看 Diff，确认后将选中的方案采纳到主工作区。

| 星体 | 成员 | 示例分工 |
| --- | --- | --- |
| 哈基米 | Gemini / Antigravity | 拆解需求和协调任务 |
| 大白龙 | Codex | 实现与自测 |
| 大肥鱼 | DSH / DeepSeek Harness | 分析与排障 |
| 大小姐 | Claude | 审查与边界测试 |

![可配置的接力流水线](docs/pipeline.jpg)

![隔离竞技台示例，展示统一测试和并排差异](docs/arena.jpg)

宣传片和上图采用示例项目数据演示流程。实际回复、耗时和可用权限取决于本机配置。

## 在 Windows 上运行

1. 准备 Windows x64、[.NET 9 桌面运行时 x64](https://dotnet.microsoft.com/download/dotnet/9.0) 和 [Microsoft Edge WebView2 Runtime](https://developer.microsoft.com/microsoft-edge/webview2/)。Git 功能需要安装 [Git for Windows](https://git-scm.com/download/win)。
2. 下载并完整解压 ZIP，保留 `ui` 和依赖文件，双击 `TETRA.exe`。
3. 从「桌面连接」检查要用的成员。按需安装对应客户端或 CLI，并在本机完成登录。TETRA 不附带模型、账号或调用额度。
4. **桌面 App 模式**用于打开客户端并交接草稿，可手工录入回执。**CLI 直连**用于自动执行、接收输出和流水线接力。建议先用只读模式体验项目分析，修改代码时再选择工作区写入。
5. 使用隔离竞技时，先关联有初始提交的本地 Git 仓库。采纳时已有改动可能暂存在 Stash。回滚前会检查 HEAD 和工作区状态，恢复后保留备份。测试命令会在对应 Worktree 中执行。

工作区与设置默认保存在 `%LOCALAPPDATA%\TETRA`。任务内容和勾选的项目上下文会交由所选客户端处理。调用费用按各服务自己的计费方式结算。

**星盘操作**　拖动调整视角，滚轮缩放，单击星球聚焦，按 R 复位。开场可点击或按 Esc 跳过，Alt + 单击左上角 TETRA 重播。

## 从源码构建

使用 Windows x64、.NET 9 SDK、Node.js 22 或更高版本和 Git。在仓库根目录的 PowerShell 中执行以下命令。

```powershell
node work/tetra-desktop/build.cjs
dotnet run --project work/tetra-desktop.Tests -c Release
dotnet publish work/tetra-desktop/TETRA.csproj -c Release -o dist
.\dist\TETRA.exe
```

前端构建会将星盘、开场着色器和工作台界面打包到 `work/tetra-desktop/ui`。需要回归检查时，可在运行发布版前执行以下脚本。它使用临时 Git 仓库和受控的 AI 回执，验证真实窗口、项目关联、接力、竞技、采纳与回滚。

```powershell
.\work\tetra-desktop\verify-git-window.ps1 -Executable .\dist\TETRA.exe
```

## 鸣谢与许可

星盘部分源自 [AFangTeam/TriBody-Agents](https://github.com/AFangTeam/TriBody-Agents)，亮星数据来自 [d3-celestial](https://github.com/ofrohn/d3-celestial)。相关版权声明和许可见 [第三方声明](THIRD-PARTY-NOTICES.txt)。仓库公开提供 TETRA 完整构建源码，第三方许可适用于各自对应的内容。

## 代码与品牌授权

TETRA 在 `work/` 下的原创代码采用 [Mozilla Public License 2.0](LICENSE)，包括 v0.6.0 的对应代码。具体范围见 [NOTICE](NOTICE)。允许商用和二次开发。对外分发可执行版本时，请告知接收者如何获取该版本中受 MPL 保护的源码及其修改，并保留许可及第三方声明。独立编写且不含受保护代码的新文件可以采用其他许可。

折面 T 标识、头像、截图及宣传片单独管理。发布修改版或分享素材前，请查看[品牌使用规范](TRADEMARK.md)和[素材授权](ASSETS-LICENSE.md)。
