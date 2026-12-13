# Moodly 开发与测试

[中文首页](../README.md) · [English](../README.en.md) · [使用手册](USER_GUIDE.md) · [Agent 接入](../AGENT-SETUP.md)

如果只想下载课件，直接使用[发布页](https://github.com/Littlefrog5/moodle-course-downloader/releases/tag/v1.3.0-20261213)的安装包即可。下面的命令供维护者在 Windows 11 x64 上从仓库根目录运行。

## 从源码运行

准备 PowerShell 7、[global.json](../global.json) 指定的 .NET SDK（`10.0.404`，允许 `latestPatch`）和 WebView2 Runtime。首次还原依赖需访问 `NuGet.Config` 中的 NuGet 源。检查工作台脚本语法还需要 Node.js。只有打包时才需要 NSIS 和 WebView2 安装文件。

如果 SDK 已加入 `PATH`，可以直接启动桌面程序：

```powershell
dotnet run --project .\src\MoodleCourseDownloader -c Release
```

开发版和安装版会读取同一 Windows 用户的应用数据。切换版本前先退出另一版，避免同时写同一账号的分类记录。测试界面时优先使用下面的模拟环境。

## 本地测试

以下命令使用放在 `.tools\dotnet` 的本地 SDK。仓库不包含该目录；使用系统 SDK 时，把 `& .\.tools\dotnet\dotnet.exe` 换成 `dotnet`。环境变量只影响当前 PowerShell 进程及其子进程。

```powershell
$env:DOTNET_CLI_HOME = Join-Path $PWD.Path '.tools\cli-home'
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
$env:NUGET_PACKAGES = Join-Path $PWD.Path '.tools\nuget'
$env:NUGET_HTTP_CACHE_PATH = Join-Path $PWD.Path '.tools\nuget-http-cache'
& .\.tools\dotnet\dotnet.exe run --project .\tests\MoodleCourseDownloader.Tests -c Release
& .\.tools\dotnet\dotnet.exe run --project .\tests\MoodleCourseDownloader.WorkspaceTests -c Release -r win-x64 --self-contained
& .\tests\Verify-WorkspaceProtocol.ps1
Get-ChildItem .\src\MoodleCourseDownloader\Workspace\*.js | ForEach-Object { node --check $_.FullName; if ($LASTEXITCODE) { throw $_.Name } }
```

工作台测试会打开真实的 WebView2 窗口，使用隔离的浏览器数据、临时账号库和模拟 Moodle 响应，不访问校方网页。将下列参数之一加到工作台测试命令末尾，可以单独验证某个场景：

| 参数 | 验证内容 |
| --- | --- |
| `-- --first-run` | 首次使用引导 |
| `-- --language` | 切换界面语言 |
| `-- --organizer-navigation` | 整理页换课、离线重启 |
| `-- --deep-organize` | 创建任务、接收结果和人工审核 |

性能测试分别给 Core 和工作台测试传 `-- --performance`。用 [Verify-Performance.ps1](../tests/Verify-Performance.ps1) 汇总多轮日志，分别传入 `-CoreLogs`、`-WorkspaceLogs` 和 `-BaselineCoreLogs`。

旧窗体 `Legacy/` 默认不参与编译。仅在运行依赖 `MainForm` 的历史脚本（`Verify-Accounts`、`Verify-BatchDownloads`、`Verify-CourseDetails`、`Verify-CourseFilters` 等）前，对目标配置加 `-p:IncludeLegacyForms=true` 构建。它不改变正式启动入口，当前登录和预览窗口也不依赖此开关。

## 修改工作台时要同步的文件

- 脚本共享作用域，按 [index.html](../src/MoodleCourseDownloader/Workspace/index.html) 的 `defer` 顺序加载。`workspace.js` 只负责启动。新增脚本时同步 HTML、[WorkspaceProtocol.cs](../src/MoodleCourseDownloader/WorkspaceProtocol.cs) 中的资源清单和安装暂存清单。工作台只提供清单中的精确 URL，不映射整个目录。
- 新增动作或事件时，同步 `WorkspaceProtocol`、主机分派和页面处理器，再运行协议检查。中英文按钮文案见 [UiStrings.json](../src/MoodleCourseDownloader.Core/UiStrings.json)。
- [Moodly.ico](../src/MoodleCourseDownloader/Assets/Moodly.ico) 供桌面程序、Agent 和安装器共用。另有 [PNG](../src/MoodleCourseDownloader/Assets/Moodly.png) 和工作台的 [SVG](../src/MoodleCourseDownloader/Workspace/Moodly.svg)。发布和安装向导测试按原始 ICO 逐帧检查程序、安装器和卸载器。

扫描时工作台会合并中间清单，复用没变化的行，批量保存同一次本地检查的结果。课件库、偏好设置和深度整理的主要读写不在窗口线程执行。自动刷新会等拖动或选目录结束再合并。窗口启用减少动态效果时应跳过切页、拖放和抽屉过渡。普通刷新保留滚动位置，切换分类从顶部开始。课程专用分类规则也要保留，例如 CST301 每周的 Conclusion 和课程介绍归到 `Lecture`。

## Agent 入口与兼容性

Moodly 原名 XMUM Moodle 下载器。更名后继续使用 `MoodleCourseDownloader.exe`、`MoodleCourseDownloader.Agent.exe`、原用户数据目录和 MCP 标识 `xmum-moodle`。客户端通过本机 stdio 调用 Agent，参数是 `mcp`。Agent 只合并同账号、同修订、仍在执行的等价只读查询。下载、跨账号请求和已完成的刷新不合并。

当前 Windows 用户已有有效安装时，开发版也优先使用安装目录中的 Agent。旧配置若指向开发目录，改到固定入口一次即可。没有有效安装入口时，便携版才使用自己的 `Agent` 子目录，移动便携目录后需更新路径。升级 Agent 本体后路径不变，客户端可能需要重新启动进程和会话。详见 [Agent 接入指南](../AGENT-SETUP.md)。

## 深度整理的本地文件协议 v1

这里描述的是分类任务文件，不是 MCP 下载接口。用户操作和副本授权见[使用手册](USER_GUIDE.md#使用自己的-ai-助手)。

Moodly 写入 `task.json`，Agent 原样使用 `taskId`、每个 `itemId` 和允许的 `categoryId`，不改清单或附件。提示词随已保存的界面语言切换，不重建任务，不翻译文件名或协议 ID。所有回包用 UTF-8 JSON，先在同目录写完临时文件，再原子更名。

**处理过程中**，更新 `status.json`。进度序号 `seq` 从 1 开始递增，`processedCount` 不能倒退：

```json
{"schemaVersion":1,"taskId":"11111111-2222-4333-8444-555555555555","seq":1,"phase":"running","processedCount":0}
```

**提交时先写 `result.json`**。每个 `itemId` 恰好出现一次。能判断时用 `recommend` 并给出允许的 `categoryId`；不能判断时用 `unresolved`，不填 `categoryId`。`reviewMode: content` 要逐份读正文，推荐时提供非空正文证据。`metadata` 或未声明模式的旧任务按交接线索复核。

```json
{"schemaVersion":1,"taskId":"11111111-2222-4333-8444-555555555555","seq":2,"items":[{"itemId":"item-01","decision":"recommend","categoryId":"Tutorial","reason":"正文是一组课堂练习","evidence":"第 1 页要求列出样本空间并计算各事件概率"}]}
```

**再写同序号的 `status.json`**。此时 `processedCount` 为任务总条数，含未决项：

```json
{"schemaVersion":1,"taskId":"11111111-2222-4333-8444-555555555555","seq":2,"phase":"submitted","processedCount":1}
```

无法继续时用 `failed` 并在 `message` 中说明。状态文件最多 16 KiB，结果文件最多 256 KiB。`reason` 必填，最长 512 字符；`evidence` 最长 1024 字符。不接受协议外字段。无效回包不会推进进度或修改分类，可修正后用尚未接收的序号重交。

任务历史按账号和修订隔离，每条记录用 DPAPI 单独加密，每页读取 30 条。创建前和提交时都检查容量。创建失败时，只尝试撤回本次写入且内容未变的附件，不删除原件。回归时还要覆盖旧结果迟到、确认后来源变化、人工改类及 ZIP 快照失效的情况。

## 打包与安装验证

仅在需要分发时运行。准备 NSIS 3.13（默认 `.tools/packaging/nsis/nsis-3.13/makensis.exe`）及[微软 WebView2 安装文件](https://developer.microsoft.com/microsoft-edge/webview2/#download)。将 `MicrosoftEdgeWebview2Setup.exe` 放到 `.tools/packaging`。使用 `-Offline` 时改放 `MicrosoftEdgeWebView2RuntimeInstallerX64.exe`。脚本会核验微软签名、记录 SHA-256。可用 `-Dotnet` 和 `-MakeNsis` 指定工具路径。微软组件的签名不等于 Moodly 安装包已签名。

每次使用新的发布标签。默认生成安装 EXE 和 SHA-256 清单，并保留完整 `win-x64` 目录供验证。只有加 `-IncludePortable` 才生成便携 ZIP；便携版要求机器上已有 WebView2。

```powershell
$releaseLabel = (Get-Date -Format 'yyyy-MM-dd') + '-rebuild'
& .\packaging\Build-Release.ps1 -ReleaseLabel $releaseLabel
$release = ".\artifacts\release-workspace-$releaseLabel"
pwsh -NoProfile -File .\tests\Verify-Release.ps1 -ReleaseDirectory $release
pwsh -NoProfile -File .\tests\Verify-UpgradeRollback.ps1
pwsh -NoProfile -Sta -File .\tests\Verify-InstallerWizard.ps1
```

发布检查验证 SHA-256、桌面和 Agent 的自包含运行时，以及可选便携 ZIP 中的每个文件。缺少 WebView2 的分支使用模拟安装器和隔离注册项测试，不等同于干净系统联网安装。

`Verify-Release.ps1` 的可选检查：

- `-TestInstallAndUninstall`：只在已有 WebView2 且当前用户尚未安装 Moodly 的测试环境使用。它会实际安装、覆盖安装和卸载，临时创建开始菜单快捷方式和卸载登记，再清理。
- `-AgentVerifier <MoodleCourseDownloader.Agent.Tests.exe>`：验证安装后的 MCP 握手，不调用访问 Moodle 数据的工具。

安装器在目标目录同盘暂存文件，核对核心文件与工作台资源后再切换目录。升级沿用旧卸载登记，只迁移能确认由旧安装器创建且未被定制的开始菜单快捷方式。有歧义或同名冲突时保留原快捷方式。已有桌面快捷方式不迁移，默认图标随 EXE 更新。静默安装不创建桌面快捷方式、不自动启动。升级成功保留 `Moodly.previous.*`，失败时按阶段尝试回退。旧安装包不一定具备这些保护。

## 在 XMUM Moodle 上验收

以下步骤访问真实校站，和本地模拟测试分开进行。使用有权限的测试账号和空的下载目录。

1. 在校方页面登录，核对课程总数和列表。使用有效的已保存默认账号会话重启，确认默认学期和首门课目录正常加载，不重复弹出登录窗口。
2. 切换课程，打开 PDF 并返回。确认「整理并下载」打开相同的下载清单。
3. 在「深度整理」切换课程。已有缓存时直接显示清单，没有缓存时点「载入清单」，应留在当前页。
4. 分别试「下载所选」「下载整科」和「归档本学期」，核对实际文件、目录和 ZIP 条目与确认范围一致。
5. 要验证自动登录，在设置中添加账号并设为自动登录。等会话自然超时后重启，核对账号和课表。校方要求额外验证时手动完成。接口报错时记下窗口显示的标准 Moodle 错误码，如 `invalidparameter`。

有有效的已保存会话、校站可用且账号包含课程 `13848` 时，可给 `Verify-CourseDetails.ps1` 加 `-VerifyXmum`。也可用空会话单独验证已选课接口：

```powershell
& .\.tools\dotnet\dotnet.exe run --project .\tests\MoodleCourseDownloader.Tests -c Release -- --verify-xmum-anonymous
```

预期输出：`XMUM anonymous enrolled-course endpoint: AuthenticationRequired`。
