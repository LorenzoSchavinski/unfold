# Unfold

*Crusader Kings–style nested hover explanations for any Windows app — powered by a built-in offline Local AI or your existing Claude / Codex subscription.*

![Unfold nested popups demo](assets/demo-nested-popups.gif)

## Highlights

- **Hover any word anywhere**: Hold `Alt` + hover in browsers, PDFs, terminals, IDEs, or chats via Windows UI Automation with automatic 2x upscaled Windows OCR fallback.
- **Explain selected phrases**: Highlight any phrase and press `Ctrl+Shift+U` to explain it in context.
- **Lockable nested popups**: Crusader Kings–style stacked cards with a top-edge lock progress bar — pin a card and hover underlined words inside it to unfold deeper cards.
- **Ask Deeper**: Built-in mini follow-up chat window isolated from quick hovers, with live streaming and a copy button.
- **Built-in Local AI (offline)**: One-click download (`Fast ~1.1 GB`, `Balanced ~2.4 GB`, `Quality ~4.5 GB`, or custom `.gguf`), Vulkan GPU + CPU fallback, and automatic GPU/RAM unload after 30 minutes idle.
- **Or use Claude / Codex CLI**: Reuse your already signed-in local `claude` or `codex` CLI with no extra API keys or separate billing.
- **Selective web search (Claude & Codex)**: Optional web search for unknown terms (automatic when unsure or one-click from the card footer) with a **Web** / **Original** toggle, plus web search inside **Ask Deeper**; Local Mini AI stays offline.
- **Reading & customization**: **Bionic Reading**, quick inline translation (anonymous per-IP MyMemory API with local cache), **Words** history with hover-to-preview, dark/light themes with custom colors, and live session token tracking in the Debug tab.

## Quick Start

### Portable Release

1. Download `Unfold-win-x64.zip` from GitHub Releases and unzip it.
2. Run `Unfold.exe` (self-contained — no .NET install required).
3. Click the tray icon anytime to open **Settings**.

Portable releases are unsigned, so Windows SmartScreen may prompt on first launch (click **More info** then **Run anyway**, or verify the SHA256 checksum or build from source).

### Build from Source

Requires the **.NET 9 SDK** on **Windows 10/11**.

```powershell
# Run directly
dotnet run --project src/Unfold

# Publish a self-contained single-file executable
dotnet publish src/Unfold/Unfold.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true
```

## Privacy & CLI Safety

- **100% local storage**: Settings, known words, cached definitions, and downloaded local AI models stay in `%LOCALAPPDATA%\Unfold`.
- **Conservative CLI reuse**: Runs your official signed-in `claude` / `codex` CLIs without token scraping or retry storms, using a paced queue and auto-recycled warm Claude sessions.

## License

[MIT](LICENSE)
