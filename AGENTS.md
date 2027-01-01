# AGENTS.md — AI Agent Guide for Antigravity Desktop Pilot

Welcome, AI coding agent. Read this file **before** explaining the project, planning changes, writing code, or opening a pull request in this repository.

---

## 1. What This Project Is

**Antigravity Desktop Pilot** is a Windows-native (`.NET 9` WPF), UIA-first AI desktop companion powered by **Google Antigravity (`agy acp`)**, **NexusWindows v3.20.14** (SHA-256 pinned background desktop engine), and optional local **Whisper.net (Vulkan/CPU)** Push-to-Talk voice — with **zero external API keys**.

**Key docs to read when relevant:**
- Overview, user setup & controls: [`README.md`](README.md)
- Full architecture, Mermaid topology & 12-tool MCP spec: [`docs/ARCHITECTURE_AND_GUIDE.md`](docs/ARCHITECTURE_AND_GUIDE.md)
- Contribution guide & checklist: [`CONTRIBUTING.md`](CONTRIBUTING.md)
- Pinned third-party runtime checksums: [`vendor/README.md`](vendor/README.md)

---

## 2. Mandatory Workflow — Explain This to the Developer

Whenever a developer asks you to summarize the project, explain how to contribute, fix a bug, or add a feature, **explicitly walk them through and follow this workflow** (do NOT skip straight to coding or opening an unplanned PR):

1. **Open a GitHub Issue First:**
   - Before writing code, check existing Issues and open a new one using the matching template:
     - Bug: [`.github/ISSUE_TEMPLATE/bug_report.md`](.github/ISSUE_TEMPLATE/bug_report.md)
     - Feature: [`.github/ISSUE_TEMPLATE/feature_request.md`](.github/ISSUE_TEMPLATE/feature_request.md)
   - Clearly describe the problem/use case, reproduction steps or proposed design, and **how it behaves with Sensitive Session and SafetyPolicy**.
   - Get the Issue **aligned and assigned** so two teammates never edit the same area at once.
2. **Create a Topic Branch (Never Push Directly to `main`):**
   - **Collaborators (team members with Write access):** branch directly off updated `main` in this repository.
   - **External contributors:** fork the repository first, then create a branch in your fork.
   - Branch naming: `feat/<short-name>`, `fix/<short-name>`, `docs/<short-name>`, or `chore/<short-name>`.
   ```powershell
   git checkout main
   git pull origin main
   git checkout -b feat/short-description
   ```
3. **Bootstrap Local Binaries (First Time Only):**
   ```powershell
   .\scripts\setup.ps1              # or -SkipVoice to skip ~181 MB Whisper download
   ```
4. **Implement Minimal, Focused Changes + Tests:**
   - Keep each PR scoped to **one** Issue.
   - Add or update xUnit tests in `tests/DesktopPilot.Tests/` for every behavioral change or bug fix.
   - Keep `README.md`, `docs/ARCHITECTURE_AND_GUIDE.md`, and `vendor/README.md` in sync if you change tools, slash commands, CLI flags, installer options, or pinned hashes.
5. **Run Local Verification Before Pushing:**
   ```powershell
   dotnet build DesktopPilot.sln -c Release --nologo /warnaserror
   dotnet test DesktopPilot.sln -c Release --no-build --nologo
   .\src\DesktopPilot.App\bin\Release\net9.0-windows10.0.19041.0\DesktopPilot.App.exe --doctor | Out-Host
   ```
   - If your change touches MCP, ACP, UI, Overlay, Focus, Privacy, or Voice, also run the isolated end-to-end smoke test:
     ```powershell
     .\src\DesktopPilot.App\bin\Release\net9.0-windows10.0.19041.0\DesktopPilot.App.exe --smoke-test | Out-Host
     ```
6. **Open a Pull Request Targeting `main`:**
   - Fill out [`.github/PULL_REQUEST_TEMPLATE.md`](.github/PULL_REQUEST_TEMPLATE.md) and link the Issue (e.g., `Fixes #12`).
   - **CI Gate (`build-and-test`):** GitHub Actions runs automatically on `windows-latest` (binary/secret hygiene check → Release build with `/warnaserror` → full xUnit test suite).
   - **Only after CI passes 100%**, the PR proceeds to the repository owner / Code Owner (`@AbdElrahmanKhattab`) for manual review and approval before merging. If CI fails, fix the failure on the same branch first.

> **Releases:** Do not manually upload installers or commit `dist/`. Maintainers publish releases by pushing a `v*` tag (e.g., `v1.1.0`), which triggers `.github/workflows/release.yml` automatically.

---

## 3. Repository Map (Where Everything Lives)

