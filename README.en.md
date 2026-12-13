<p align="center">
  <img src="src/MoodleCourseDownloader/Assets/Moodly.png" width="88" alt="">
</p>
<h1 align="center">Moodly</h1>
<p align="center">Download files from XMUM Moodle to your Windows PC and sort them by course and category.</p>
<p align="center">
  <a href="README.md">简体中文</a> | <strong>English</strong>
</p>
<p align="center">
  <a href="#download">Download</a> · <a href="#quick-start">Quick start</a> · <a href="#features">Features</a> · <a href="#faq">FAQ</a> · <a href="docs/USER_GUIDE.md#english-guide">User guide</a>
</p>

## Download

**[Download Moodly 1.3.0 for Windows](https://github.com/Littlefrog5/moodle-course-downloader/releases/download/v1.3.0-20261213/MoodleCourseDownloader-2026-12-13-moodly-win-x64-setup.exe)** · [SHA-256 checksums](https://github.com/Littlefrog5/moodle-course-downloader/releases/download/v1.3.0-20261213/SHA256SUMS.txt) · [Release page](https://github.com/Littlefrog5/moodle-course-downloader/releases/tag/v1.3.0-20261213)

Moodly works with Moodle at Xiamen University Malaysia (XMUM) on Windows 11 x64 (Intel or AMD). This repository is private. Sign in to GitHub with an account that has access before downloading.

The installer is unsigned. [Check its SHA-256 hash](docs/USER_GUIDE.md#install-or-upgrade) before you run it. After installation, open **Moodly** from the Start menu. Upgrading from XMUM Moodle Downloader? Close the app and disconnect any AI clients using its agent, then run the new installer. Leave the old version installed.

## Quick start

To download just this week's slides and tutorial sheet:

1. Open **My courses**. Under **First-time setup**, choose **Sign in on the university page** and use your Moodle account. Choose **Save and sign in** instead if you want Moodly to remember your account.
2. Open a course, check the boxes next to both files and select **Download selected**. You can click a file name in the course directory to preview it first.
3. Once the scan finishes, review the list and destination. Use the download button at the bottom and choose a folder if prompted.

**In the Organizer, click a file name to change its category. Use the checkbox to download it.** Filters hide files without unchecking them. Select **Show all** to see everything you've checked.

## Features

| I want to… | What to do |
| --- | --- |
| Save all the files for one course | Select **Download entire course** and review the list. Open announcements and assignment pages in Moodle. |
| Keep a copy of this semester's materials | Select **Archive this semester**. Check the semester shown on the button, then save a ZIP with folders for each course and category. |
| Keep slides and tutorials in separate folders | Go to **Organize materials → Download locations and categories**. Set a folder for the course or for each category. Right-click a file and select **Change category** to correct a suggestion. |
| Find the materials for Week 3 | Press `Ctrl+F` to search the loaded list. You can also add week numbers to new downloads, such as `Week3-Slides.pdf`. |
| Check whether a lecturer replaced a file | Under **Download locations and categories**, select **Refresh status**, then **View files with updates** if changes are found. |

## FAQ

**Will an update overwrite my notes?**

Moodly keeps files you've edited. If your lecturer updates the same file, you can save the new version separately. When you open a preview in another app, you're editing a temporary copy. To keep your notes, open the downloaded file from its folder instead.

**Why can I see my courses but not download anything?**

You may be looking at a cached list. Select **Refresh courses** and sign in again if prompted. If a download stopped partway through, open **Downloads** in the same window and select **Retry unfinished downloads**. Completed files stay on your PC.

**Do I need an AI assistant?**

No. You can search, sort and download files without one. To connect your own assistant, see the [English setup instructions](docs/USER_GUIDE.md#using-an-ai-assistant). **Deep Organize** asks for permission to share copies for each full content review. You decide which suggestions to apply.

**How do I switch languages?**

Go to **Settings → Interface language** (设置 → 界面语言) and choose English or 简体中文. Downloads continue, and course and file names stay as they are.

[User guide](docs/USER_GUIDE.md#english-guide) · [Development and testing (Chinese)](docs/DEVELOPMENT.md) · [简体中文](README.md)
