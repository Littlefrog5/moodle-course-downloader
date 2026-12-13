<p align="center">
  <img src="src/MoodleCourseDownloader/Assets/Moodly.png" width="88" alt="">
</p>
<h1 align="center">Moodly</h1>
<p align="center">把 XMUM Moodle 上的课件按课程和类别整理好，下载到你的 Windows 电脑。</p>
<p align="center">
  <strong>简体中文</strong> | <a href="README.en.md">English</a>
</p>
<p align="center">
  <a href="#下载安装">下载安装</a> · <a href="#快速上手">快速上手</a> · <a href="#常用功能">常用功能</a> · <a href="#常见问题">常见问题</a> · <a href="docs/USER_GUIDE.md">使用手册</a>
</p>

## 下载安装

**[下载 Moodly 1.3.0 安装包](https://github.com/Littlefrog5/moodle-course-downloader/releases/download/v1.3.0-20261213/MoodleCourseDownloader-2026-12-13-moodly-win-x64-setup.exe)** · [SHA-256 校验文件](https://github.com/Littlefrog5/moodle-course-downloader/releases/download/v1.3.0-20261213/SHA256SUMS.txt) · [发布页](https://github.com/Littlefrog5/moodle-course-downloader/releases/tag/v1.3.0-20261213)

适用于厦门大学马来西亚分校（XMUM）的 Moodle，支持 Windows 11 x64（Intel 或 AMD）。这是私有仓库，下载前请登录有访问权限的 GitHub 账号。

安装包未签名，建议先[核对文件校验值](docs/USER_GUIDE.md#安装与升级)。安装完成后，从开始菜单打开 **Moodly**。如果你装过旧版「XMUM Moodle 下载器」，先退出程序并断开正在使用它的 AI 客户端，直接运行新安装包，不用卸载旧版。

## 快速上手

假设你只想下载这周的讲义和练习：

1. 打开「我的课程」，在「首次使用」里选「在校方页面登录」，用学校账号登录 Moodle。想让 Moodly 记住账号，也可以选「保存并登录」。
2. 选一门课，在目录里勾选讲义和练习，点「下载所选」。想先看一眼内容，点课件名即可预览支持的文件。
3. 等扫描结束，核对清单和保存位置，再点底部的下载按钮。还没设文件夹的话，按提示选一个就行。

**在整理清单里，点文件名是为了改分类，勾选左边的方框才是选中下载。** 切换筛选条件后，之前勾选的文件仍会下载。点「查看全部」可以核对。

## 常用功能

| 你想做什么 | 在哪里操作 |
| --- | --- |
| 一次下载整门课的资料 | 在课程页点「下载整科」，确认清单。公告和作业入口仍需到 Moodle 查看。 |
| 把本学期的课件打包带走 | 点「归档本学期」，核对按钮上的学期，保存为一个 ZIP。包内按课程和分类分文件夹。 |
| 把讲义和练习分开存 | 打开「整理课件 → 下载位置与分类」，为课程或各个分类选文件夹。分类不对时，右键文件选「修改分类」。 |
| 找到第三周的资料 | 按 `Ctrl+F` 搜索已加载的内容。下载时还可以给文件名加周次，例如 `Week3-Slides.pdf`。 |
| 看老师有没有换过文件 | 在「下载位置与分类」点「刷新状态」。有变化时，点「查看待更新课件」逐份核对。 |

## 常见问题

**我在 PDF 上写了笔记，更新课件会覆盖吗？**

如果你修改过下载的文件，Moodly 会保留原件。老师也更新了同一份文件时，可以另存新版。注意：外部应用打开的预览是临时副本。要做笔记，请打开下载文件夹里的那一份。

**为什么看得到课程，却不能下载？**

课程列表可能来自缓存。先点「刷新课程」，按提示重新登录。下载中断后，在当前窗口的「下载中心」点「重试未完成」，已完成的文件不用重下。

**需要接入 AI 吗？**

不需要。搜索、分类和下载都可以直接用。想让自己的 AI 助手查课件，可以看 [Agent 接入指南](AGENT-SETUP.md)。「深度整理」默认需要把所选文件的副本交给助手复核，须逐批授权，分类建议也要由你确认。

**怎么切换语言？**

打开「设置 → 界面语言」（Settings → Interface language），选择简体中文或 English。切换不会中断下载，也不会改动课程名或文件名。

[使用手册](docs/USER_GUIDE.md) · [开发与测试](docs/DEVELOPMENT.md) · [English](README.en.md)
