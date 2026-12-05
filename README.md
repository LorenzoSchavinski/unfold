# Unfold

Floating Windows hover overlay with stacked, lockable popups for instant word and phrase lookup.

## Features

- **Hover overlay**: Non-intrusive floating popup near hovered text on Windows.
- **Selection shortcut**: Look up selected text on demand with `Ctrl+Shift+U` (toggle Learning Mode with `Ctrl+Shift+L`).
- **Stacked lockable popups**: Pin popups in place and follow nested lookups in stacked cards.
- **Known words memory**: Tracks words you already know so repeated terms stay out of your way.
- **CLI-safe defaults**: Reuses your already-installed Claude or Codex CLI with non-interactive, CLI-safe defaults and no separate API setup.

## Requirements

- Windows 10 (19041+) or Windows 11
- .NET 9 SDK
- Installed Claude or Codex CLI

## Running

```powershell
dotnet run --project src/Unfold
```
