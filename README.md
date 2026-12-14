# QuotaBar

[![Build](https://github.com/emirgiray/QuotaBar/actions/workflows/build.yml/badge.svg)](https://github.com/emirgiray/QuotaBar/actions/workflows/build.yml)
[![Latest release](https://img.shields.io/github/v/release/emirgiray/QuotaBar?label=download&logo=github)](https://github.com/emirgiray/QuotaBar/releases/latest)

### ⬇ [Download QuotaBar.exe (latest release)](https://github.com/emirgiray/QuotaBar/releases/latest/download/QuotaBar.exe)

No installer and no .NET runtime needed — just download and run.

---

A tiny Windows tray app that shows how much of your AI coding quota is left, and when it resets, for:

| App | What you see | Where the data comes from |
| --- | --- | --- |
| **Claude** (Pro / Max) | 5-hour window, weekly window, weekly per-model (Opus/Sonnet) when your plan has them | Anthropic usage endpoint, using the sign-in the Claude desktop app or Claude Code already stored on your PC |
| **Codex** (ChatGPT plans) | 5-hour and/or weekly window, whichever your plan has | ChatGPT usage endpoint, using the sign-in Codex already stored on your PC (falls back to Codex's own session logs when offline) |
| **Antigravity** | Remaining quota and reset time per model family | Antigravity's own local server on `127.0.0.1` (needs Antigravity to be running) |

**Left-click** the tray icon to open the panel; **right-click** (or the ⚙ button) opens Settings. The panel has minimize and close buttons in its title bar, and the mouse wheel scrolls it. The tray icon itself shows one small bar per app for the tightest remaining quota (green / amber / red).

In **Settings** you can:
- toggle **Hide full / unused quotas** to collapse any window that is still at 100%,
- **show/hide each app**, and tick exactly **which models/windows** to display per app,
- pick the **refresh interval** (1 / 2 / 5 / 10 min) and **Start with Windows**,
- **Quit** the app.

> New tray icons are hidden by Windows under the **`^` "show hidden icons"** arrow — drag QuotaBar onto the taskbar to keep it visible.

## Lightweight by design

- Pure Win32 + GDI in C#, with no WinForms, WPF, Electron or WebView.
- Release builds use NativeAOT: one self-contained `.exe`, no .NET runtime needed, starts instantly, uses ~10 MB of RAM.
- Polls every 2 minutes by default (configurable) and does nothing in between.

## Privacy and security

- **No API keys, accounts or servers of its own.** QuotaBar reads the sign-ins the Claude desktop app, Claude Code and Codex already keep on your PC (the Claude desktop token is decrypted locally with Windows DPAPI, which only unlocks for your own account), and uses them only to call those vendors' own usage endpoints (`api.anthropic.com`, `chatgpt.com`). Antigravity is queried on `127.0.0.1` only.
- Tokens are read fresh each time, kept only in memory, and are **never written, logged, refreshed or sent anywhere else**.
- No telemetry and no analytics. The only things it stores are your preferences, in `HKCU\Software\QuotaBar` (and the optional `Run` entry for autostart).
- `QuotaBar.exe --dump` prints exactly what the app sees, without tokens, so you can check it or attach it to a bug report.

## Install

Download **[QuotaBar.exe](https://github.com/emirgiray/QuotaBar/releases/latest/download/QuotaBar.exe)** from the latest release and run it — it's a single self-contained file, no installer or .NET runtime required. To start it at sign-in, tick *Start with Windows* in Settings (⚙).

### Requirements per app

- **Claude:** just have the Claude desktop app signed in — QuotaBar reads its locally-stored sign-in (encrypted under your Windows account, via DPAPI, same as a browser's saved passwords). Alternatively, sign in with the Claude Code CLI (`claude`), which creates `%USERPROFILE%\.claude\.credentials.json` (`CLAUDE_CONFIG_DIR` is respected); QuotaBar tries that first and falls back to the desktop app. If the token has expired, open the Claude app or Claude Code once to refresh it.
- **Codex:** sign in to Codex with your ChatGPT account (`%USERPROFILE%\.codex\auth.json`). `CODEX_HOME` is respected.
- **Antigravity:** just have Antigravity open.

## Build from source

```powershell
# run (needs the .NET 10 SDK)
dotnet run -c Release

# parser tests
dotnet run --file tests/ParserTests.cs

# self-contained native exe (needs the "Desktop development with C++" workload for the linker)
dotnet publish -c Release -r win-x64 -o publish
```

## Notes

- The usage endpoints used here are the ones the official apps use themselves. They aren't documented public APIs and may change; if a provider breaks, please open an issue with the output of `QuotaBar.exe --dump`.
- The vendors report quotas as percentages, not absolute message or token counts, so QuotaBar shows *% left* and *% used*.
- QuotaBar is an independent project, not affiliated with Anthropic, OpenAI or Google.

## License

MIT
