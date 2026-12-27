# AI Usage Bar
A tiny native Windows desktop dashboard for Gemini and GPT.

![AI Usage Bar preview](preview.png)

*Illustrative preview with synthetic quota values.*

## Features
- 5-hour and 7-day remaining percentages and reset countdowns.
- Four-edge magnetic docking, hover-to-expand, smooth slide-in/out.
- Animated blue-violet / mint aurora, paused while collapsed.
- System tray, optional always-on-top, local cache and a loopback-only bridge.
- No API key, no prompt logging, no account email in the desktop state.

## Quick start
1. Download [AIUsageBar v2.4 for Windows](https://github.com/Twilightchaser/ai-usage-bar/releases/download/v2.4.0/AIUsageBar-v2.4-Windows.zip), extract it, and run **AIUsageBar.exe**. The ZIP includes compiled software and source.
2. Install the included `ai-usage-desktop-bridge.user.js` in Tampermonkey (or another compatible userscript manager). Allow its localhost request.
3. Sign into Gemini and ChatGPT in your own browser. Keep the [Gemini](https://gemini.google.com/app) and [ChatGPT usage](https://chatgpt.com/settings/usage?tab=overview) pages available for updates.
4. Drag the panel to any screen edge and hover to reveal. The tray icon can restore/hide the panel or reset its position.

When the browser is closed, the last values and countdowns remain cached; the software cannot fetch fresh quota by itself. The UI uses official usage data where available, but these web interfaces can change. This is an unofficial tool, not affiliated with OpenAI or Google.

## Build
Windows 10/11, .NET Framework 4.x / WPF. Run `powershell -File build.ps1` from this directory. The build output is unsigned. Source-only installation is also supported.

## Privacy and limitations
The bridge listens only on IPv4/IPv6 loopback (port 27182); updates require its custom header. No account credentials or prompts are sent by the script. The cache `state.json` remains local and is gitignored. The loopback header is not strong authentication against other local software. Official percentage fields are read when available; no fabricated message counts are used.

## Credits and license
Gemini parsing logic was adapted from [Noctyn / Gemini Inline Usage Tracker](https://github.com/Noctyn/gemini-inline-usage-tracker), authored by omp (GPL-3.0). This project distributes the modified bridge with corresponding source under GPL-3.0-or-later; see LICENSE. All provider names are the property of their respective owners. Built with AI-assisted development.
