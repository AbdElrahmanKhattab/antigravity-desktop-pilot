# Antigravity Desktop Pilot — Complete Architecture & User Guide

**Antigravity Desktop Pilot** is a Windows-native, Skydive-style desktop assistant powered by your existing **Antigravity / Google AI Pro** subscription (`agy acp`), **NexusWindows v3.20.14** (UIA-first background desktop engine), and local **Whisper.net (Vulkan/CPU)** speech-to-text — with zero external API keys, zero Python runtime dependencies, and strict protocol-level safety gates.

---

## 1. Design Goals & Core Principles

1. **Zero External API Keys:** Uses `agy.exe acp --process-per-session --include-default-customizations=false` with your signed-in Antigravity session (discovered via `AGY_PATH`, `%USERPROFILE%\.gemini\bin\agy.exe`, or `PATH`). Never extracts OAuth tokens or runs a raw-model proxy.
2. **Focus-Safe & UIA-First:** Acts on Windows applications in the background via UI Automation (`windows`, `look`, `act`) with fast local key bursts (`key_burst`, `repeat_until`) so your mouse, keyboard, and foreground window stay untouched whenever possible.
3. **Full-Capability Safe Escalation:** UIA-first by default, with guarded escalation to bounded screenshots (`show="both"` + `screenshotId`, up to 2 images/turn) for canvas/timeline apps like CapCut, and user-confirmed `foreground=true` hand-off (with optional 90-second per-HWND session lease) only when background input is impossible.
4. **Local Bilingual Voice (RAM-Only):** Push-to-Talk (`Alt+Shift+Space` or `🎙`) captures 16 kHz mono PCM into RAM via Win32 `winmm.dll` and transcribes locally on Vulkan GPU or CPU with Egyptian Arabic + English code-switching support.
5. **Per-App Learning Memory & Quota Analytics:** Remembers version-tracked workflows per app under `%LOCALAPPDATA%\AntigravityDesktopPilot\app-memory\` and tracks live 5-hour / weekly Gemini usage deltas per task in `%LOCALAPPDATA%\AntigravityDesktopPilot\analytics.jsonl`.
6. **Zero System Pollution:** Does not modify `~/.gemini/config/mcp_config.json`, `PATH`, Windows Registry startup keys, or browser extensions. Enforces a single-instance mutex for interactive launches.

---

## 2. Architecture & Process Topology

```mermaid
flowchart LR
    User["User (Text / Slash / Voice PTT / Hotkeys)"] --> App["DesktopPilot.App.exe (WPF Shell)"]
    App --> UI["PillWindow + OverlayWindow (WDA_EXCLUDEFROMCAPTURE) + TrayController"]
    App --> Voice["WinMmAudioRecorder (RAM) -> WhisperNetVoiceProvider (Vulkan/CPU)"]
    App --> ACP["AcpSessionClient (agy.exe acp --process-per-session)"]
    ACP -- "stdio MCP" --> BridgeExe["DesktopPilot.Bridge.exe"]
    BridgeExe -- "Loopback TCP + 256-bit Auth Token" --> BridgeSrv["McpBridgeServer (SafetyPolicy + Loop Guard + Privacy + Memory)"]
    BridgeSrv -- "stdio MCP (SHA-256 Verified)" --> Nexus["NexusWindows.exe v3.20.14 (UIA + Input Engine)"]
