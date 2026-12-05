# Unfold

Floating Windows hover overlay with stacked, lockable popups for instant word and phrase lookup.

## Features

- **Hover & selection lookup**: Non-intrusive popup near hovered text on Windows, or on demand for selected text with `Ctrl+Shift+U` (toggle Learning Mode with `Ctrl+Shift+L`). Hover spin deduplication prevents duplicate requests.
- **Stacked lockable popups**: Pin popups in place and follow nested lookups in stacked cards.
- **Known words & "Got it"**: Tracks known words so repeated terms stay out of your way; **Got it** marks a word known and closes the popup cleanly.
- **Models & speed controls**: Curated model dropdowns for Claude (Haiku, Sonnet, Opus, Fable) and Codex (GPT-6 Luna, Sol, Astra), configurable reasoning effort (defaults to `low`), Fast / Priority speed tier, and live streaming explanations on Claude.
- **2x upscaled OCR**: Faster screen text capture with 2x upscaled OCR and a selectable Reading/OCR language.
- **Translation & output language**: Selectable output language and a one-click quick translate toggle on popups (free MyMemory API with local cache).
- **Bionic reading & Appearance**: Bionic reading mode plus an Appearance tab for presets, custom colors, font family/size/weight, and popup width.
- **Debug Inspector**: Built-in Debug Inspector tab to audit exact prompts, token estimates, and step-by-step latency.
- **CLI-safe defaults**: Reuses your installed Claude or Codex CLI with non-interactive, CLI-safe defaults and no separate API setup.

## Requirements

- Windows 10 (19041+) or Windows 11
- .NET 9 SDK
- Installed Claude or Codex CLI
- Windows OCR language packs installed for non-English Reading/OCR languages (such as Portuguese)

## Running

```powershell
dotnet run --project src/Unfold
```
