# Antigravity Desktop Pilot

A fast, lightweight, Windows-native desktop automation companion powered by your existing **Google Antigravity (`agy acp`)** session, **NexusWindows v3.20.14** (UIA-first background desktop control), and local **Whisper.net (Vulkan/CPU)** Push-to-Talk voice — with **zero external API keys**, **protocol-level safety gates**, and a **scoped Sensitive Session privacy mode**.

---

## Highlights

- **Zero External API Keys:** Runs through the official isolated `agy.exe acp --process-per-session --include-default-customizations=false` interface using your signed-in Antigravity account. Never extracts OAuth tokens or runs a raw-model proxy.
- **UIA-First, Focus-Safe Execution:** Inspects and acts on Windows apps in the background via UI Automation (`windows`, `look`, `act`) with fast local key bursts (`key_burst`, `repeat_until`) so your cursor, keyboard, and active window stay undisturbed whenever possible.
- **Skydive Floating Orb & BiDi Arabic/English Pill:** Minimal `54x54` floating orb with animated thinking dots, expandable command modal, step chips, live thought preview, prompt history (`Up`/`Down`), one-click copy (`📋`), and instant `0`-token local slash commands.
- **Native Click-Through Intent Overlay:** Transparent, no-activate, capture-excluded (`WDA_EXCLUDEFROMCAPTURE`) Win32/WPF overlay displaying ghost cursor, target highlight, and live action badge.
- **Skydive On-Screen Writing & Free Ghost Mouse (`screen_write`, `screen_clear`, `pilot_cursor`):** The Pilot can type directly on your screen with live typewriter animation, custom font colors, background colors, font sizes, pill/card layouts, and Arabic/English RTL — and visibly glide, point, or circle with its independent glowing ghost cursor anywhere on screen without touching your real mouse.
- **Per-Session Auto-Allow (`⚡` / `/auto`):** Optionally skip interactive permission prompts for the active session (one click in the Pill, Tray, `/auto`, or `Session` on any approval banner). Never persisted across restarts, automatically blocked in Sensitive Session, preserves all hard security blocks (password managers, shells, blocked tools), and resets instantly on `+ New` or `Ctrl+Alt+F12` Emergency Stop.
- **Protocol-Level Safety Firewall:** Enforces a strict 12-tool MCP allowlist, SHA-256 pins `NexusWindows.exe`, blocks shells/interpreters and dangerous URIs, hard-blocks password managers/UAC/banking windows, enforces English + Arabic irreversible-action confirmations, and exposes a hardware-fast `Ctrl+Alt+F12` Emergency Stop.
- **Sensitive Session (Scoped Privacy Mode):** Lock the assistant to a single user-selected window/rectangle with protocol-level filtering, RAM-only Arabic/English regex redaction (`[PHONE_1]`, `[EMAIL_1]`, custom terms), zero disk audit content, and automatic `agy` conversation deletion on exit.
- **Local Bilingual Push-to-Talk Voice:** Captures 16 kHz PCM into RAM only (`winmm.dll`) and transcribes locally via `Whisper.net` (Vulkan GPU or CPU) supporting Egyptian Arabic + English code-switching.
- **Live Gemini Quota, Model Analytics & Per-App Memory:** Track 5-hour / weekly Gemini usage deltas per task, compare model speed vs. quota efficiency, and persist verified workflows locally per app.

---

## Prerequisites