```

### Process & Isolation Boundaries
- **`DesktopPilot.App.exe`** (`net9.0-windows10.0.19041.0`): Main WPF UI shell, single-instance guard, hotkey host, tray icon, toast notifications, local Whisper inference, TCP `McpBridgeServer`, and lifecycle manager for child processes.
- **`agy.exe acp`**: Isolated Antigravity Agent Client Protocol worker (`--process-per-session --include-default-customizations=false`), running in `%LOCALAPPDATA%\AntigravityDesktopPilot\acp-workspace` so IDE coding conversations are never polluted.
- **`DesktopPilot.Bridge.exe`**: Lightweight stdio-to-TCP relay spawned transiently per ACP session (`mcpServers`). Authenticates to `McpBridgeServer` using a per-run 256-bit `PILOT_BRIDGE_TOKEN` (`CryptographicOperations.FixedTimeEquals`).
- **`NexusWindows.exe` (`v3.20.14`)**: Fetched locally by `scripts/setup.ps1` into `vendor\nexus-windows\NexusWindows.exe`, verified against `SafetyPolicy.ExpectedNexusSha256` (`9bc04550af88017a14a8079b43567b55102fa4750f38e1804214d671e6ddb715`) before every launch, with `NEXUS_SHARED_HOME` isolated to `%LOCALAPPDATA%\AntigravityDesktopPilot\nexus-state`.

---

## 3. Solution & File Reference

| Project / Path | Purpose |
| :--- | :--- |
| **`DesktopPilot.sln`** | Solution combining `Core`, `Bridge`, `App`, and `Tests`. |
| **`Directory.Build.props`** | Sets `SuppressTfmSupportBuildWarnings=true` for a clean 0-warning Release build. |
| **`scripts/setup.ps1`** | Bootstrap script: verifies `.NET 9` & `agy.exe`, downloads pinned `NexusWindows` v3.20.14 + optional `Whisper` model with strict SHA-256 checks, builds & runs xUnit tests. |
| **`src/DesktopPilot.Core/Acp/AcpSessionClient.cs`** | JSON-RPC ACP client: portable `ResolveDefaultAgyPath()`, `initialize`, `session/new`, `session/set_model`, `session/prompt`, `session/cancel`, `DeleteConversationAsync`, thread-safe `_writeLock`, `ResetSessionAsync`, crash recovery (`IsRunning`), and `OperationalRules`. |
| **`src/DesktopPilot.Core/Acp/AgyUsageClient.cs`** | Queries `agy.exe usage --json` (or `--format json`) to display live 5-hour / weekly Gemini quota windows and per-task delta consumption. |
| **`src/DesktopPilot.Core/Commands/SlashCommandRouter.cs`** | Zero-latency local slash command router (`/help`, `/new`, `/sensitive`, `/quota`, `/memory`, `/visual`, `/focus`, `/clear`). |
| **`src/DesktopPilot.Core/Mcp/McpBridgeServer.cs`** | Protocol-level MCP firewall & harness: filters `tools/list` to 9 tools, enforces `SafetyPolicy`, sensitive-HWND hard-blocks, Sensitive Session scoping/redaction, 3-strike repeat-loop guard (`-32002`), fast `key_burst`/`repeat_until` execution, image budget tracking, argument normalization, `windows` compaction, `memory_read`/`memory_save`, and `OverlayIntent` emission. |
| **`src/DesktopPilot.Core/Mcp/NexusEngineHost.cs`** | Starts, SHA-256 verifies, pre-warms (`initialize` + `notifications/initialized`), and cleanly disposes `NexusWindows.exe`. |
| **`src/DesktopPilot.Core/Safety/SafetyPolicy.cs`** | Enforces the 9-tool allowlist, blocks shells/interpreters and `file:`/`javascript:`/`data:` URIs, validates `window`, `launch`, `act`, `key_burst`, `repeat_until`, `memory_read`, `memory_save`, guards visual fallback & foreground hand-off, and flags English + Arabic irreversible keywords. |
| **`src/DesktopPilot.Core/Privacy/*.cs`** | `SensitiveScope`, `SensitiveSessionState`, and `RedactionEngine` (Egyptian/international phones, Arabic-Indic digits, emails, URLs, cards, custom RAM-only terms, scope containment & anchor integrity). |
| **`src/DesktopPilot.Core/Memory/AppMemoryStore.cs`** | Reads/writes versioned per-app markdown files (`<APP>.md`), detects app binary version drift (`stale`), seeds starter workflows (`chrome`, `brave`, `msstore`, `notepad`, `settings`, `capcut`), retrieves top 1–2 relevant sections (`<= 1800` chars), and rejects secrets. |
| **`src/DesktopPilot.Core/Settings/*.cs`** | `UserPreferencesStore` (model, visual fallback, focus, toast toggle, orb coordinates), `SessionQuotaTracker`, and `TaskAnalyticsStore` (model speed/quota leaderboard). |
| **`src/DesktopPilot.Core/Voice/*.cs`** | `IVoiceInputProvider`, `WinMmAudioRecorder` (Win32 `winmm.dll` RAM-only 16 kHz PCM), and `WhisperNetVoiceProvider` (`Whisper.net 1.9.6` Vulkan/CPU bilingual Arabic/English). |
| **`src/DesktopPilot.Core/Audit/AuditLogger.cs`** | Daily JSONL audit logger (`%LOCALAPPDATA%\AntigravityDesktopPilot\logs\audit-yyyy-MM-dd.jsonl`) with recursive secret redaction and RAM-only ring buffer mode during Sensitive Sessions. |
| **`src/DesktopPilot.Bridge/Program.cs`** | Entry point for `DesktopPilot.Bridge.exe` (`McpStdioBridgeClient.RunAsync`). |
| **`src/DesktopPilot.App/App.xaml.cs`** | Application orchestrator: `--doctor`, `--smoke-test`, `--voice-bench`, single-instance mutex, interactive wiring, slash commands, mid-turn steering, crash auto-recovery, PTT toggle, emergency stop, Sensitive Session lifecycle, and clean shutdown. |
| **`src/DesktopPilot.App/Native/*.cs`** | `HotkeyManager`, `WindowFocusHelper`, `Win32KeyBurstInjector`, and `SensitiveImageHelper` (in-RAM scope cropper). |
| **`src/DesktopPilot.App/UI/*.xaml(.cs)`** | `PillWindow` (floating orb + modal, prompt history, copy button, quota/analytics drawer, approval banner), `OverlayWindow` (capture-excluded ghost cursor + scope border), `TrayController` (synced checkmarks), `ToastNotifier`, `MemoryViewerWindow`, `SensitiveSetupWindow`, and `RegionPickerOverlay`. |
| **`tests/DesktopPilot.Tests/*.cs`** | xUnit test suite covering `SafetyPolicy`, `McpBridgeServer`, `AppMemoryStore`, `AuditLogger`, `WinMmAudioRecorder`, `UserPreferences`/`SessionQuotaTracker`, `SensitiveSession`/`RedactionEngine`, `SlashCommandRouter`, and `ResolveDefaultAgyPath`. |

---

## 4. How the Planning & Execution Harness Works

### Exposed vs. Blocked MCP Tools
- **Allowed (`12` tools):**
  - `windows`: lists desktop windows & dialogs (sensitive windows and hidden zero-area clutter are stripped).
  - `window`: `restore`, `minimize`, `maximize`, `bottom`, `front`, `move`, `resize`, and `close` (prompts user).
  - `launch`: opens safe apps, `https://` URLs, or `ms-settings:` pages; prompts user for unlisted executables.
  - `look`: UIA-first element/text/table inspection (`show="elements"`, `query`, `within`, `max_elements`); guarded `show="both"`/`"image"` visual fallback.
  - `act`: batched UI actions (`steps: [...]`) with `observation` and `expect` assertions.
  - `key_burst` / `repeat_until`: rapid local safe-key bursts (~65 ms/key) and condition-checked loops without repeated LLM round-trips (blocked in Sensitive Session).
  - `screen_write` / `screen_clear`: Skydive-style on-screen typing banner & explanation cards (custom text/background color, font size, position, typewriter animation, Arabic/English RTL, capture-excluded).
  - `pilot_cursor`: independent glowing ghost cursor (`move`, `point`, `circle`, `click`, `hide`) targeting explicit `(x, y)` or semantic `look` element references without moving the user's real mouse.
  - `memory_read` / `memory_save`: reads and stores concise per-app workflows locally.
- **Hard-Blocked (`4` Nexus tools):** `notifications`, `clipboard`, `logs`, `screenshot` are stripped from `tools/list` and rejected at protocol level (`-32601`).

### The Harness Loop
1. **Plan First:** `OperationalRules` instructs the model to check `[Relevant App Memory]` (auto-injected by `AcpSessionClient`) or call `memory_read(app)` before acting.
2. **Compact Observation & Batching:** Inspect via `windows(filter=...)` -> `look(show="elements", max_elements=60)` and batch predictable steps in one `act` call with `then="changes"` and `expect`, or use `key_burst`/`repeat_until` for repetitive safe-key sequences.
3. **Argument Normalization:** `McpBridgeServer.NormalizeActArguments` fixes common LLM quirks (`action: "type"` -> `kind: "typeText"`, `doubleClick` -> `double_click`, `rightClick` -> `right_click`, `Return` -> `enter`, `Escape` -> `esc`, `submit: true` -> appended `enter` key step, `launch.args` array -> single string).
4. **Verify & Recover:** Models must confirm real outcomes (search results loaded, text read back). If the same `act`/`launch`/`window` call repeats **3 times consecutively** without a `look`/`windows` re-observation, the bridge triggers the **Loop Guard (`-32002`)** to force a fresh observation or tactic change.
5. **Escalate Safely:** For canvas/timeline controls without UIA (e.g., CapCut), the model can use `look(show="both")` (up to 2 images/turn before asking) and click using `target: "x,y"` paired with the exact `screenshotId`. If `act` returns `handOff.ask`, `foreground=true` triggers the user approval banner (with optional 90-second HWND lease).
6. **Mid-Turn Steering & Crash Recovery:** Sending a new prompt while a turn is active cancels the running turn (`session/cancel`) and immediately steers to the new prompt. If `NexusWindows.exe` or `agy.exe` exits unexpectedly in normal mode, `HandlePromptAsync` restarts them automatically; if it exits during a Sensitive Session, the Sensitive Session ends safely (fail-closed) before recovery.

---

## 5. Safety & Privacy Controls

- **Engine Pinning:** `NexusWindows.exe` is SHA-256 verified before every start.
- **Shell & URI Blocking:** `cmd`, `powershell`, `pwsh`, `python`, `node`, `regedit`, `wscript`, `mshta`, `bash`, `wsl`, and `file:`/`javascript:`/`data:` URIs cannot be launched.
- **Sensitive Surface Protection:** Password managers (`1Password`, `Bitwarden`, `KeePass`, `LastPass`, etc.), UAC/LockApp, and banking/checkout windows are filtered out of `windows` responses **and** their HWNDs/IDs are recorded so any subsequent `look`/`act`/`window` call targeting them is blocked (`-32601`).
- **Confirmation Gates:** Required for `window(action="close")`, unlisted apps in `launch`, English + Arabic irreversible keywords (`send`, `delete`, `pay`, `buy`, `publish`, `install`, `uninstall`, `format`, `transfer`, `checkout`, `إرسال`, `حذف`, `دفع`, `شراء`, `تحويل`, `نشر`), `foreground=true`, >2 screenshots in one turn, and any non-pilot ACP tool (`run_command`, file writes, etc.). Press `Enter` to Allow or `Escape` to Deny.
- **Emergency Stop (`Ctrl+Alt+F12` or `■ Stop`):** Immediately sets `McpBridgeServer.IsStopped = true`, revokes active foreground leases, cancels ACP (`session/cancel`), ends any active Sensitive Session, discards any active microphone buffer, and clears the overlay.

---

## 6. Controls, Models, CLI Modes & Rollback

### Hotkeys, Slash Commands & UI Controls
- **Toggle Pill:** `Ctrl+Shift+Space` (fallback chain: `Alt+Shift+Space`, `Ctrl+Alt+V`, `Alt+F9`) or click the floating orb / tray icon.
- **Push-to-Talk Voice:** `Alt+Shift+Space` (or `🎙` button inside the expanded modal). Press once to start listening (orb turns rose-red `Listening…`), press again to transcribe and run.
- **Emergency Stop:** `Ctrl+Alt+F12` or `■ Stop`.
- **Prompt History & Copy:** `Up`/`Down` arrows recall previous non-sensitive prompts; `📋` copies the latest non-sensitive reply.
- **Local Slash Commands (0 tokens):** `/help`, `/new`, `/auto`, `/sensitive`, `/quota`, `/memory`, `/visual`, `/focus`, `/clear`.
- **Available Models in Pill:**
  - `Hydrogen Med` (`gemini-4-hydrogen-medium`, default) & `Hydrogen Low` (`gemini-4-hydrogen-low`)
  - `Helium Low` (`gemini-helium-low`), `Helium Med` (`gemini-helium-medium`), `Helium High` (`gemini-helium-high`)
  - `Neon Medium` (`gemini-4-neon-medium`) & `Neon High` (`gemini-4-neon-high`)
  - `Orchestrator` (`gemini-pro-orchestrator-neon`)

### CLI Verification Modes
- `DesktopPilot.App.exe --doctor | Out-Host`: Checks `.NET`, portable `agy.exe` & sign-in status, SHA-256 verified `NexusWindows.exe`, Whisper model availability, and input microphones.
- `DesktopPilot.App.exe --smoke-test | Out-Host`: Runs an isolated end-to-end test against an unobtrusive, auto-closing target window in strict UIA-only mode (9 tools, `WDA_EXCLUDEFROMCAPTURE`, `windows -> look -> act -> look` with independent UIA + control read-back), cleans up temp state, and exits with `0` orphan processes.
- `DesktopPilot.App.exe --voice-bench [audioDir] | Out-Host`: Benchmarks local `Whisper.net` model load and transcription across `cmd1.wav`..`cmd5.wav` (also supports `PILOT_VOICE_BENCH_DIR`).

### Local Data & Clean Uninstall
- **Runtime Data:** `%LOCALAPPDATA%\AntigravityDesktopPilot\` (`logs\`, `app-memory\`, `acp-workspace\`, `nexus-state\`, `preferences.json`, `analytics.jsonl`).
- **Uninstall / Rollback:** Stop `DesktopPilot.App.exe` and delete the project folder plus `%LOCALAPPDATA%\AntigravityDesktopPilot\`. No registry keys, scheduled tasks, services, `PATH` entries, or Antigravity config files are created.

---

## 7. Sensitive Session (Scoped Privacy Mode)

Sensitive Session is a temporary, non-persisted per-session privacy boundary activated via `🔒` in the Pill header, `/sensitive`, or `Sensitive Session` in the Tray menu.

### Cloud-Data Notice & Honest Limits
- Content inside the approved region (after local redaction) is still sent to the cloud model via `agy`. The setup wizard displays this notice explicitly before activation.
- It is not a defense against a compromised OS or malicious local process.

### Setup & Enforcement
1. **3-Step Deterministic Setup (`SensitiveSetupWindow` + `RegionPickerOverlay`):** Pick target window -> hover-pick or draw rectangle (`ScopeRect`, multi-monitor DPI-aware) -> choose redaction presets (`Phones` including Egyptian & Arabic-Indic digits, `Emails`, `URLs`, `Cards`, `Window Title`, `Sidebar/Tabs`, `Redact My Prompts`), custom RAM-only terms, and optional allowlist. Images are **OFF by default**.
2. **Protocol-Level Bridge Filtering (`McpBridgeServer` + `SafetyPolicy`):**
   - `windows`: returns one synthetic `"Scoped window"` entry.
   - `look`: forces `window = scope.Hwnd` and `show="elements"`, strips elements outside `scope.Rect`, excludes sidebar/tab/notification subtrees, replaces titles, runs `RedactionEngine` (stable RAM-only `[PHONE_1]`/`[EMAIL_1]`/`[TERM_1]` placeholders), and drops images (or crops strictly to `scope.Rect` in RAM via `SensitiveImageHelper.CropToScopeInRam` if opted in).
   - `act`: rejects out-of-scope targets with `-32010` (`scope_expansion_required`), blocks escape key chords (`Alt+Tab`, `Ctrl+L`, `Ctrl+T/W/N`, `Win+*`, `F6`, `Alt+F4`), and enforces English + Arabic irreversible-action confirmations.
   - `launch`, `memory_save`, `key_burst`, `repeat_until`, and non-pilot ACP tools (`run_command`, file edits) are **hard-denied**.
   - **Integrity Checks:** Tracks window move/resize and anchor hash; pauses (`-32011`) if the window closes or the active chat/header changes.
3. **Persistence & UI Leakage Prevention:**
   - `AuditLogger` writes only `sensitive_session_started` and `sensitive_session_ended` (with tool count) to disk; `analytics.jsonl` and `app-memory` are untouched.
   - Prompt history (`Up`/`Down`) and the Copy button (`📋`) are disabled/hidden during Sensitive Session; Windows Toast notifications send only a generic `"Sensitive task finished."` message with inline reply disabled.
   - Ending the session (`End` button, `/new`, Tray, `Ctrl+Alt+F12` Emergency Stop, Exit, or crash recovery) wipes RAM state, resets ACP (`ResetSessionAsync`), and deletes the `agy` conversation via `agy.exe conversations clean --yes <sessionId>`.