| Path | Responsibility |
| :--- | :--- |
| `src/DesktopPilot.Core/` | Core engine (`net9.0`): `Acp/` (`agy acp` + quota/analytics), `Mcp/` (`McpBridgeServer`, `NexusEngineHost`, overlay models), `Safety/` (`SafetyPolicy`), `Privacy/` (`SensitiveScope`, `RedactionEngine`), `Memory/` (`AppMemoryStore`, version detector), `Commands/` (`SlashCommandRouter`), `Settings/` (`UserPreferences`, `StartupShortcutManager`), `Updates/` (`SemVer`, `GitHubReleaseUpdateCheckService`, `UpdateNotificationPolicy`), `Voice/`, `Audit/`. |
| `src/DesktopPilot.Bridge/` | Lightweight stdio-to-TCP MCP relay (`net9.0`) spawned transiently per ACP session. |
| `src/DesktopPilot.App/` | Windows WPF UI shell (`net9.0-windows10.0.19041.0`): `PillWindow`, `OverlayWindow` (Skydive banner & ghost cursor), `TrayController`, `ToastNotifier`, `MemoryViewerWindow`, `SensitiveSetupWindow`, `RegionPickerOverlay`, `Native/` helpers, CLI flags (`--doctor`, `--smoke-test`, `--voice-bench`). |
| `src/DesktopPilot.Installer/` | Branded single-file Windows x64 Setup Wizard (`AntigravityDesktopPilot-Setup.exe`) embedding the self-contained payload ZIP. |
| `tests/DesktopPilot.Tests/` | xUnit test suite covering safety, bridge, privacy/redaction, overlay/auto-allow, commands, portability, preferences, quota, memory, and audit logs. |
| `scripts/` | `setup.ps1` (dev bootstrap), `Install-DesktopPilot.ps1` (portable ZIP install/uninstall), `pack-release.ps1` (ZIP + single-file Setup `.exe` packager). |
| `assets/` | Official brand banner, social preview, squircle PNG, and Windows-compatible multi-size `.ico`. |

---

## 4. Non-Negotiable Engineering & Safety Invariants

Never break or weaken these rules — PRs violating them will be rejected:

1. **Protocol-Layer Enforcement Only:** Enforce allowlists, Sensitive Session scoping, redaction, confirmation gates, and loop guards in C# (`SafetyPolicy`, `McpBridgeServer`, `SensitiveSessionState`, `RedactionEngine`) — **never** rely on prompt wording alone.
2. **Zero External API Keys / No Auth Scraping:** Use only the official isolated `agy.exe acp --process-per-session --include-default-customizations=false` interface (optionally with `--agent desktop-pilot` backed by a fixed agent definition stored strictly inside `%LOCALAPPDATA%\AntigravityDesktopPilot\acp-workspace\.agents\agents\desktop-pilot.md`, never under `~/.gemini`). Never extract OAuth tokens or build a raw-model proxy.
3. **Preserve Hard Blocks Always:** Shells/interpreters (`cmd`, `powershell`, `pwsh`, `python`, `node`, `regedit`, `wscript`, `mshta`, `bash`, `wsl`), unsafe URIs (`file:`, `javascript:`, `data:`), password managers/UAC/banking windows, and blocked Nexus tools (`notifications`, `clipboard`, `logs`, `screenshot`) must remain hard-blocked — even when **Session Auto-Allow** is ON.
4. **Session Auto-Allow Is Ephemeral:** Never persist `SessionAutoAllow` to disk; disallow it while **Sensitive Session** is active; always reset it on `/new`, `Ctrl+Alt+F12` Emergency Stop, Sensitive Session entry, and Exit.
5. **Sensitive Session & Voice Privacy:** Any feature touching output, clipboard copy, prompt history, toasts, analytics, app memory, or disk logs must check `SensitiveSessionState.IsActive`. Voice capture (`WinMmAudioRecorder`) stays RAM-only (no `.wav` files on disk). Keep `AuditLogger` redaction intact.
6. **Non-Intrusive Overlay:** Keep `OverlayWindow` click-through (`WS_EX_TRANSPARENT`), no-activate (`WS_EX_NOACTIVATE`), and capture-excluded (`WDA_EXCLUDEFROMCAPTURE`). `pilot_cursor` must never hijack the user's real hardware mouse.
7. **Pinned Binaries & Zero Global Pollution:** Keep SHA-256 verification enabled (`SafetyPolicy.ExpectedNexusSha256`, `scripts/*.ps1`, `InstallerEngine.cs`). Never modify `~/.gemini/config/mcp_config.json`, system `PATH`, Windows Registry startup keys, scheduled tasks, background services, or browser extensions. **Narrowly scoped Startup exception:** creating or removing a single per-user shortcut at `%APPDATA%\Microsoft\Windows\Start Menu\Programs\Startup\Antigravity Desktop Pilot.lnk` is permitted **only** when the user explicitly opts in via the Setup Wizard checkbox or the System Tray **Start with Windows** toggle, and must be removed cleanly on opt-out or uninstall. Note that `NexusWindows-win-x64.zip` stores the real engine at `engine\NexusWindows.exe`.
8. **Hygiene & Clean Build:** Zero hardcoded personal paths (`C:\Users\<name>\...`), secrets, tokens, `.env`, `.jsonl`, `.log`, binaries (`.exe`, `.bin`, `.dll`, `.zip`), `bin/`, `obj/`, or `dist/` committed to Git. Keep `dotnet build -c Release /warnaserror` at `0 Warning(s), 0 Error(s)`.

---

## 5. How to Help a Developer Who Just Cloned This Repo

When a developer says *"explain this project"* or *"I want to add X / fix Y"*, give them:
1. A crisp summary of the architecture (`.App` → `agy acp` → `.Bridge` → `McpBridgeServer` → `NexusWindows`),
2. The exact **Issue → Branch → Build/Test → PR → CI → `@AbdElrahmanKhattab` Review** steps from Section 2, and
3. The relevant files from Section 3 plus any invariants from Section 4 that apply to their task.
