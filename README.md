<p align="center">
  <img src="assets/antigravity-desktop-pilot-banner.png" alt="Antigravity Desktop Pilot — Windows UIA-First AI Companion" width="100%" />
</p>

<h1 align="center">Antigravity Desktop Pilot</h1>

<p align="center">
  A fast, lightweight, Windows-native desktop companion powered by your existing <strong>Google Antigravity (<code>agy acp</code>)</strong> login, <strong>NexusWindows v3.20.14</strong> (UIA-first background desktop control), and local <strong>Whisper.net (Vulkan/CPU)</strong> Push-to-Talk voice — with <strong>zero external API keys</strong>, <strong>Skydive-style on-screen typing &amp; free ghost cursor</strong>, <strong>per-session Auto-Allow</strong>, and a <strong>scoped Sensitive Session privacy mode</strong>.
</p>

<p align="center">
  <strong>Windows 10 (19041+) / Windows 11 x64</strong> · <strong>.NET 9 WPF</strong> · <strong>MIT License</strong>
</p>

---

## Table of Contents

- [Why Antigravity Desktop Pilot?](#why-antigravity-desktop-pilot)
- [Features at a Glance](#features-at-a-glance)
- [Prerequisites](#prerequisites)
- [Download & Setup Guide](#download--setup-guide)
- [How to Use](#how-to-use)
  - [Everyday & Skydive Prompt Examples](#everyday--skydive-prompt-examples)
  - [Global Hotkeys & Pill Controls](#global-hotkeys--pill-controls)
  - [Instant Local Slash Commands](#instant-local-slash-commands)
  - [Model Selector Guide](#model-selector-guide)
  - [Session Auto-Allow Mode](#session-auto-allow-mode)
  - [Sensitive Session (Privacy Mode)](#sensitive-session-privacy-mode)
- [Architecture & Deep-Dive Documentation](#architecture--deep-dive-documentation)
- [CLI Diagnostics & Verification](#cli-diagnostics--verification)
- [Troubleshooting & FAQ](#troubleshooting--faq)
- [Security, Privacy & Clean Uninstall](#security-privacy--clean-uninstall)
- [Contributing](#contributing)

---

## Why Antigravity Desktop Pilot?

Most desktop AI agents either require a paid external LLM API key, constantly take over your real mouse and keyboard, or burn huge token budgets sending full-screen screenshots on every step.

**Antigravity Desktop Pilot** solves this cleanly on Windows:
- **Uses your existing Google Antigravity account** via the official isolated `agy.exe acp --process-per-session` interface — no API keys, no OAuth scraping, and no pollution of your IDE coding chats.
- **UIA-first background execution** reads Windows UI Automation trees instead of spamming screenshots, leaving your mouse and active window free whenever possible.
- **Protocol-level safety** enforces tool allowlists, SHA-256 binary pinning, password-manager/banking blocks, English + Arabic confirmation gates, and a hardware-fast `Ctrl+Alt+F12` Emergency Stop in C# — never relying on prompt instructions alone.

---

## Features at a Glance

- **Skydive Floating Orb, Pill & Expandable Neural Orb HUD:** Minimal `54x54` floating orb and compact BiDi Arabic/English Pill that expands into a full-page **Neural Orb HUD** (reactive WebGL2 neural orb, live **Transcript / System / Now** action feed, inline speech transcription, Settings / Activity / Quota drawers, optional ADHD focus mode, `Up`/`Down` prompt history, and one-click Copy `📋`).
- **Skydive On-Screen Live Typing (`screen_write` / `screen_clear`):** The Pilot can type directly on your screen with live character-by-character typewriter animation, custom font color (`red`, `cyan`, `gold`, `#RRGGBB`, etc.), custom background (`black`, `navy`, `transparent`, etc.), custom font size (`14–96` or `small`/`large`/`giant`), capsule `pill` or multi-line explanation `card` layouts, automatic replacement of previous cards, and automatic Arabic RTL support.
- **Upgraded AI Ghost Cursor & Top Status Pill (`pilot_cursor` + `OverlayWindow`):** Smooth arc flight, fading motion trail, target-lock corner brackets, click ripple, UIA `ControlType` cursor shape morphing, live step/verb commentary chip, and a top glass status pill with live timer & `ESC×2` quick-stop hint — all strictly click-through (`WS_EX_TRANSPARENT`) and capture-excluded (`WDA_EXCLUDEFROMCAPTURE`) without hijacking your real hardware mouse.
- **Adaptive Mouse Bursts, Local Zero-LLM Pixel Triggers & Smart Stop (`act(pace="burst")`, `wait`, `wait_change`):** Executes rapid foreground coordinate `click`, `double_click`, `right_click`, `drag`, `scroll`, and `wait(ms)` sequences locally via Win32 `SendInput` (`10–150 ms` pacing), plus sub-50 ms local **1×1 `BitBlt` `wait_change` pixel triggers** (zero cloud round-trips for reaction-speed tasks). **Smart Stop** aborts immediately on focus loss (`focus_lost`), physical user mouse movement (`user_mouse_moved` > 80 px), or `ESC×2`, returning `{ executedSteps, failedStepIndex, reason, uiaAfter }`.
- **Precision Vision Coordinate Grid (`VisionGridStamper`):** When escalating to bounded screenshots (`look(show="both")`), automatically stamps a crisp cyan 200 px / dashed-amber 100 px coordinate grid with centered `(x,y)` intersection pills for pinpoint `<canvas>` and icon clicking.
- **Browser Fast-Path (English & Arabic):** Recognizes direct URL/search intents in English and Arabic and opens the target page immediately before the first LLM turn.
- **Per-Session Auto-Allow (`⚡` / `/auto`):** Skip confirmation prompts for an entire session when running trusted tasks. Never persisted across restarts, automatically blocked in Sensitive Session, preserves all hard security blocks, and resets instantly on `+ New`, `ESC×2`, or `Ctrl+Alt+F12`.
- **Sensitive Session (`🔒` / `/sensitive`):** Lock the Pilot to a single user-picked window or rectangle with protocol-level filtering, RAM-only Arabic/English PII redaction (`[PHONE_1]`, `[EMAIL_1]`, custom terms), zero disk audit content, `wait_change` / mouse-burst restriction, and automatic `agy` conversation cleanup on exit.
- **Adaptive Local Key Bursts (`key_burst` / `repeat_until`):** Brain-decided rapid keyboard bursts (1–16 keys, ~65 ms/key) with `SendInput` extended scan codes, pixel-diff stall detection, and narrow UIA verification instead of slow per-move LLM pauses.
- **Upgraded Local Voice (Whisper STT + Ultra-Fast English Speaking Voice + Live Mid-Task Steering):**
  - **STT (`Whisper.net 1.9.6`, Vulkan GPU / CPU):** Persistent `%LOCALAPPDATA%\AntigravityDesktopPilot\models\stt\` storage across updates (`large-v3-turbo-q5_0` Recommended Default ~547 MB, `large-v3-q5_0` ~1.01 GB, `medium-q5_0` ~514 MB, `small-q5_1` ~181 MB, or Skip), flexible **4 language modes** (`en` default, `auto`, `mixed` Arabic + English, `ar`), `NoSpeechProbability` filtering, and real Vulkan GPU vs CPU detection in `--doctor`.
  - **Fast English Speaking Voice (TTS Companion · Zero API Keys · RAM-Only):** Choose across **Edge Neural** (Default · 0 MB · `Sec-MS-GEC v2` online RAM WebSocket with startup clock-skew pre-warm, silence trimming cutting ~1 s of dead air, 0 ms 64-phrase LRU cache, and Ultron-style `en-US-ChristopherNeural`), **Resident Piper TTS** (Offline · warm in-memory `piper.exe` + ~60 MB/voice), and **Windows Built-in OneCore** (Offline · ~82 ms pre-warmed · 0 MB). Powered by a **2-thread Lookahead Pipeline** (synthesizes next sentence while current plays), **Latest-Wins + Start-Sync (`<= 700 ms`)** live `speak(text)` narration synchronized with `act`, `Smart Auto` / `Always` / `Muted` activation, `Concise` / `Narrate` / `Full` style, `0.8×–1.3×` speed, and **strict Sensitive Session Guard** (blocks online TTS automatically).
  - **Hands-Free Echo Guard, Ambient Wake Gate, Live Steering & Detour/Resume:** Speaker-safe `IsPilotSpeaking` Echo Guard (+ 350 ms tail, optional Headphones Barge-In), 0-token local C# `VoiceAddressGate` (ignores casual room chatter, responds to customizable wake words & direct task controls), zero-cancel `[LIVE_USER_STEERING]` injection (+ 6s fallback), and `TaskDetourStack` auto-resume for urgent side-tasks.
  - **Two-Column SaaS Setup Wizard & Sidebar `SettingsWindow` (`⚙` / `/settings`):** Frameless obsidian-dark UI with custom controls, selectable Whisper model cards, live drive free-space awareness, download/cancel/delete management, and **10 bundled offline English voice preview clips** (~548 KB total embedded in `Setup.exe` and installed locally under `assets/voice-previews/`) so `▶ Preview` plays in RAM in `<50 ms` with zero network wait (and runs installed Piper live in RAM).
- **Live Gemini Quota & Model Analytics (`📊` / `/quota`):** Measures 5-hour and weekly Gemini quota deltas per task in the background (zero post-task wait), showing live HUD quota bars and building a speed-vs-quota leaderboard across models.
- **Living Per-App Memory (`🧠` / `/memory`):** Dynamically detects the target app via foreground process, UWP/MSIX package normalization (`Microsoft.Paint` → `mspaint`, etc.), `hwnd` caching, and `app-memory/` folder matching; organizes each `<APP>.md` into `UI Map`, `Playbooks`, and `Gotchas`; auto-learns verified workflows after non-sensitive turns in pure C#; and marks workflows stale automatically when an app updates.

---

## Prerequisites

| Requirement | Details |
| :--- | :--- |
| **Operating System** | Windows 10 (build 19041+) or Windows 11 (x64) |
| **.NET 9 SDK** | Download from [dotnet.microsoft.com/download/dotnet/9.0](https://dotnet.microsoft.com/download/dotnet/9.0) |
| **Google Antigravity CLI (`agy.exe`)** | Installed and signed in at `%USERPROFILE%\.gemini\bin\agy.exe`, on `PATH`, or pointed to via `AGY_PATH` |
| **Voice (Optional)** | Microphone + Vulkan-capable GPU (or CPU fallback). Downloads ~181 MB `ggml-small-q5_1.bin` locally unless `-SkipVoice` is used |

---

## Download & Setup Guide

### Option 1 — One-Click Windows Installer (Recommended · No Coding or .NET SDK Required)

Download the branded self-contained Windows x64 installer from **[GitHub Releases](https://github.com/AbdElrahmanKhattab/antigravity-desktop-pilot/releases/latest)**:

1. Download **`AntigravityDesktopPilot-Setup-v1.3.5-win-x64.exe`** from the [Latest Release](https://github.com/AbdElrahmanKhattab/antigravity-desktop-pilot/releases/latest) *(optional: verify against `SHA256SUMS.txt`)*.
2. Double-click **`AntigravityDesktopPilot-Setup-v1.3.5-win-x64.exe`**:
   - Automatically checks for **Google Antigravity CLI (`agy.exe`)** — if not installed yet, opens `https://antigravity.google` for you and lets you re-check with one click.
   - Lets you choose your install folder (defaults to `%LOCALAPPDATA%\Programs\AntigravityDesktopPilot`, zero admin rights, zero Registry/`PATH` edits), preview & pick your English Speaking Voice, and choose your Whisper STT tier.
   - Automatically downloads & SHA-256 verifies `NexusWindows v3.20.14` (~13 MB) and any selected offline voice/STT models.
   - Creates **Desktop** and **Start Menu** shortcuts with the custom app icon (right-click the shortcut → **Pin to taskbar** on Windows 11 for taskbar access), lets you independently toggle **automatic update checks on launch** and **Start with Windows** (opt-in per-user Startup folder shortcut), and launches the app!
3. To uninstall anytime, use the Start Menu **Uninstall Antigravity Desktop Pilot** shortcut or `Uninstall-DesktopPilot.cmd` (which also removes the per-user Startup shortcut cleanly if it was enabled).

> Prefer a portable ZIP without the GUI installer? Download **`AntigravityDesktopPilot-v1.3.5-win-x64.zip`** from the same release, extract it, and double-click **`Install-And-Run.cmd`**. Note: running an extracted portable copy directly (without the installer or `-Uninstall`) does not create or remove Windows Startup shortcuts unless you explicitly toggle **Start with Windows** from the System Tray menu.

---

### Option 2 — Developers & Contributors (Build From Source)

#### Step 1 — Clone the Repository
```powershell
git clone https://github.com/AbdElrahmanKhattab/antigravity-desktop-pilot.git
cd antigravity-desktop-pilot
```

#### Step 2 — Run the Automated Bootstrap Script

Large third-party runtime binaries (`NexusWindows.exe v3.20.14` and the optional `Whisper` model) are intentionally excluded from Git and fetched locally with strict SHA-256 verification (see [vendor/README.md](vendor/README.md)):

```powershell
# Full setup: downloads & SHA-256-verifies NexusWindows + Whisper model (-VoiceTier turbo|lite|medium|large|none), builds Release, runs all 303 tests
.\scripts\setup.ps1

# Or skip the ~181 MB local Whisper voice model download
.\scripts\setup.ps1 -SkipVoice
```

> If Windows PowerShell blocks local scripts, run once for the current window:
> `powershell -ExecutionPolicy Bypass -File .\scripts\setup.ps1`

#### Step 3 — Verify Your Environment (`--doctor`)

```powershell
.\src\DesktopPilot.App\bin\Release\net9.0-windows10.0.19041.0\DesktopPilot.App.exe --doctor | Out-Host
```

Expected healthy output:
```text
DOCTOR_DOTNET: 9.0.x
DOCTOR_AGY: exists=True signedIn=True path=...
DOCTOR_NEXUS: verifiedSha256=True path=...
DOCTOR_VOICE: modelExists=True micDevices=1 path=...
DOCTOR_STATUS: READY
```

#### Step 4 — Run the Isolated End-to-End Smoke Test (`--smoke-test`)

Proves the full live stack (`agy.exe acp` → `DesktopPilot.Bridge.exe` → `McpBridgeServer` → `NexusWindows.exe` → `OverlayWindow`) against a tiny auto-closing window without touching your apps:

```powershell
.\src\DesktopPilot.App\bin\Release\net9.0-windows10.0.19041.0\DesktopPilot.App.exe --smoke-test | Out-Host
```

#### Step 5 — Launch Antigravity Desktop Pilot

```powershell
.\src\DesktopPilot.App\bin\Release\net9.0-windows10.0.19041.0\DesktopPilot.App.exe
```

A sleek glowing circle appears near the top-right corner of your screen (drag it anywhere — its position is remembered) alongside a tray icon in your Windows notification area.

---

## How to Use

### Everyday & Skydive Prompt Examples

Click the floating orb (or press `Ctrl+Shift+Space`) and type — or press `Alt+Shift+Space` to speak in English or Egyptian Arabic:

- **Skydive On-Screen Typing:**
  - *"Write 'Do you enjoy watching the video?' on my screen in large red text on a black background."*
  - *"Make the text smaller, cyan on navy, and move it to the bottom of the screen."*
  - *"Clear the text on my screen."*
- **Free Ghost Cursor & Visual Walkthroughs:**
  - *"Move your mouse to the top-right corner, circle it, and explain step by step on my screen what your script is doing."*
  - *"Point at the Search button in this window and tell me what it does on screen."*
- **Background Desktop Automation (English or Arabic):**
  - *"Open Brave and search for weather today."*
  - *"افتح نوتباد واكتب ملخص الاجتماع"*
  - *"Open Windows Settings and turn on Dark Mode."*

### Global Hotkeys & Pill Controls

| Control / Shortcut | Action |
| :--- | :--- |
| **`Ctrl+Shift+Space`** *(or click orb)* | Toggle Pill modal open / collapsed (auto-fallbacks if another app owns the hotkey) |
| **`Alt+Shift+Space`** *(or `🎙` button)* | Toggle Push-to-Talk voice recording (press to start listening, press again to transcribe & send) |
| **`Ctrl+Alt+F12`** / **`ESC×2`** *(or `■ Stop`)* | **Emergency Stop** — halts bridge/bursts immediately, cancels ACP, revokes Auto-Allow/leases, ends Sensitive Session, clears all overlays |
| **`Up` / `Down`** inside prompt box | Cycle previous prompts (automatically disabled in Sensitive Session) |
| **`Enter` / `Escape`** on approval bar | Approve (`Allow`) or reject (`Deny`) standard confirmation prompt |
| **`⚡`** button | Toggle **Session Auto-Allow** (skip prompts for this session only) |
| **`🔒`** button | Start or end **Sensitive Session** (scoped privacy mode) |
| **`📊`** button | Open live **Gemini Quota & Model Analytics** drawer |
| **`🧠`** button | Open **Per-App Memory Viewer** |
| **`👁`** button | Toggle **Guarded Visual Fallback** (strict UIA-only vs. UIA + bounded screenshots) |
| **`+ New`** button | Start a fresh ACP session (resets context, Auto-Allow, and overlays) |
| **`📋`** button | Copy latest non-sensitive reply to clipboard |

### Instant Local Slash Commands (`0` tokens, `0` ms)

| Command | Alias | Action |
| :--- | :--- | :--- |
| `/help` | `/?` | Display slash commands and active hotkeys |
| `/new` | `/reset` | Start a fresh ACP session (ends Sensitive Session & resets Auto-Allow) |
| `/settings` | `/voice`, `/models` | Open standalone **Voice, Models & Settings** window |
| `/tts` | `/speak`, `/mute` | Cycle Speaking Voice mode (`Smart Auto` / `Always` / `Muted`) |
| `/auto` | `/autoallow`, `/allow-session` | Toggle **Session Auto-Allow** ON/OFF |
| `/sensitive` | `/privacy` | Start or end **Sensitive Session** |
| `/quota` | `/usage` | Toggle live Gemini 5h/weekly quota & model comparison drawer |
| `/memory` | `/mem` | Open Per-App Memory Viewer |
| `/visual` | — | Toggle Guarded Visual Fallback (`ON` / `OFF`) |
| `/focus` | — | Toggle Bring Launched Apps to Front (`ON` / `OFF`) |
| `/clear` | `/cls` | Clear Pill output, step chips, on-screen text, and ghost cursor |

### Model Selector Guide

Switch models anytime from the dropdown in the Pill header:
- **`Hydrogen Med`** *(default)* / **`Hydrogen Low`**: Best everyday balance of speed, low quota usage, and reliable UIA control.
- **`Helium Low` / `Helium Med` / `Helium High`**: Strong mid-tier reasoning for multi-step workflows.
- **`Neon Medium` / `Neon High`** / **`Orchestrator`**: Maximum reasoning depth for complex multi-app tasks or tricky visual/canvas layouts.

Use `📊` (`/quota`) after a few tasks to compare actual average speed and Gemini 5-hour/weekly quota usage per model on your own workflows.

### Session Auto-Allow Mode

Need the Pilot to work through a multi-step task without asking permission on every prompt?
1. Click **`⚡`** in the Pill header, type **`/auto`**, toggle it in the tray menu, or click **`Session`** right on the first approval banner.
2. An amber **`⚡ Auto-Allow Active (This Session)`** banner stays visible while enabled.
3. **Safety guardrails that stay active:** Auto-Allow is never saved to disk, automatically turns OFF on `/new`, `Ctrl+Alt+F12`, Sensitive Session, or Exit, and **never** overrides hard blocks (shells/interpreters, password managers, UAC, banking windows, or blocked Nexus tools).

### Sensitive Session (Privacy Mode)

Use **`🔒`** (or `/sensitive`) when working inside personal apps (WhatsApp, email, chat panels):
1. Pick the single target window.
2. Hover-pick a UI panel or draw the exact allowed screen rectangle.
3. Choose redaction presets (Egyptian & international phone numbers including Arabic-Indic digits, emails, URLs, cards, titles, sidebars, custom RAM-only terms).

> **Honest Cloud-Data Notice:** Text remaining inside your approved region after local redaction is still sent to the cloud model via `agy`. Sensitive Session isolates surrounding apps/chats/PII and cleans up local logs & the `agy` conversation on exit; it is not a defense against a compromised OS or malicious local process.

---

## Architecture & Deep-Dive Documentation

For the full system diagram, process isolation model, complete file map, 12-tool MCP specification, and security invariants, read the full architecture guide:

- **[Complete Architecture & Developer Guide (`docs/ARCHITECTURE_AND_GUIDE.md`)](docs/ARCHITECTURE_AND_GUIDE.md)**
  - [Architecture & Process Topology (Mermaid Diagram)](docs/ARCHITECTURE_AND_GUIDE.md#2-architecture--process-topology)
  - [Solution & File Reference](docs/ARCHITECTURE_AND_GUIDE.md#3-solution--file-reference)
  - [Planning & Execution Harness (12 MCP Tools)](docs/ARCHITECTURE_AND_GUIDE.md#4-planning--execution-harness-12-mcp-tools)
  - [Skydive On-Screen Writing & Free Ghost Cursor](docs/ARCHITECTURE_AND_GUIDE.md#5-skydive-on-screen-writing--free-ghost-cursor)
  - [Per-Session Auto-Allow Mode](docs/ARCHITECTURE_AND_GUIDE.md#6-per-session-auto-allow-mode)
  - [Sensitive Session (Scoped Privacy Mode)](docs/ARCHITECTURE_AND_GUIDE.md#7-sensitive-session-scoped-privacy-mode)
  - [Per-App Memory, Local Voice & Quota Analytics](docs/ARCHITECTURE_AND_GUIDE.md#8-per-app-learning-memory-local-voice--quota-analytics)
- **[Pinned Runtime Binaries & SHA-256 Checksums (`vendor/README.md`)](vendor/README.md)**
- **[Contribution & Pull Request Guide (`CONTRIBUTING.md`)](CONTRIBUTING.md)**
- **[AI Agent Guide & Team Workflow (`AGENTS.md`)](AGENTS.md)**
- **[MIT License (`LICENSE`)](LICENSE)**

---

## CLI Diagnostics & Verification

| Command | Purpose |
| :--- | :--- |
| `dotnet build DesktopPilot.sln -c Release /warnaserror` | Compile all 4 projects (`0` warnings enforced) |
| `dotnet test DesktopPilot.sln -c Release --no-build` | Run the full 303-test xUnit suite |
| `DesktopPilot.App.exe --doctor \| Out-Host` | Check `.NET`, `agy.exe` sign-in, `NexusWindows.exe` SHA-256, Whisper model, and microphones |
| `DesktopPilot.App.exe --smoke-test \| Out-Host` | Run isolated end-to-end UIA + overlay smoke test (`ORPHANS=0`) |
| `DesktopPilot.App.exe --voice-bench "<audioDir>" \| Out-Host` | Benchmark local Whisper transcription on `cmd1.wav`..`cmd5.wav` (or set `PILOT_VOICE_BENCH_DIR`) |

---

## Troubleshooting & FAQ

- **`agy.exe` not found in `--doctor`:** Sign in to Google Antigravity CLI, or set `AGY_PATH` to your `agy.exe` path:
  ```powershell
  $env:AGY_PATH = "C:\path\to\agy.exe"
  ```
- **Windows SmartScreen warning on first run:** Because open-source local builds and `NexusWindows.exe` are unsigned, Windows may prompt on first launch. Inspect the source and verified SHA-256 checksums in [vendor/README.md](vendor/README.md) before proceeding.
- **No microphone or skipping voice:** Run `.\scripts\setup.ps1 -SkipVoice` — all text, slash-command, overlay, cursor, and automation features work identically without the Whisper model.
- **Global hotkey already used by another app:** `HotkeyManager` automatically falls back through an alternate chord chain and prints the active hotkeys in the Pill footer.

---

## Security, Privacy & Clean Uninstall

- **Zero Global System Mutation:** Desktop Pilot never edits `~/.gemini/config/mcp_config.json`, system `PATH`, Windows Registry startup entries, scheduled tasks, or browser extensions.
- **Optional Per-User Windows Startup:** Only when you explicitly opt in (via the Setup Wizard checkbox or the System Tray **Start with Windows** toggle), the app creates a single per-user shortcut at `%APPDATA%\Microsoft\Windows\Start Menu\Programs\Startup\Antigravity Desktop Pilot.lnk` (zero admin rights, zero Registry edits). Unchecking it in Setup, toggling it off in the Tray, or running `Uninstall-DesktopPilot.cmd` / `Install-DesktopPilot.ps1 -Uninstall` removes it cleanly with zero residue.
- **Read-Only Update Checks:** When `EnableAutoUpdateCheck` is enabled in `settings.json` (toggleable in Setup or the System Tray menu), launch triggers one non-blocking, unauthenticated `GET` request to `https://api.github.com/repos/AbdElrahmanKhattab/antigravity-desktop-pilot/releases/latest` with zero user/session identifiers or telemetry. Offline, timeout, and GitHub rate-limit (`403`/`429`) states fail silently without delaying startup. Updates are **never** silently downloaded or executed — notifications are suppressed during Sensitive Sessions and only link to the validated GitHub Release page so you can verify `SHA256SUMS.txt` before installing.
- **Local Runtime Data Only:** Logs, preferences, analytics, and per-app memory live solely under `%LOCALAPPDATA%\AntigravityDesktopPilot\`.
- **1-Step Uninstall:** Run `Uninstall-DesktopPilot.cmd` (or `.\scripts\Install-DesktopPilot.ps1 -Uninstall`), or for a source/portable checkout, disable **Start with Windows** if enabled and delete the folder plus `%LOCALAPPDATA%\AntigravityDesktopPilot\`.

---

## Contributing

Forks, bug reports, and pull requests are welcome! Every PR is automatically verified on `windows-latest` via GitHub Actions (`.github/workflows/ci.yml`: binary hygiene check + `dotnet build /warnaserror` + `dotnet test`).

See **[CONTRIBUTING.md](CONTRIBUTING.md)** for the fork/branch workflow and safety invariants.

## License

Released under the **[MIT License](LICENSE)**.
