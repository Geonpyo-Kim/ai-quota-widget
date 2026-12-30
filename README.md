# AI Quota Widget

A lightweight, native Windows desktop watch-ring widget that shows your **remaining AI quotas** and **reset times** at a glance — in a single clean row pinned to the top-right of your desktop.

![AI Quota Widget Preview](docs/preview.png)

## Features

- **Zero-config auto-detection**: Automatically detects which AI CLIs/sessions are installed on your PC (`Antigravity`, `Claude`, `ChatGPT/Codex`) and adjusts the single-row widget width dynamically. You can also toggle individual cards anytime from `⚙ → 표시할 카드 선택`.
- **Concentric watch rings (Remaining %)**:
  - **Outer ring**: Weekly remaining quota (%)
  - **Inner ring**: 5-hour remaining quota (%)
  - **Center number**: The lower (bottleneck) remaining percentage, automatically turning amber at `≤ 20%` and red at `≤ 10%`
  - **Below each ring**: Compact, non-overlapping weekly & 5-hour remaining `%` and exact local reset times (hover any card for full countdown tooltips)
- **Quick Peek while working (`Ctrl + Alt + U`)**:
  - Normally pinned quietly to the desktop behind app windows (survives `Win + D`)
  - Press **`Ctrl + Alt + U`** (or left-click the System Tray icon) from any app to pop the widget on top for a quick glance
  - Click back into your work window (or press `ESC` / `Ctrl + Alt + U` / `↓`) to tuck it right back onto the desktop
- **Smart auto-refresh**:
  - Refreshes automatically on the clock at **`:00` and `:30`** every hour (plus manual `↻` refresh anytime)
  - Automatically refreshes **5 seconds after laptop wake-up** from sleep
  - Automatically refreshes **~75 seconds after a quota reset timestamp** so restored `100%` limits appear right away
- **Optional Windows notifications**: Toast alerts when remaining quota drops to `≤ 15%` or when a limit finishes resetting (toggleable in `⚙` or Tray menu).

## Quick Start (No Installation Required)

1. Download **`AIQuotaWidget-win-x64.exe`** from [Releases](https://github.com/Geonpyo-Kim/ai-quota-widget/releases).
2. Double-click to run — it automatically snaps to the top-right corner of your primary screen and detects your logged-in AI CLIs.
3. *(Optional)* Open `⚙ → Windows 시작 시 자동 실행` to launch automatically on boot.

> **Windows SmartScreen note**: Because this open-source binary is unsigned, Windows Defender SmartScreen may show a warning on first launch. Click **More info → Run anyway**, or build directly from source below.

## Supported Providers

| Provider | Detection / Data Source | Quota Windows |
| --- | --- | --- |
| **Antigravity** (`Gemini Models` & `3rd-party`) | Official `agy usage --json` CLI | Weekly + 5-hour + reset times |
| **Claude** (Pro / Max / Team) | Local Claude Code session (`~/.claude/.credentials.json`) | Weekly + 5-hour + reset times |
| **ChatGPT / Codex** (Plus / Pro) | Local Codex CLI session (`~/.codex/auth.json`) | Weekly + 5-hour + reset times |

Want to add Cursor, GitHub Copilot, or another AI service? See [CONTRIBUTING.md](CONTRIBUTING.md) — adding a provider takes just one file implementing `IUsageProvider`.

## Privacy & Security

- **100% local & read-only**: This widget **never** sends credentials or usage data to any third-party server, and **never modifies** `~/.claude/.credentials.json` or `~/.codex/auth.json`. All token management and login flows are delegated to each tool's official CLI (`agy`, `claude`, `codex`).
- **Transparent builds**: Official release executables are built directly from this repository via GitHub Actions (`.github/workflows/release.yml`) with published SHA-256 checksums.

## Build from Source

Requires Windows 10/11 and the [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0).

```powershell
git clone https://github.com/Geonpyo-Kim/ai-quota-widget.git
cd ai-quota-widget
dotnet build -c Release
```

To build a portable single-file `.exe`:

```powershell
dotnet publish -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -o publish
```

## Disclaimer

This is an independent, unofficial open-source project and is **not affiliated with, endorsed by, or sponsored by Google, Anthropic, or OpenAI**. Some quota endpoints (such as Claude and ChatGPT/Codex usage endpoints) are undocumented internal endpoints that may change or stop working at any time.

## License

[MIT](LICENSE)
