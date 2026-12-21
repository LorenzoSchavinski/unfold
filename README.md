<p align="center">
  <img src="assets/unfold-icon.png" alt="" width="86">
</p>

<h1 align="center">Unfold</h1>

<p align="center">
  <strong>Look up a word or explain it in context without leaving the page.</strong><br>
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
  <a href="#dictionary-credits">Credits</a> ·
  <a href="#privacy">Privacy</a> ·
  <a href="https://github.com/LorenzoSchavinski/unfold/releases/latest">Release notes</a>
</p>

<picture>
  <source media="(prefers-reduced-motion: reduce)" srcset="assets/unfold-still.png">
  <img src="assets/demo-nested-popups.gif" width="100%" alt="Unfold explains fork in a Git guide, opens a second card for repository, then explains fork in a Discord chess conversation.">
</picture>

*Different context, different answers.*

## Get started

1. [Download the portable ZIP](https://github.com/LorenzoSchavinski/unfold/releases/latest/download/Unfold-win-x64.zip), extract it and run **Unfold.exe** on Windows 10 or 11.
2. Choose a mode beside **General**. **Explain** uses AI to explain a word in context. **Dictionary** shows offline definitions and readings.
3. For **Explain**, choose Local Mini AI, Claude or Codex under **AI Engine**. For **Dictionary**, open **Dictionaries** to download a pack or import a Yomitan ZIP.
4. Hold <kbd>Alt</kbd> and point at a word.

<picture>
  <source media="(prefers-reduced-motion: reduce)" srcset="assets/dictionary-demo.png">
  <img src="assets/dictionary-demo.gif" width="100%" alt="Unfold defines mist in English, then shows the readings and stroke count for 湖 (lake).">
</picture>

*Two languages, both offline.*

## While you read

| To do this | Use |
| --- | --- |
| Look up a word | Hold <kbd>Alt</kbd> and hover, even inside another card. |
| Select a region | Press <kbd>Alt</kbd> + <kbd>S</kbd> and drag around the text. Explain also sends nearby text to your selected provider for context. |
| Switch modes | Press <kbd>Alt</kbd> + <kbd>M</kbd> and choose a mode. |
| Keep a card open | Click **Pin**. Drag the header to move it. |
| Translate an answer | Click the language button. Click again to restore the original. |
| Ask another question | Click **Ask deeper in chat** on an Explain card. |
| Check an unfamiliar name | With Claude or Codex, click **Search web**. |
| Keep an entry | Click **Save** to close the card and revisit it in **Words → Saved**. |
| Export to Anki | In **Words → Saved** (Dictionary mode), click **Export to Anki**. |

Open **Words → Recent** for each mode's history. Click the tray icon to change shortcuts, auto pinning or appearance.

## Privacy

Windows reads text locally through accessibility features or OCR. Settings, history and packs stay in `%LOCALAPPDATA%\Unfold`.

Dictionary and Local Mini AI work offline after download. Claude and Codex can receive the word, surrounding text and window title. Quick translation sends text to MyMemory.

## Dictionary credits

JMdict and KANJIDIC2 by [EDRDG](https://www.edrdg.org/edrdg/licence.html) and entries by [Wiktionary contributors](https://www.wiktionary.org/) use [CC BY-SA 4.0](https://creativecommons.org/licenses/by-sa/4.0/). See [sources and licenses](notices/Dictionary-sources.md). Unfold uses [MIT](LICENSE).

<details>
<summary>Build from source</summary>

On Windows with the .NET 10 SDK, run this from the repository root.

```powershell
dotnet run --project src/Unfold
```

To build the portable Windows app, run this command. Distribute the entire publish folder, including the license and notices.

```powershell
dotnet publish src/Unfold/Unfold.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=false
```

</details>
