# Antigravity Desktop Pilot — Complete Architecture & Developer Guide

**Antigravity Desktop Pilot** is a Windows-native, Skydive-style desktop automation companion powered by your existing **Google Antigravity (`agy acp`)** login, **NexusWindows v3.20.14** (UIA-first background desktop engine), and local **Whisper.net (Vulkan/CPU)** speech-to-text — with **zero external API keys**, **zero Python runtime dependencies**, **protocol-level safety gates**, **Skydive on-screen writing & free ghost cursor**, **per-session Auto-Allow**, and **Sensitive Session scoped privacy mode**.

---

## Table of Contents

1. [Design Goals & Core Principles](#1-design-goals--core-principles)
2. [Architecture & Process Topology](#2-architecture--process-topology)
3. [Solution & File Reference](#3-solution--file-reference)
4. [Planning & Execution Harness (12 MCP Tools)](#4-planning--execution-harness-12-mcp-tools)
5. [Skydive On-Screen Writing & Free Ghost Cursor](#5-skydive-on-screen-writing--free-ghost-cursor)
6. [Per-Session Auto-Allow Mode](#6-per-session-auto-allow-mode)
7. [Sensitive Session (Scoped Privacy Mode)](#7-sensitive-session-scoped-privacy-mode)
8. [Per-App Learning Memory, Local Voice & Quota Analytics](#8-per-app-learning-memory-local-voice--quota-analytics)
9. [Safety, Privacy & Security Boundaries](#9-safety-privacy--security-boundaries)
10. [Controls, CLI Modes, Setup & Clean Rollback](#10-controls-cli-modes-setup--clean-rollback)

---

## 1. Design Goals & Core Principles

1. **Zero External API Keys:** Runs through the official isolated `agy.exe acp --process-per-session --include-default-customizations=false` interface using your signed-in Antigravity account (resolved via `AGY_PATH`, `%USERPROFILE%\.gemini\bin\agy.exe`, or `PATH`). Never extracts OAuth tokens or acts as a raw-model proxy.
2. **UIA-First & Focus-Safe Execution:** Inspects and acts on Windows apps in the background via UI Automation (`windows`, `look`, `act`) plus rapid local key bursts (`key_burst`, `repeat_until`) so your cursor, keyboard, and active window stay undisturbed whenever possible.
3. **Skydive Visual Presence:** The Pilot communicates directly on-screen via live typewriter banners/cards (`screen_write`, `screen_clear`) and moves its own glowing ghost cursor (`pilot_cursor`) anywhere on screen without touching your real mouse or stealing focus.
4. **Protocol-Layer Safety Enforcement:** Every tool allowlist, sensitive-surface block, scope containment rule, redaction rule, loop guard, and confirmation gate is enforced in C# inside `McpBridgeServer` and `SafetyPolicy` — never trusted to prompt wording alone.
5. **Local Bilingual Voice (RAM-Only):** Push-to-Talk (`Alt+Shift+Space` or `🎙`) captures 16 kHz mono PCM into RAM via Win32 `winmm.dll` and transcribes locally on Vulkan GPU or CPU with Egyptian Arabic + English code-switching support.
6. **Zero System Pollution:** Never modifies `~/.gemini/config/mcp_config.json`, `PATH`, Windows Registry startup keys, scheduled tasks, or browser extensions. Enforces a single-instance mutex (`Local\AntigravityDesktopPilot_SingleInstance`) for interactive launches.

---

## 2. Architecture & Process Topology

```mermaid
flowchart LR
    User["User (Text / Slash / Voice PTT / Hotkeys)"] --> App["DesktopPilot.App.exe (.NET 9 WPF Shell)"]
    App --> UI["PillWindow + OverlayWindow (WDA_EXCLUDEFROMCAPTURE) + TrayController + ToastNotifier"]
    App --> Voice["WinMmAudioRecorder (RAM) -> WhisperNetVoiceProvider (Vulkan/CPU)"]
    App --> ACP["AcpSessionClient (agy.exe acp --process-per-session)"]
    ACP -- "stdio MCP" --> BridgeExe["DesktopPilot.Bridge.exe"]
    BridgeExe -- "Loopback TCP + 256-bit Auth Token" --> BridgeSrv["McpBridgeServer (SafetyPolicy + AutoAllow + Privacy + Overlay + Bursts + Memory)"]
    BridgeSrv -- "In-Process Events (<1ms)" --> UI
    BridgeSrv -- "stdio MCP (SHA-256 Verified)" --> Nexus["NexusWindows.exe v3.20.14 (UIA + Input Engine)"]
```

### Process & Isolation Boundaries
- **`DesktopPilot.App.exe`** (`net9.0-windows10.0.19041.0`): Main WPF UI shell, single-instance guard, global hotkey host, system tray, Windows toast notifications, local Whisper inference, loopback TCP `McpBridgeServer`, and lifecycle manager for all child processes.
- **`agy.exe acp`**: Isolated Antigravity Agent Client Protocol worker (`--process-per-session --include-default-customizations=false`), running in `%LOCALAPPDATA%\AntigravityDesktopPilot\acp-workspace` so IDE coding conversations are never polluted.
- **`DesktopPilot.Bridge.exe`**: Lightweight stdio-to-TCP relay spawned transiently per ACP session (`mcpServers`). Authenticates to `McpBridgeServer` using a per-run 256-bit random `PILOT_BRIDGE_TOKEN` validated with `CryptographicOperations.FixedTimeEquals`.
- **`NexusWindows.exe` (`v3.20.14`)**: Fetched locally by `scripts/setup.ps1` into `vendor\nexus-windows\NexusWindows.exe`, verified against `SafetyPolicy.ExpectedNexusSha256` (`9bc04550af88017a14a8079b43567b55102fa4750f38e1804214d671e6ddb715`) before every startup, with `NEXUS_SHARED_HOME` isolated to `%LOCALAPPDATA%\AntigravityDesktopPilot\nexus-state`.

---

## 3. Solution & File Reference

| Project / Path | Purpose |
| :--- | :--- |
| **`DesktopPilot.sln`** | Solution combining `DesktopPilot.Core`, `DesktopPilot.Bridge`, `DesktopPilot.App`, and `DesktopPilot.Tests`. |
| **`Directory.Build.props`** | Sets `SuppressTfmSupportBuildWarnings=true` for a strict 0-warning Release build (`/warnaserror`). |
| **`scripts/setup.ps1`** | Bootstrap script: verifies `.NET 9` & `agy.exe`, downloads pinned `NexusWindows v3.20.14` + optional Whisper model with SHA-256 checks, builds & runs xUnit tests. |
| **`vendor/README.md`** | Documents exact upstream URLs and pinned SHA-256 checksums for excluded runtime binaries. |
| **`src/DesktopPilot.Core/Acp/AcpSessionClient.cs`** | JSON-RPC ACP client: portable `ResolveDefaultAgyPath()`, `initialize`, `session/new`, `session/set_model`, `session/prompt`, `session/cancel`, `DeleteConversationAsync`, thread-safe `_writeLock`, `ResetSessionAsync`, crash recovery (`IsRunning`), and `OperationalRules`. |
| **`src/DesktopPilot.Core/Acp/AgyUsageClient.cs`** | Queries `agy.exe usage --json` to read live 5-hour / weekly Gemini quota windows and calculate per-task delta consumption. |
| **`src/DesktopPilot.Core/Acp/SessionQuotaTracker.cs`** | Tracks per-session and daily token totals, cache hit rates, and context health (`Healthy` / `Growing` / `Reset Recommended`). |
| **`src/DesktopPilot.Core/Acp/TaskAnalyticsStore.cs`** | Logs per-task duration, model ID, tokens, and 5-hour/weekly quota deltas to `%LOCALAPPDATA%\AntigravityDesktopPilot\analytics.jsonl` and computes speed-vs-quota model summaries. |
| **`src/DesktopPilot.Core/Commands/SlashCommandRouter.cs`** | Zero-latency local slash command router (`/help`, `/new`, `/auto`, `/sensitive`, `/quota`, `/memory`, `/visual`, `/focus`, `/clear`). |
| **`src/DesktopPilot.Core/Mcp/ScreenOverlayModels.cs`** | Immutable records (`ScreenWriteCommand`, `ScreenClearCommand`, `PilotCursorCommand`), `OverlayColorParser` (named + hex + Arabic RTL detection), and `OverlayFontSizeParser` (`14..96` & named presets). |
| **`src/DesktopPilot.Core/Mcp/McpBridgeServer.cs`** | Protocol-level MCP firewall & harness: exposes 13 allowlisted tools (including live `speak` with Start-Sync), enforces `SafetyPolicy`, sensitive-HWND hard-blocks, `SessionAutoAllow`, Sensitive Session scoping/redaction, 3-strike repeat-loop guard (`-32002`), fast `key_burst`/`repeat_until`, in-process `screen_write`/`screen_clear`/`pilot_cursor`/`speak`, image budget tracking, argument normalization, response compaction, and `memory_read`/`memory_save`. |
| **`src/DesktopPilot.Core/Mcp/NexusEngineHost.cs`** | Starts, SHA-256 verifies, pre-warms (`initialize` + `notifications/initialized`), and cleanly disposes `NexusWindows.exe`. |
| **`src/DesktopPilot.Core/Safety/SafetyPolicy.cs`** | Enforces the 13-tool allowlist, blocks shells/interpreters and `file:`/`javascript:`/`data:` URIs, validates `window`, `launch`, `act`, `key_burst`, `repeat_until`, `screen_write`, `screen_clear`, `pilot_cursor`, `speak`, `memory_read`, `memory_save`, guards visual fallback & foreground hand-off, and flags English + Arabic irreversible keywords. |
| **`src/DesktopPilot.Core/Privacy/SensitiveScope.cs`** & **`RedactionEngine.cs`** | Multi-monitor DPI-aware `ScopeRect` containment math, `SensitiveSessionState`, and Unicode-normalized Arabic/English regex redaction (`[PHONE_1]`, `[EMAIL_1]`, `[URL_1]`, `[CARD_1]`, `[TERM_1]`). |
| **`src/DesktopPilot.Core/Mcp/IMouseBurstInjector.cs`** & **`Win32MouseBurstInjector.cs`** | Native Win32 `SendInput(INPUT_MOUSE)` burst injector for `act(pace="burst", pace_ms=10..150)` coordinate `click`/`double_click`/`right_click`/`drag`/`scroll`/`wait(ms)` sequences plus sub-50 ms local 1×1 `BitBlt` `wait_change` pixel triggers, with per-step `IsStopped`, foreground HWND, and physical mouse-takeover (`user_mouse_moved`) Smart Stop, lightweight `OverlayWindow.ShowBurstStepPulse`, and cursor restoration. |
| **`src/DesktopPilot.Core/Memory/AppMemoryStore.cs`**, **`AppMemoryDistiller.cs`** & **`AppVersionDetector.cs`** | Living App Memory: dynamic dual app detection (topmost external foreground process via Z-order walk + live `app-memory/` folder scan), structured `UI Map` / `Playbooks` / `Gotchas` sections (`format: v2`), post-turn pure-C# auto-learn distillation (`VerifiedPc`, strictly skipped in Sensitive Session, `RedactionEngine` + `SecretPattern` filtered), and automatic version staleness detection. |
| **`src/DesktopPilot.Core/Settings/UserPreferences.cs`** | Persists non-sensitive user preferences (`SelectedModel`, `VisualFallbackEnabled`, `BringLaunchedAppsToFront`, `EnableWindowsToasts`, orb coordinates) to `%LOCALAPPDATA%\AntigravityDesktopPilot\settings.json`. |
| **`src/DesktopPilot.Core/Voice/*.cs`** | `VoiceModelCatalog` (4 STT tiers + fast English-only Edge/Piper/Windows TTS registry with pinned SHA-256 hashes, persistent `%LOCALAPPDATA%\AntigravityDesktopPilot\models\`), `ModelDownloadService` (streaming MB/speed, Cancel/Retry, `.download` → SHA-256 → atomic move, Delete/Free Space), `WhisperNetVoiceProvider` (4 language modes, dynamic app prompt, `NoSpeechProbability`, real Vulkan vs CPU detection), `EdgeNeuralTtsProvider` (`Sec-MS-GEC v2`, startup clock-skew pre-warm, 64-entry short-phrase LRU cache), `PiperTtsProvider` (resident warm `piper.exe` Channel-backed RAM streaming), `AudioPcmHelper` (`TrimSilencePcm16` dead-air trimmer), `VoiceOutputCoordinator` (2-stage Lookahead Pipeline, Latest-Wins + Start-Sync live `speak`, Sensitive Session online-TTS guard), `SpeechTextSanitizer` + `SentenceStreamBuffer`, `VoicePreviewService` (10 bundled offline English clips), `HandsFreeVoicePipeline` (`IsPilotSpeaking` Echo Guard + 350 ms tail + optional Headphones Barge-In), `VoiceAddressGate` (0-token local hybrid wake/steering/detour classifier), `TaskDetourStack`, and `WinMmAudioRecorder` (RAM-only 16 kHz PCM). |
| **`src/DesktopPilot.Core/Audit/AuditLogger.cs`** | Daily JSONL audit logger (`%LOCALAPPDATA%\AntigravityDesktopPilot\logs\audit-yyyy-MM-dd.jsonl`) with recursive secret/text redaction and RAM-only ring-buffer mode during Sensitive Sessions. |
| **`src/DesktopPilot.Bridge/Program.cs`** | Entry point for `DesktopPilot.Bridge.exe` (`McpStdioBridgeClient.RunAsync`). |
| **`src/DesktopPilot.App/App.xaml.cs`** | Application orchestrator: `--doctor`, `--smoke-test`, `--voice-bench`, single-instance mutex, interactive wiring, slash commands, Session Auto-Allow, mid-turn steering, crash auto-recovery, PTT toggle, emergency stop, Sensitive Session lifecycle, and clean shutdown. |
| **`src/DesktopPilot.App/Native/*.cs`** | `HotkeyManager`, `WindowFocusHelper` (Z-order external process + `TryGetProcessNameByHwnd`), `Win32KeyBurstInjector`, `Win32MouseBurstInjector`, `Win32RamAudioPlayer` (WinMM + Media Foundation in-RAM MP3/WAV/PCM16 playback with silence trimming), `WindowsBuiltInTtsProvider` (pre-warmed ~82 ms WinRT OneCore offline RAM TTS), `NativeUiaHelper`, `VisionGridStamper` (unified screen-pixel cyan/amber 100 px grid + magenta `CLICK(x,y)` crosshairs), `ToastNotifier`, and `SensitiveImageHelper` (in-RAM scope cropper). |
| **`src/DesktopPilot.App/UI/*.xaml(.cs)`** | `PillWindow` (floating orb + modal, prompt history, copy button, quota/analytics drawer, `🔊` Speak Mode & `⚙` Settings buttons, `⚡` Auto-Allow + `🔒` Sensitive banners, approval bar), `SettingsWindow` (frameless dark SaaS sidebar-navigated Voice & Models manager with custom dark controls, selectable STT tier cards, storage bar, downloads/cancel/delete, fast English TTS selector, Wake Words, and instant offline / live installed `▶ Preview`), `HudWindow` (full-page WebGL2 Neural Orb HUD, click-through compact mode while acting, live Transcript / System / Now feeds, inline voice dictation, Speak Mode / Style / Settings & Activity drawers, ADHD mode), `OverlayWindow` (Skydive live typing banner, upgraded glowing ghost cursor with arc flight/trail/brackets/ControlType morphing/commentary chip, top glass status pill, scope border), `TrayController`, `MemoryViewerWindow`, `SensitiveSetupWindow`, and `RegionPickerOverlay`. |
| **`tests/DesktopPilot.Tests/*.cs`** | 312 xUnit unit & cross-phase integration tests covering `SafetyPolicy`, `McpBridgeServer`, `ClickAccuracyAndLiveSpeechTests`, `VoiceCatalogAndSttTests`, `VoiceOutputAndCatalogTests`, `LiveSteeringAndDetourTests`, `VoiceEndToEndIntegrationTests`, `MouseBurstTests`, `LivingMemoryTests`, `ClickPacingAndClockTests`, `VisionGridStamperTests`, `HandsFreeVoiceTests`, `HudControllerTests`, `UxBatchingOverlayQuotaTests`, `OverlayAndAutoAllowTests`, `SensitiveSessionTests`, `CommandsAndPortabilityTests`, `PreferencesQuotaAndOverlayTests`, `AppMemoryStoreTests`, `AuditLoggerTests`, and `VoiceAndMemoryTests`. |

---

## 4. Planning & Execution Harness (13 MCP Tools)

### Exposed vs. Hard-Blocked Tools

| Category | Tools | Protocol Behavior |
| :--- | :--- | :--- |
| **Desktop Observation & Control (`5`)** | `windows`, `window`, `look`, `act`, `launch` | Forwarded to SHA-256–verified `NexusWindows.exe` after `SafetyPolicy`, sensitive-HWND checks, argument normalization, loop guard, `[EXACT_RECTS]` extraction, and response compaction. |
| **Fast Local Input (`2`)** | `key_burst`, `repeat_until` | Executed locally via `Win32KeyBurstInjector` (~65 ms/key) for safe navigation/game keys (`up`, `down`, `left`, `right`, `space`, `tab`, `pageup`, `pagedown`, `home`, `end`, `w`, `a`, `s`, `d`) with narrow `look(query=...)` stop conditions — eliminates redundant LLM pauses. Hard-denied in Sensitive Session. |
| **Skydive Overlay & Live Speech (`4`)** | `screen_write`, `screen_clear`, `pilot_cursor`, `speak` | Handled directly in `McpBridgeServer` (`< 1 ms`, zero Nexus round-trip); visual tools dispatch to capture-excluded `OverlayWindow` and `speak` enqueues live RAM-only voice narration through `VoiceOutputCoordinator` (respecting Sensitive Session online-TTS blocking). |
| **Per-App Memory (`2`)** | `memory_read`, `memory_save` | Local read/write against `%LOCALAPPDATA%\AntigravityDesktopPilot\app-memory\` with secret rejection (`memory_save` hard-denied in Sensitive Session). |
| **Hard-Blocked Nexus Tools (`4`)** | `notifications`, `clipboard`, `logs`, `screenshot` | Stripped from `tools/list` and rejected with JSON-RPC `-32601` at the bridge — even when Session Auto-Allow is ON. |

### Harness Execution Cycle
1. **Plan First:** `OperationalRules` instructs the model to consult `[Relevant App Memory]` (auto-injected by `AcpSessionClient`) or call `memory_read(app)` before acting.
2. **Compact Observation, Adaptive Batching, Mouse Bursts & Local Pixel Triggers:** Inspect via `windows(filter=...)` → `look(show="elements", max_elements=60)` and batch predictable steps in one `act` call with `then="changes"` and `expect`. For rapid foreground coordinate sequences (`click`, `double_click`, `right_click`, `drag`, `scroll`, `wait(ms)`, and local zero-LLM `wait_change` pixel triggers via 1×1 `BitBlt`), `act(pace="burst", pace_ms=35, foreground=true)` routes locally through `IMouseBurstInjector` (`Win32MouseBurstInjector`, clamped `10–150 ms`), firing a lightweight `ShowBurstStepPulse` per step, restoring the hardware mouse position on completion, and automatically downgrading/blocking pixel sampling during Sensitive Session. If focus changes, the user physically jerks the mouse (`user_mouse_moved` > 80 px), `ESC×2` fires, or a step fails mid-burst, **Smart Stop** aborts immediately and returns `{ executedSteps, failedStepIndex, reason, uiaAfter }`. For safe keyboard loops, use `key_burst`/`repeat_until`.
3. **Argument Normalization:** `McpBridgeServer.NormalizeActArguments` fixes common LLM parameter quirks (`action: "type"` → `kind: "typeText"`, `doubleClick` → `double_click`, `rightClick` → `right_click`, `hotkey`/`shortcut`/`press` and plural `keys` → `kind: "key", key: "..."`, `Return` → `enter`, `Escape` → `esc`, `del` → `delete`, `drag.target`/`start` & `mouse_down -> mouse_move -> mouse_up` chains → `drag(from, to)`, `scroll.direction`/`amount`/`delta` → `scrollY`/`scrollX`, `submit: true` → appended `enter` step, `launch.args` array → single string, local `wait(ms)` execution, and strips redundant selectors on repeated key steps).
4. **Verify & Loop Guard:** Models must verify real outcomes via read-back. Repeating the exact same `act`/`launch`/`window` call **3 times consecutively** without re-observing triggers the **Loop Guard (`-32002`)** to force a fresh `look` or tactic switch.
5. **Safe Escalation:** For canvas/timeline controls without UIA (e.g., video editors or icon-only toolbars), `look(show="both")` provides up to 2 bounded screenshots/turn (`target: "x,y"` paired with the exact `screenshotId`). Foreground hand-off (`foreground=true`) triggers the approval banner (with optional task lease or session auto-allow).
6. **Mid-Turn Steering & Crash Recovery:** Sending a new prompt while a turn is running cancels the current turn (`session/cancel`) and steers immediately. If `NexusWindows.exe` or `agy.exe` exits unexpectedly in normal mode, `HandlePromptAsync` restarts them automatically; if it occurs during a Sensitive Session, the Sensitive Session ends safely (fail-closed) first.

---

## 5. Skydive On-Screen Writing & Free Ghost Cursor

Inspired by Skydive's ambient desktop presence, the Pilot can communicate visually right on your desktop through `OverlayWindow` (transparent, `WS_EX_TRANSPARENT` click-through, `WS_EX_NOACTIVATE` focus-safe, and `WDA_EXCLUDEFROMCAPTURE` excluded from screenshots/recordings):

### `screen_write` & `screen_clear`
- **Styles:**
  - `pill` (default for short text): High-contrast rounded capsule (`CornerRadius="999"`), generous proportional padding, soft drop shadow — ideal for bold on-screen answers/questions (e.g. red text on solid black).
  - `card` (auto-selected for multi-line text, `>75` chars, or when `title` is set): Sleek rounded card (`MaxWidth="820"`) with an optional colored header title — ideal for step-by-step script or code explanations.
  - `subtitle`: Cinematic bottom caption bar.
  - `minimal`: Floating text with crisp drop shadow and transparent background.
- **Styling Controls:** Any friendly color name (`red`, `coral`, `cyan`, `gold`, `emerald`, `purple`, `white`, `black`, `navy`, `transparent`, etc.) or validated hex (`#RGB` / `#RRGGBB` / `#AARRGGBB`) for `text_color`, `bg_color`, and `border_color`; numeric `font_size` (`14–96`) or presets (`xs`, `small`, `medium`, `large`, `xl`, `giant`).
- **Live Typewriter & BiDi RTL:** Character-by-character typewriter animation (`typewriter=true` by default, with live `▌` caret and adaptive speed so long explanations stay brisk) plus automatic `RightToLeft` flow when Arabic script is present.
- **Positioning & Lifetime:** Supports `upper_center` (default), `center`, `top`, `bottom`, corners, `near_cursor`, or explicit `(x, y)` coordinates clamped to monitor work area. Persists after a turn finishes until updated, cleared via `screen_clear`, `/clear`, `+ New`, or `Ctrl+Alt+F12` (or auto-hides after `duration_ms`).

### `pilot_cursor`
- **Free Movement:** Moves an independent glowing vector cursor anywhere on screen via `action`: `"move"`, `"point"`, `"circle"` (smooth circular orbit gesture), `"click"` (expanding ripple ring), or `"hide"`.
- **Targeting:** Accepts explicit screen `(x, y)` coordinates **or** a semantic `target` from the last `look` (e.g. `target: "[3]"` or element name), automatically resolved to the element center in `McpBridgeServer`.
- **Non-Intrusive:** Never moves or captures your real Windows hardware mouse. Supports custom accent `color` and an optional floating `label` badge. In Sensitive Session, coordinates outside the approved `ScopeRect` are rejected with `-32010`.

---

## 6. Per-Session Auto-Allow Mode

When you want an uninterrupted autonomous session without clicking Allow on every step, you can enable **Session Auto-Allow** (user-controlled only — the model can never enable it):

- **4 Ways to Toggle:**
  1. Click **`⚡`** in the Pill header.
  2. Click **`Session`** directly on any approval banner to approve the current step and auto-allow the rest of the session.
  3. Type **`/auto`** (aliases `/autoallow`, `/allow-session`) in the Pill input (`0` tokens).
  4. Toggle **`Auto-Allow This Session (No Prompts)`** in the system tray menu.
- **What It Skips:** Interactive confirmation banners for MCP calls (`foreground=true`, unlisted `launch` apps, `window(action="close")`, >2 visual fallback images, irreversible keywords) and ACP non-pilot tool prompts. Every auto-approved action is still recorded in `audit-yyyy-MM-dd.jsonl` as `mcp_tool_auto_allowed` or `acp_permission_auto_allowed`.
- **Non-Negotiable Safety Invariants:**
  - **Never persisted** to `settings.json` — always starts OFF on every app launch.
  - **Automatically revoked** on `+ New` (`/new`), **Emergency Stop (`Ctrl+Alt+F12`)**, entering **Sensitive Session**, or app exit.
  - **Blocked during Sensitive Session** (`SetSessionAutoAllow(true)` returns `false`).
  - **Hard blocks stay enforced:** Shells/interpreters (`powershell.exe`, `cmd.exe`, `python.exe`, etc.), unsafe URIs (`file:`, `javascript:`, `data:`), blocked Nexus tools (`notifications`, `clipboard`, `logs`, `screenshot`), and sensitive windows (password managers, UAC, banking) remain hard-blocked even when Session Auto-Allow is active.

---

## 7. Sensitive Session (Scoped Privacy Mode)

Sensitive Session is a temporary, non-persisted per-session privacy boundary activated via `🔒` in the Pill header, `/sensitive`, or `Sensitive Session` in the Tray menu.

### Cloud-Data Notice & Honest Limits
- Content inside your approved region (after local redaction) is still sent to the cloud model through `agy`. The setup wizard displays this notice explicitly before activation.
- Sensitive Session prevents accidental leakage of surrounding apps, chats, tabs, and PII — it is not a defense against a compromised OS or malicious local process.

### Setup & Protocol Enforcement
1. **3-Step Deterministic Setup (`SensitiveSetupWindow` + `RegionPickerOverlay`):** Pick target window → hover-pick a UI element or draw a screen rectangle (`ScopeRect`, multi-monitor DPI-aware) → choose redaction presets (`Phones` including Egyptian & Arabic-Indic digits, `Emails`, `URLs`, `Cards`, `Window Title`, `Sidebar/Tabs`, `Redact My Prompts`), custom RAM-only terms, and optional allowlist. Images are **OFF by default**.
2. **Protocol-Level Filtering (`McpBridgeServer` + `SafetyPolicy`):**
   - `windows`: returns one synthetic `"Scoped window"` entry.
   - `look`: forces `window = scope.Hwnd` and `show="elements"`, drops elements outside `scope.Rect`, strips sidebar/tab/notification subtrees, replaces window titles, runs `RedactionEngine` (deterministic RAM-only `[PHONE_1]`/`[EMAIL_1]`/`[TERM_1]` placeholders), and drops images (or crops strictly to `scope.Rect` in RAM via `SensitiveImageHelper.CropToScopeInRam` if opted in).
   - `act` & `pilot_cursor`: reject out-of-scope targets with `-32010` (`scope_expansion_required`), block escape key chords (`Alt+Tab`, `Ctrl+L`, `Ctrl+T/W/N`, `Win+*`, `F6`, `Alt+F4`), and enforce English + Arabic irreversible-action confirmations.
   - `launch`, `memory_save`, `key_burst`, `repeat_until`, `SessionAutoAllow`, and non-pilot ACP tools (`run_command`, file edits) are **hard-denied**.
   - **Integrity Checks:** Tracks window move/resize and conversation anchor hash; pauses (`-32011`) if the window closes or the active chat/header changes.
3. **Persistence & UI Leakage Prevention:**
   - `AuditLogger` writes only `sensitive_session_started` and `sensitive_session_ended` (with tool count) to disk; detailed traces live only in a RAM ring buffer wiped on exit. `analytics.jsonl` and `app-memory` are untouched.
   - Prompt history (`Up`/`Down`) and the Copy button (`📋`) are disabled/hidden; Windows Toast notifications send only `"Sensitive task finished."` with inline reply disabled.
   - Ending the session (`End`, `/new`, Tray, `Ctrl+Alt+F12`, Exit, or crash recovery) wipes RAM state, resets ACP (`ResetSessionAsync`), and cleans up the `agy` conversation via `agy.exe conversations clean --yes <sessionId>`.

---

## 8. Per-App Learning Memory, Local Voice & Quota Analytics

- **Living Per-App Memory (`AppMemoryStore` + `AppMemoryDistiller` + `AppVersionDetector`):**
  - **Dynamic Dual Detection & UWP/HWND Attribution:** `DetectAppHint(prompt, activeProcessName)` dynamically scans all folders under `%LOCALAPPDATA%\AntigravityDesktopPilot\app-memory\`, checks bilingual Arabic/English aliases, normalizes UWP/MSIX package IDs (`Microsoft.Paint` → `mspaint`, `Microsoft.WindowsNotepad` → `notepad`, etc.) without truncating on dots, caches `hwnd → app` across turns via `WindowFocusHelper.TryGetProcessNameByHwnd`, and falls back to the real topmost external foreground process (`WindowFocusHelper.TryGetTopExternalProcessName()`, Z-order walk skipping DesktopPilot's own PID, shell hosts, and sensitive apps) so context auto-injects and saves to the exact target app even when typing inside Pill or HUD.
  - **Structured Sections (`UI Map`, `Playbooks`, `Gotchas`):** Organizes each `<APP>.md` (`format: v2`) into a `UI Map` (UIA vs Canvas/Vision + mouse burst support + verified shortcuts), `Playbooks`, and `Gotchas`. Retrieves the `UI Map` plus top 2 matching `Playbooks`/`Gotchas` (`<= 1800` chars), excluding `stale` entries.
  - **Privacy-Safe Post-Turn Auto-Learn (`AppMemoryDistiller`):** After every successful non-sensitive turn (`SensitiveSessionState.IsActive == false`), distills the bridge's sanitized turn trace in pure C# (zero extra LLM calls, never recording raw typed text/values) and updates `UI Map`, `Playbooks`, and `Gotchas` with `Provenance = VerifiedPc` after filtering through `RedactionEngine` + `SecretPattern`.
  - Automatically checks running executable versions via `AppVersionDetector` and marks outdated workflows `stale` when an app updates.
  - View, edit, or delete memories anytime in the built-in **Memory Viewer (`🧠` or `/memory`)**.
- **Local Bilingual Voice (`WinMmAudioRecorder` + `WhisperNetVoiceProvider`):**
  - Captures 16 kHz mono PCM strictly in RAM (`MemoryStream`, never writes `.wav` files to disk).
  - Transcribes locally via `Whisper.net 1.9.6` using Vulkan GPU acceleration with automatic CPU fallback and Egyptian Arabic + English code-switching prompt conditioning (`ggml-small-q5_1.bin`).
- **Live Gemini Quota & Model Analytics (`AgyUsageClient` + `SessionQuotaTracker` + `TaskAnalyticsStore`):**
  - Queries live 5-hour and weekly Gemini quota before and after every task, showing exact per-task percentage consumption and building a model speed-vs-quota leaderboard inside the `📊` (`/quota`) drawer.

---

## 9. Safety, Privacy & Security Boundaries

- **Engine SHA-256 Pinning:** `NexusEngineHost` hashes `vendor\nexus-windows\NexusWindows.exe` before every launch and refuses to start on mismatch.
- **Shell & URI Blocking:** `cmd`, `powershell`, `pwsh`, `python`, `node`, `regedit`, `wscript`, `mshta`, `bash`, `wsl`, and `file:`/`javascript:`/`data:` URIs cannot be launched via `launch`.
- **Sensitive Surface Protection:** Password managers (`1Password`, `Bitwarden`, `KeePass`, `LastPass`, `Dashlane`, `Proton Pass`), UAC/LockApp (`consent.exe`, `lockapp.exe`), and banking/checkout windows are stripped from `windows` **and** their HWNDs/IDs are tracked so subsequent `look`/`act`/`window`/`key_burst`/`repeat_until` calls targeting them are rejected (`-32601`).
- **Emergency Stop (`Ctrl+Alt+F12` or `■ Stop`):** Immediately sets `McpBridgeServer.IsStopped = true`, revokes foreground leases and `SessionAutoAllow`, cancels ACP (`session/cancel`), ends any active Sensitive Session, discards any active mic recording, and clears all on-screen text and ghost cursor overlays.
- **Audit Redaction:** `AuditLogger` recursively redacts sensitive keys (`text`, `value`, `content`, `password`, `secret`, `token`, `apikey`, `api_key`, `authorization`, `cookie`) before writing JSONL lines to disk.

---

## 10. Controls, CLI Modes, Setup & Clean Rollback

### Hotkeys, Slash Commands & Models
- **Global Hotkeys:** `Ctrl+Shift+Space` (Toggle Pill, with automatic conflict fallback chain), `Alt+Shift+Space` (Push-to-Talk Voice), `Ctrl+Alt+F12` (Emergency Stop).
- **Local Slash Commands (`0` tokens):** `/help`, `/new`, `/auto`, `/sensitive`, `/quota`, `/memory`, `/visual`, `/focus`, `/clear`.
- **Models in Pill:** `Hydrogen Med` (default), `Hydrogen Low`, `Helium Low`, `Helium Med`, `Helium High`, `Neon Medium`, `Neon High`, `Orchestrator`.

### CLI Verification Modes
- `DesktopPilot.App.exe --doctor | Out-Host`: Verifies `.NET`, portable `agy.exe` + sign-in status, SHA-256 verified `NexusWindows.exe`, Whisper model availability, and input microphones.
- `DesktopPilot.App.exe --smoke-test | Out-Host`: Runs an isolated end-to-end test against an unobtrusive, auto-closing target window in strict UIA-only mode (`12` tools, `WDA_EXCLUDEFROMCAPTURE`, live `screen_write` + `pilot_cursor` overlay render, `windows -> look -> act -> look` with independent Nexus UIA + live control read-back) and exits with `0` orphan processes.
- `DesktopPilot.App.exe --voice-bench [audioDir] | Out-Host`: Benchmarks local `Whisper.net` model load and transcription across `cmd1.wav`..`cmd5.wav` (also supports `PILOT_VOICE_BENCH_DIR`).

### Automatic Update Checks & Optional Per-User Startup
- **GitHub Releases Check (`GitHubReleaseUpdateCheckService`):** On interactive launch (single-instance gated, skipped for `--doctor`, `--smoke-test`, `--voice-bench`), if `UserPreferences.EnableAutoUpdateCheck` is `true` (persisted in `%LOCALAPPDATA%\AntigravityDesktopPilot\settings.json`, default `true`, toggleable via Installer or System Tray), sends one non-blocking unauthenticated `GET` to `https://api.github.com/repos/AbdElrahmanKhattab/antigravity-desktop-pilot/releases/latest` (5 s timeout, cancelled on shutdown, zero tokens/telemetry).
- **SemVer & Strict URL Validation:** Compares remote `tag_name` against the app's authoritative assembly version (`SemVer.FromAssembly`), and only permits `https://github.com/AbdElrahmanKhattab/antigravity-desktop-pilot/releases/...` URLs. Offline, timeout, and rate-limit (`403`/`429`) responses degrade silently. Never downloads or executes binaries automatically — users manually verify `SHA256SUMS.txt` on GitHub Releases.
- **Sensitive Session Suppression:** `UpdateNotificationPolicy` suppresses update banners and Windows Toasts while `SensitiveSessionState.IsActive` is `true`, and `PillWindow.SetSensitiveMode(true)` hides any active update banner immediately.
- **Opt-In Windows Startup (`StartupShortcutManager` + `InstallerEngine`):** Controlled independently from auto-update checks via a per-user shortcut at `%APPDATA%\Microsoft\Windows\Start Menu\Programs\Startup\Antigravity Desktop Pilot.lnk` (zero admin rights, zero Registry Run keys, zero scheduled tasks). Created only when explicitly opted in via the Installer checkbox or System Tray toggle, and removed cleanly on opt-out, upgrade uncheck, or uninstall (`Uninstall-DesktopPilot.cmd` / `scripts/Install-DesktopPilot.ps1 -Uninstall`).

### Local Data & Clean Uninstall
- **Runtime Data Directory:** `%LOCALAPPDATA%\AntigravityDesktopPilot\` (`logs\`, `app-memory\`, `acp-workspace\`, `nexus-state\`, `settings.json`, `analytics.jsonl`).
- **Uninstall / Rollback:** Run `Uninstall-DesktopPilot.cmd` (which invokes `scripts/Install-DesktopPilot.ps1 -Uninstall`) to stop processes and remove Desktop, Start Menu, and per-user Startup shortcuts plus the install folder (pass `-PurgeData` to also remove `%LOCALAPPDATA%\AntigravityDesktopPilot\`). Standalone portable extractions that were never installed do not create shortcuts unless **Start with Windows** is toggled on in the Tray. No registry keys, scheduled tasks, services, `PATH` entries, browser extensions, or Antigravity config files are ever created.
