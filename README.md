<p align="center">
  <img src="assets/unfold-icon.png" alt="" width="86">
</p>

<h1 align="center">Unfold</h1>

<p align="center">
  <strong>Understand a word without leaving the page.</strong><br>
  Hold Alt and hover over text in a PDF, chat, browser or code editor on Windows.
</p>

<p align="center">
  <a href="https://github.com/LorenzoSchavinski/unfold/releases/latest"><img src="https://img.shields.io/github/v/release/LorenzoSchavinski/unfold" alt="Latest release"></a>
  <a href="https://github.com/LorenzoSchavinski/unfold/releases"><img src="https://img.shields.io/github/downloads/LorenzoSchavinski/unfold/total?color=2ea77a" alt="Total release asset downloads"></a>
  <a href="https://github.com/LorenzoSchavinski/unfold/stargazers"><img src="https://img.shields.io/github/stars/LorenzoSchavinski/unfold?style=social" alt="GitHub stars"></a>
  <a href="LICENSE"><img src="https://img.shields.io/github/license/LorenzoSchavinski/unfold" alt="MIT license"></a>
  <a href="#get-started"><img src="https://img.shields.io/badge/platform-Windows-0078D4" alt="Windows"></a>
</p>

<p align="center">
  <a href="#get-started">Get started</a> ·
  <a href="#privacy">Privacy</a> ·
  <a href="https://github.com/LorenzoSchavinski/unfold/releases/latest">Release notes and checksum</a>
</p>

<picture>
  <source media="(prefers-reduced-motion: reduce)" srcset="assets/unfold-still.png">
  <img src="assets/demo-nested-popups.gif" width="100%" alt="Unfold explains fork in a Git guide, opens a second card for repository, then explains fork in a Discord chess conversation.">
</picture>

*The same word in Git and chess. The demo uses sample answers and condensed timing.* [Still image](assets/unfold-still.png)

## Get started

1. [Download the portable ZIP](https://github.com/LorenzoSchavinski/unfold/releases/latest/download/Unfold-win-x64.zip), extract it and run **Unfold.exe** on Windows 10 or 11. The app includes the .NET runtime.
2. Open **General → AI Engine**. Choose **Local Mini AI** and download a model for offline explanations, or choose **Claude** or **Codex** if you already use their signed-in command line tools.
3. Hold <kbd>Alt</kbd> and point at “fork” in the sentence below. The first lookup can take a few seconds while the model loads.

> A fork lets you experiment before opening a pull request.

Keep the pointer on the card to pin it. In the demo, hovering over “repository” inside the answer opens a second card beside it. Click outside the cards to return to the page.

The portable build is unsigned. If Windows shows a warning, compare the ZIP’s SHA256 hash with the [release checksum](https://github.com/LorenzoSchavinski/unfold/releases/latest/download/Unfold-win-x64.sha256.txt) before running it.

## While you read

| To do this | Use |
| --- | --- |
| Explain a word | Hold <kbd>Alt</kbd> and hover over the word. |
| Translate an answer | Click the language button on the card. Click again to return to the original. |
| Ask another question | Enable **Ask deeper in chat** under **General → Popup Extras**. |
| Check an unfamiliar name | With Claude or Codex, use **Search web**. When a match adds information, switch between **Web** and **Original**. |
| Keep the answer you prefer | Click **Got it** on the version you want. Revisit it in **Words**. |

To explain a whole phrase, select it and press <kbd>Ctrl</kbd> + <kbd>Shift</kbd> + <kbd>U</kbd>.

Click the tray icon to change the hover key, languages or card appearance. You can enable Bionic Reading in **Appearance**.

## Privacy

Unfold reads text through Windows accessibility features or uses Windows text recognition when needed. Settings, word history and downloaded models stay in `%LOCALAPPDATA%\Unfold`.

* **Local Mini AI** runs explanations on your device after the model download.
* **Claude and Codex** can send the term, surrounding text and window title to your provider. Automatic web search for unfamiliar terms is on by default and can be disabled in General.
* **Quick translation** uses MyMemory. Text sent for translation can leave your device even when you use Local Mini AI.

<details>
<summary>Build from source</summary>

On Windows with the .NET 9 SDK, run this from the repository root.

```powershell
dotnet run --project src/Unfold
```

To build a portable Windows executable, run this command.

```powershell
dotnet publish src/Unfold/Unfold.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true
```

</details>
