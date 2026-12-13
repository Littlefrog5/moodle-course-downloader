# Moodly 使用手册

[中文首页](../README.md) · [English guide](#english-guide) · [English home](../README.en.md)

[安装与升级](#安装与升级) · [账号与登录](#账号与登录) · [查找课程](#查找课程) · [预览文件](#预览文件) · [整理与下载](#整理与下载) · [保存位置与更新](#保存位置与更新) · [拆分压缩包](#拆分压缩包) · [使用自己的 AI 助手](#使用自己的-ai-助手) · [排查下载问题](#排查下载问题)

## 安装与升级

用有仓库访问权限的 GitHub 账号打开 [Moodly 1.3.0 发布页](https://github.com/Littlefrog5/moodle-course-downloader/releases/tag/v1.3.0-20261213)，在 **Assets** 下载 `MoodleCourseDownloader-2026-12-13-moodly-win-x64-setup.exe` 和 `SHA256SUMS.txt`。安装包未签名。在下载目录打开 PowerShell，运行：

```powershell
Get-FileHash -Algorithm SHA256 .\MoodleCourseDownloader-2026-12-13-moodly-win-x64-setup.exe
Get-Content .\SHA256SUMS.txt
```

对照安装包对应的 SHA-256，字母大小写不影响结果。如果不同，请不要运行安装包。

- **首次安装**：使用 Intel 或 AMD 处理器的 Windows 11 x64 电脑，选择一个新目录或空目录。程序只安装给当前 Windows 用户。完成页的「创建桌面快捷方式」和「立即启动」默认都不勾选，之后可从开始菜单打开 Moodly。
- **升级**：退出旧版，断开使用安装目录中 Agent 的客户端，直接运行安装包。升级沿用旧位置和用户数据。安装目录旁的 `Moodly.previous.*` 是保留的旧版本，会占用磁盘空间。如果提示回退不完整，保留提示中列出的目录，不要把新旧文件混在一起。
- **运行环境**：桌面程序和 Agent 已带 .NET。缺少 WebView2 Runtime 时，安装器会运行微软签名的引导程序联网补装。若补装或复检失败，安装器会在写入应用文件前停止。此流程已做隔离测试，尚未在缺少 WebView2 的全新 Windows 11 上实测联网安装。卸载 Moodly 会保留用户数据和共享的 WebView2。

## 账号与登录

第一次打开「我的课程」，可选「在校方页面登录」，也可选「保存并登录」。如果只是临时使用这台电脑，可以不保存密码。需要额外验证时，在校方页面完成，按提示点「验证登录」。看到缓存课表不代表登录仍然有效。

点引导右上角的 ×，下次启动会接着上次的步骤。「跳过引导」或「完成引导」后不再自动显示。升级用户也可以从「设置 → 打开首次使用引导」重开。

在「设置 → Moodle 账户」管理账号：

- 保存的第一个账号默认启用自动登录。换账号时点「设为自动登录」；只想停用自动登录时点「关闭自动登录」，不用删除账号。
- 打开应用或刷新课程时，Moodly 先检查已有会话。需要重新登录时，程序会尝试提交一次校方 HTTPS 登录表单，验证课表后保存新会话。失败时可更新密码或手动登录。
- 编辑时密码留空会沿用原密码，修改用户名则要重新输入密码。编辑或删除账号会清除它的旧会话；只切换默认账号会分别保留各自的会话。

保存的账号、密码和会话由 Windows 当前用户的 DPAPI 加密，存放在 `%LOCALAPPDATA%\MoodleCourseDownloader\accounts.dpapi`。启用账号管理后只复用对应默认账号的会话，校方网页手动登录仅用于当前窗口。未启用账号管理时，旧的 `session.dpapi` 仍可复用。

**界面语言**：初次启动时，中文 Windows 显示语言（含繁体）对应简体中文，其他语言对应英语。可在「设置 → 界面语言」手动选择，保存后立即生效并优先沿用。保存失败则保留原语言。课程名、文件名、自定义分类、路径、Moodle 网页和 Windows 系统控件不随之翻译。

## 查找课程

「我的课程」列出当前账号在 Moodle 有权读取的已选课程，包括从课程概览隐藏的课。课程按学年和学期筛选，右侧目录沿用 Moodle 的章节顺序。按 `Ctrl+F` 搜索已加载的内容，多个词用空格隔开，结果需包含所有词。搜索不会自动换课，回车可打开第一项。

找不到课程时，先切换到「全部课程」，再点「刷新课程」。也可以查看「全部学年 → 未归入学期」。在「设置 → 默认学期」选「本学期」「全部课程」或「指定学期」并保存，下次启动生效。目标学期没有课程时会显示全部课程。

| 电脑上的月份 | 「本学期」对应的入学期标记 |
| --- | --- |
| 1 月 | 上一年的 `09` |
| 2 至 3 月 | 当年的 `02` |
| 4 至 8 月 | 当年的 `04` |
| 9 至 12 月 | 当年的 `09` |

例如，2026 年 12 月对应 `2026/09`。标题可用 `YYYY/MM`、`MM/YYYY`、`YYYY_MM` 或 `MM_YYYY`。若没有标记，课程起止日期须完整落在已核实的 XMUM 2026 年本科校历区间内，才会按日期归类。标记冲突、月份不支持或日期不足时，课程会留在「未归入学期」。

保存默认账号后，断网也能看上次的课表、目录、文件名和分类。加密缓存位于 `%LOCALAPPDATA%\MoodleCourseDownloader\CourseCatalog`，不含课件正文、密码或 Cookie。手动登录或无法确认归属的旧会话只在当前窗口复用数据。

联网且窗口空闲时，Moodly 优先检查当前课程和同学期的课，一次一门，通常约 10 分钟后才复查同一门，失败时会延后重试。仅文件夹内部有变化时不一定能发现，必要时点「查看更新」检查文件夹。公告和作业入口可先查看缓存的活动标题，点具体活动才会打开浏览器。关闭提醒后仍能查看活动；默认账号会按课程记住选择，活动列表变化时再提醒。

## 预览文件

在课程目录点文件名。在整理清单里，右键文件选「预览课件」，也可让焦点停在文件名上按 `Shift+F10`。扫描未结束时就能预览已识别的文件，返回后保留筛选、勾选和分类。

| 文件 | 默认打开方式 |
| --- | --- |
| PDF、PNG、JPEG、GIF、BMP、WebP | 在 Moodly 内查看 |
| `.pptx`、`.docx`、`.xlsx` | 使用 Windows 关联的应用打开临时副本 |
| 其他格式或超过 32 MiB 的文件 | 下载后打开 |

在「设置 → 默认打开方式」可按格式改用 Windows 默认应用或指定本机 `.exe`，不会修改系统文件关联。宏格式、类型不匹配或超限文件不会交给外部应用。

整理页优先使用可核验的本地文件或已展开的 ZIP 内容，否则会临时读取所需的普通课件。预览不计入下载，也不改变版本记录。**要编辑或做笔记，请打开正式下载的文件。** 内置预览关闭后会清理副本，外部应用的副本则在过期且不再占用时清理。

## 整理与下载

| 需要的范围 | 入口 | 结果 |
| --- | --- | --- |
| 指定文件或 Moodle 文件夹 | 勾选后点「下载所选」 | 在清单中还可以逐份调整 |
| 一门课 | 「下载整科」 | 包括单独上传的文件和 Moodle 文件夹中的文件 |
| 当前学期 | 「归档本学期」 | 以按钮上的学期为准，另选位置保存为 `2026-09.zip` 这样的压缩包 |

想先整理再下载，可点「整理课件」或「整理本学期」。在顶部「切换课程」可以跨学期选课，离线时只能打开已缓存的目录。切换不会触发下载；在学期清单里明确选中一门课后才会变为单科。选目录、保存周次、读取 ZIP 或下载期间不能换课。

1. **检查分类。** Moodly 根据标题、文件名、文件夹和章节等线索，在本机建议 `Lecture`、`Tutorial`、`Lab`、`Assignment` 或 `Others`，无需预先下载正文。线索不足或冲突的文件会标为「待确认」。信息不全时点「补齐课件信息」。
2. **调整分类。** 点选一个或多个文件名，再点右侧分类，或拖动六点手柄放到目标分类。也可以右键选「修改分类」。按 `Esc` 取消拖动，改错了点「撤销归类」。这只改本地清单。等「正在保存分类」结束后再继续，保存失败会还原分类，保留下载勾选。
3. **勾选要下载的文件。** 搜索和分类筛选可同时使用。切换筛选会清空用于归类的点选，但保留下载勾选。批量勾选只改当前结果；底栏提示有隐藏文件时，点「查看全部」核对。自动刷新保留同一文件的勾选和分类，不会勾选新出现的文件。长文件名和路径可以展开查看。
4. **确认位置和数量。** 扫描中可以整理，结束后才能下载。扫描失败的项目可先重试，也可只下载已列出的勾选项。没有设置路径时点「临时选址并下载」，取消选目录不会清空清单。普通批量下载遇到同名文件会自动编号。

**按周命名**：在底栏勾选「文件名加周次（如 Week3-）」，可按课程分别设置，默认关闭。章节或来源文件夹明确写着 `Week 3`、`Wk3` 或 `第3周` 时，`Slides.pdf` 会保存为 `Week3-Slides.pdf`。原名已有周次、周次不明、冲突或为区间时保留原名。该设置只影响新下载的课件和展开的成员，不改已有文件、原 ZIP 或学期压缩包名称。课件库能识别两种命名，替换沿用原路径，另存副本按当前选项命名。

## 保存位置与更新

在单科的「整理课件 → 下载位置与分类」设置默认文件夹。需要给某一类文件单独选位置时，可直接指定分类文件夹，也可以先「新增分类」。

| 保存方式 | 示例路径 |
| --- | --- |
| 临时选址或学期 ZIP 内部 | `课程名/Lecture/Week3-Slides.pdf` |
| 课程默认文件夹 | `课程默认文件夹/Lecture/Week3-Slides.pdf` |
| 给 Lecture 指定独立文件夹 | `指定文件夹/Week3-Slides.pdf` |

临时选址不改变课程默认位置。只有部分分类没设位置时，只需为这些文件临时选址。目标盘不可用时程序会提示，不会换盘。默认账号的设置和版本记录经 DPAPI 加密，保存在 `%LOCALAPPDATA%\MoodleCourseDownloader\CourseLibrary`。临时登录的配置只在本次会话有效。保存默认账号后，正式下载的临时路径也能用于下次预览，但不会成为版本比较依据，程序也不会搜索以前未登记的临时目录。

例如，讲义已在 `Lecture`，后来被分到 `Others`，Moodly 会检查课程默认文件夹及其子目录。能确认是同一文件时会显示实际位置，不会搬动或重复下载。同名但无法确认归属的文件不算缺失。搜索不会跟随目录链接，也不会把其他目录里的同名文件当作版本核对结果。

点「刷新状态」检查更新。Moodly 根据 Moodle 提供的版本信息（优先使用强 ETag，辅以时间、资源版本和大小）判断远端变化，再用下载时记录的 SHA-256 检查本地文件。检查本身不会下载正文。

| 看到的状态 | 怎么处理 |
| --- | --- |
| Moodle 有新版，本地没改 | 可选「备份后替换」。确认后会再次检查原件，把旧版放到同目录的 `.moodle-versions`。若新旧内容相同，则不移动原件。 |
| 只有本地改过 | 保留你的文件，不覆盖。 |
| 两边都改过，或原件从未核验 | 另存带 ` (Moodle新版)` 的副本，或暂不处理。 |
| 版本未知 | 校方提供的信息不足，不能据此认定已是最新版。 |

如果文件已保存但版本记录写入失败，保留原件和备份，重开同一版本的 Moodly。程序只核对该账号待登记记录中的课程、路径、版本和文件哈希，全部匹配才补登记，不重新下载或覆盖。此恢复机制仅适用于已保存账号配置的课件库，不含临时选址、学期 ZIP 或历史未登记文件。

## 拆分压缩包

在清单点「展开 ZIP」或「展开全部 ZIP」。Moodly 优先使用能核对下载记录的本地副本，也可以「指定本地 ZIP」。手动选择不代表它是最新版。需要从 Moodle 临时读取时，程序会先征求同意。

展开后可以单独预览、分类和勾选包内文件。原 ZIP 默认不勾选，想保留压缩包可另行勾选。展开不移动或删除本地原包。正式保存仍需确认，并沿用内容去重、冲突保护和分类目录规则。

单个 ZIP 和单个成员各限 64 MiB，单包展开后合计最多 128 MiB、512 项。加密、损坏、超限、嵌套压缩包或工具包等不会自动展开，可查看原因并单独保存原包。会话容量不足时可分批处理。取消或重新读取失败时，已成功展开的内容会保留。退出、切换账号或来源版本改变后须重新展开；压缩内容不写入持久目录缓存。

## 使用自己的 AI 助手

### 查询和下载

在「设置 → Agent 接入」选择「复制给 AI」，或选客户端后点「复制配置」。由你把配置加到同一 Windows 用户下的本机客户端，再重载客户端。Moodly 不会替你修改配置。侧栏显示连接状态，当前会话能否使用工具，请在客户端里查找 `xmum-moodle`。

查询课程需要已保存的默认 Moodle 账号，下载还要先配置课程或分类位置。接入本身不会登录或下载。桌面窗口可以关闭。助手不会覆盖已有文件；只有你明确要求且能确认有新版时，才会另存 ` (Moodle新版)`。具体配置见 [Agent 接入指南](../AGENT-SETUP.md)。

### 让助手帮忙分类

1. 在「深度整理」选课，必要时点「载入清单」。仅换课不会请求 Moodle。分类有冲突或依据不足的文件会自动列出，明确归为 `Others` 的不会。也可以在整理清单右键选「加入深度整理」并备注。ZIP 内文件须先展开。
2. 每批最多选同一门课的 30 份文件，同一账号同一门课只能有一个未结束的任务。「正文深度复核」需要你同意提供本批副本，更改选择后须重新授权。每份最多 32 MiB，合计最多 64 MiB。缺失文件另行确认下载，不自动下载原 ZIP。无法核验时不会擅自改用标题判断。
3. 不想交出正文时选「仅线索整理」，不要勾选附件。这个模式只会附上你单独勾选且能核验的本地副本，不会联网补齐。
4. 创建任务后点「复制提示词」，交给能读取任务目录的助手。Moodly 不会自动启动助手或开放端口。也可以用「导入结果 JSON」导入 `result.json`，手动导入没有实时进度。
5. 在「待审核」逐项核对建议和依据，勾选后点「应用所选分类」。默认不勾选。只改清单，不移动、重命名或覆盖文件，不改下载记录或默认路径。来源、人工分类或 ZIP 内容无法核对时，本次所选项都不写入。若提示「应用结果待核对」，请回到清单检查，程序不会自动重做。

**任务目录与隐私**：`%LOCALAPPDATA%\MoodleCourseDownloader\DeepOrganize\jobs` 中的导出文件可被有权限的本机程序读取。切换账号或归档任务不会删除副本。只交给你信任的助手；任务结束且助手退出后，可自行管理不再需要的导出文件。

「取消接收」只停止接收结果，并不会停止助手。迟到的结果会被忽略。超过 5 分钟没有新进度只是提醒，后续有效结果仍可接收。失败后重建任务会使用新 ID，需重新确认。默认账号可在重启后继续查看任务和未变文件的标记、备注；来源变化后旧标记会隐藏。离线时无法确定远端是否变化。临时登录的任务、标记和附件选择不跨会话。

已保存账号可选中已应用、正常结束或取消的任务，点「归档任务」。在「已归档的任务」按创建日期查找和恢复。恢复不会重新提交或应用分类。处理中、失败或应用结果不确定的任务不能归档。活动列表最多 192 条，持久记录上限 8 MiB，恢复也受此限制，程序不会自动删除历史。

## 排查下载问题

- **下载按钮不可用**：确认勾的是复选框，等扫描、状态核对和分类保存结束。数据量太大时分批操作。
- **下载中断**：已完成的文件会保留。会话过期时先「刷新课程」并重新登录，再在当前窗口的「下载中心」点「重试未完成」。只重试原确认清单中的未完成项，重开程序后不会显示上次的下载任务。
- **仍有问题**：复现后到「设置 → 日志 → 打包日志」，选择未占用的新 ZIP 文件名。若窗口显示 Moodle 错误码（如 `invalidparameter`），请一并记下。日志保存在 `%LOCALAPPDATA%\MoodleCourseDownloader\Logs`，每份最多 2 MiB，保留最近 5 份。日志记录状态、数量、按钮禁用原因和结果，不记录账号、Cookie、课程名、文件名、URL 或路径。导出不会自动发送。

---

## English guide

[English home](../README.en.md) · [Install](#install-or-upgrade) · [Sign in](#sign-in-and-find-a-course) · [Organize](#preview-and-organize-files) · [Updates](#folders-and-updates) · [AI](#using-an-ai-assistant) · [Troubleshooting](#troubleshooting)

### Install or upgrade

Sign in to GitHub with access to this private repository. Download the installer and `SHA256SUMS.txt` from **Assets** on the [1.3.0 release page](https://github.com/Littlefrog5/moodle-course-downloader/releases/tag/v1.3.0-20261213). The installer is unsigned. Open PowerShell in your download folder and run:

```powershell
Get-FileHash -Algorithm SHA256 .\MoodleCourseDownloader-2026-12-13-moodly-win-x64-setup.exe
Get-Content .\SHA256SUMS.txt
```

Compare the hash with the entry for the installer, ignoring letter case. If they differ, don't run it.

Install into an empty or new folder on Windows 11 x64. Moodly installs for your Windows account only. The desktop shortcut and immediate launch are optional. Both the app and agent include .NET. If WebView2 is missing, setup needs an internet connection to install it and stops if it cannot verify the runtime. This fallback has been tested in isolation, not on a clean PC without WebView2. Uninstalling keeps your data and the shared runtime.

To upgrade, close Moodly and disconnect clients using its agent. Run the new installer without removing the old version. It reuses your folder and keeps the previous version alongside it as `Moodly.previous.*`. If rollback is incomplete, keep the folders listed in the warning separate.

### Sign in and find a course

For a one-off session, choose **Sign in on the university page**. Complete any additional verification there. To remember your account, choose **Save and sign in**. The first saved account becomes the default for automatic sign-in. Under **Settings → Moodle accounts**, use **Use for automatic sign-in** to switch accounts or **Turn off automatic sign-in** to keep an account without signing in automatically. Windows encrypts saved credentials and sessions for the current Windows user.

Use **Settings → Open first-time setup** to reopen the guide. **Settings → Interface language** changes the app language immediately. By default, Windows display languages in Chinese select Simplified Chinese. All others select English. This doesn't translate Moodle pages, file names or your own categories.

In **My courses**, press `Ctrl+F` to search loaded items. Separate words with spaces to require all of them. Try **All courses** or **All academic years → No semester** if a course is missing. **Settings → Default semester** controls the next launch. January uses the previous September semester, February and March use February, April through August use April, and September through December use September.

Saved accounts can show the last course list offline. The cache doesn't include file contents. Background checks can miss changes inside a Moodle folder. Use **Refresh courses** and inspect the folder if you expect a new file. Announcements and assignment pages open in your browser.

### Preview and organize files

Click a file name in the course directory or right-click it in the **Organizer** and choose **Preview file**. PDFs and common images open in Moodly. Word, Excel and PowerPoint files (`.docx`, `.xlsx`, `.pptx`) open as temporary copies in an external app. Use **Settings → Default opening method** to change this. For files over 32 MiB or to keep edits, download the file and open it from its folder.

- **Download selected** starts with checked files and Moodle folders. **Download entire course** lists the course's files. **Archive this semester** creates a ZIP grouped by course and category. Check the semester on the button before saving.
- Under **Organize materials**, review the suggested categories. Select names and drag the handle to a category, or right-click and choose **Change category**. Press `Esc` to cancel a drag or use **Undo categorization**. These changes don't affect Moodle.
- Check the boxes to download. Filters keep earlier checks, even for hidden rows. Choose **Show all** to review them. Wait for the scan to finish, then confirm the destination and file count. A temporary folder doesn't change the course default.
- Enable **Add week to filename (e.g. Week3-)** per course to save `Slides.pdf` as `Week3-Slides.pdf`. Moodly keeps the name if the week is unclear or already present. Existing files and the original ZIP keep their names.

**Expand ZIP** lets you choose individual files. Moodly tries a verified local copy first and asks before fetching an archive from Moodle. Check the original ZIP separately if you want it too. Limits: 64 MiB per archive or member, 128 MiB expanded per archive, and 512 entries. Encrypted, nested, damaged or oversized archives can be saved intact. Expand again after restarting or switching accounts.

### Folders and updates

In **Organize materials → Download locations and categories**, set a default folder for the course. Moodly creates a subfolder per category unless you assign a separate folder to that category. If a matching file is already elsewhere under the course folder, Moodly leaves it there. It won't assume an ambiguous match is a missing file.

Choose **Refresh status** to check Moodle's file information and compare local files with their saved checksums. The check doesn't download the documents.

| What changed? | What you can do |
| --- | --- |
| Only the Moodle file | Choose **Back up and replace** to keep the previous file in `.moodle-versions`. Identical content leaves the original in place. |
| Only your copy | Keep your edits. Moodly won't overwrite them. |
| Both copies, or the original hasn't been verified | Save a separate copy or skip the update. |
| **Version unknown** | Moodle didn't supply enough information to tell whether you're up to date. |

If a file was saved but the version record failed, keep the file and backups and reopen Moodly. For a saved account's configured library, Moodly can recover a matching pending record without downloading the file again.

### Using an AI assistant

For course searches and downloads, open **Settings → Agent setup**. Choose **Copy for AI** or select your client and choose **Copy configuration**. Add the configuration to a local Windows MCP client running under the same Windows account, reload it and look for `xmum-moodle` in its tool list. Connecting doesn't sign you in. Searches need a saved default Moodle account, and downloads also need a configured destination. You can close the desktop app. The agent won't overwrite files or download updates unless requested. [Client examples (Chinese)](../AGENT-SETUP.md)

For help with categories, open **Deep Organize**, select a course and choose **Load list** if needed. You can review up to 30 files from one course at a time. **Full content review** requires permission to share copies for this batch (32 MiB each, 64 MiB total). Missing files require separate download approval. For titles and other clues only, choose **Metadata review** and leave attachments unchecked.

Select **Copy prompt** and send it to an assistant you trust that can read the task folder, or use **Import result JSON** to load `result.json`. Check the evidence before choosing **Apply selected categories**. Nothing is selected by default. Applying suggestions changes the list, not the files. **Stop accepting responses** doesn't stop the assistant.

Programs with access to `%LOCALAPPDATA%\MoodleCourseDownloader\DeepOrganize\jobs` can read exported copies. Switching accounts or using **Archive task** doesn't delete them. Restoring a task from **Archived tasks** doesn't resubmit it or reapply categories.

### Troubleshooting

If the download button is unavailable, check the boxes and wait for scanning, file checks and category changes to finish. If your session expires, choose **Refresh courses**, sign in and use **Downloads → Retry unfinished downloads** in the same window. Completed files stay on disk. Download history doesn't carry over to a new session.

To investigate a recurring problem, reproduce it, note any Moodle error code and choose **Settings → Logs → Export logs**. Choose a new ZIP name. Logs stay on your PC and omit account names, cookies, course names, file names, URLs and paths. Exporting doesn't send them anywhere.