- **OS:** Windows 10 (19041+) or Windows 11 x64
- **SDK:** [.NET 9 SDK](https://dotnet.microsoft.com/download/dotnet/9.0)
- **Brain:** [Google Antigravity CLI](https://antigravity.google) (`agy.exe`) installed and signed in (`%USERPROFILE%\.gemini\bin\agy.exe`, on `PATH`, or via `AGY_PATH`)
- **Voice (Optional):** Microphone + Vulkan-capable GPU or CPU (downloads ~181 MB `ggml-small-q5_1.bin` locally)

---

## Quick Start

1. **Clone the repository:**
   ```powershell
   git clone <your-repo-url>
   cd antigravity-desktop-pilot
   ```

2. **Fetch pinned runtime binaries (SHA-256 verified), build, and run unit tests:**
   ```powershell
   # Full setup (includes local Whisper voice model)
   .\scripts\setup.ps1

   # Or skip the ~181 MB voice model download
   .\scripts\setup.ps1 -SkipVoice
   ```

3. **Run environment diagnostics:**
   ```powershell
   .\src\DesktopPilot.App\bin\Release\net9.0-windows10.0.19041.0\DesktopPilot.App.exe --doctor | Out-Host
   ```

4. **Run the isolated end-to-end smoke test (self-contained, auto-closing target window):**
   ```powershell
   .\src\DesktopPilot.App\bin\Release\net9.0-windows10.0.19041.0\DesktopPilot.App.exe --smoke-test | Out-Host
   ```

5. **Launch Desktop Pilot:**
   ```powershell
   .\src\DesktopPilot.App\bin\Release\net9.0-windows10.0.19041.0\DesktopPilot.App.exe
   ```

---

## Controls, Hotkeys & Slash Commands

### Global Hotkeys
| Shortcut | Action |
| :--- | :--- |
| `Ctrl+Shift+Space` | Toggle floating Pill modal (with automatic conflict fallback chain) |
| `Alt+Shift+Space` | Push-to-Talk local voice toggle (press to listen, press again to send) |
| `Ctrl+Alt+F12` | **Emergency Stop** — halts bridge, revokes leases, cancels ACP, ends Sensitive Session |
| `Up` / `Down` | Cycle prompt history inside the input box (disabled during Sensitive Session) |
| `Enter` / `Escape` | Approve / Deny standard confirmation banner |

### Instant Local Slash Commands (`0` tokens, `0` ms)
| Command | Alias | Action |
| :--- | :--- | :--- |
| `/help` | `/?` | Show slash commands and active hotkeys |
| `/new` | `/reset` | Start a fresh ACP session (safely ends Sensitive Session & resets Auto-Allow) |
| `/auto` | `/autoallow` | Toggle Session Auto-Allow (skip prompts for this session; E-Stop resets) |
| `/sensitive` | `/privacy` | Start or end Sensitive Session (scoped privacy mode) |
| `/quota` | `/usage` | Toggle live Gemini Quota & Model Analytics panel |
| `/memory` | `/mem` | Open Per-App Memory Viewer |
| `/visual` | — | Toggle Guarded Visual Fallback (`ON` / `OFF`) |
| `/focus` | — | Toggle Bring Launched Apps to Front (`ON` / `OFF`) |
| `/clear` | `/cls` | Clear Pill output, step chips, on-screen text, and ghost cursor |

---

## Sensitive Session & Honest Privacy Limits

Sensitive Session (`🔒` or `/sensitive`) restricts the assistant at the **protocol layer** (`McpBridgeServer`) to a single user-picked window or screen rectangle:
- Blocks `launch`, `memory_save`, `key_burst`, `repeat_until`, images (by default), escape hotkeys (`Alt+Tab`, `Ctrl+L`, `Ctrl+T/W/N`, `Win+*`, `F6`), and non-pilot ACP tools.
- Redacts Egyptian/international phone numbers (including Arabic-Indic digits), emails, URLs, card numbers, and custom RAM-only terms into deterministic placeholders (`[PHONE_1]`, `[TERM_1]`).
- Keeps detailed traces in a RAM ring buffer wiped on exit and cleans up the isolated `agy` conversation via `agy conversations clean`.

> **Important Notice:** Text remaining inside your approved region (after local redaction) is still transmitted to the cloud model through `agy`. Sensitive Session reduces accidental leakage of surrounding apps/chats/PII, and is not a defense against a compromised OS or malicious local process.

---

## CLI Flags & Environment Variables

- `--doctor`: Verifies `.NET`, `agy.exe` sign-in, pinned `NexusWindows.exe` SHA-256, Whisper model, and microphones.
- `--smoke-test`: Executes an isolated UIA-only read-back smoke test against an auto-closing, focus-safe target window (`ORPHANS=0`).
- `--voice-bench [audioDir]`: Benchmarks local Whisper transcription across `cmd1.wav`..`cmd5.wav` (or set `PILOT_VOICE_BENCH_DIR`).
- `AGY_PATH`: Optional explicit path to `agy.exe` if not at `%USERPROFILE%\.gemini\bin\agy.exe` or on `PATH`.

---

## Architecture & Clean Rollback

See [docs/ARCHITECTURE_AND_GUIDE.md](docs/ARCHITECTURE_AND_GUIDE.md) for the full architecture diagram, process topology, tool firewall details, and harness specification.

**Zero System Pollution:** Desktop Pilot never modifies `~/.gemini/config/mcp_config.json`, `PATH`, Windows Registry startup entries, scheduled tasks, or browser extensions. To uninstall completely, close the app and delete this repository folder plus `%LOCALAPPDATA%\AntigravityDesktopPilot\`.

---

## Contributing

Contributions, bug reports, and PRs are welcome! Please read [CONTRIBUTING.md](CONTRIBUTING.md) before opening a pull request.

## License

Released under the [MIT License](LICENSE).
