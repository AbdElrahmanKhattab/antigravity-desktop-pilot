# Contributing to Antigravity Desktop Pilot

Thanks for helping improve Antigravity Desktop Pilot! Follow this guide so pull requests stay fast to review, safe by design, and green in CI.

## Development Workflow

> **Using an AI coding agent?** See [`AGENTS.md`](AGENTS.md) for the exact workflow and engineering invariants AI assistants should follow in this repository.

1. **Open a GitHub Issue first:** Use the [Bug Report](.github/ISSUE_TEMPLATE/bug_report.md) or [Feature Request](.github/ISSUE_TEMPLATE/feature_request.md) template, describe the change (including Sensitive Session / safety impact), and get it assigned before writing code.
2. **Create a branch from `main`:**
   - **Team Collaborators (Write access):** work on a topic branch directly in this repository (`feat/<short-name>`, `fix/<short-name>`, `docs/<short-name>`).
   - **External Contributors:** fork this repository first, then create your topic branch in your fork.
3. **Bootstrap local binaries & verify your environment:**
   ```powershell
   .\scripts\setup.ps1
   .\src\DesktopPilot.App\bin\Release\net9.0-windows10.0.19041.0\DesktopPilot.App.exe --doctor | Out-Host
   ```
4. **Build and test locally** before pushing:
   ```powershell
   dotnet build DesktopPilot.sln -c Release --nologo /warnaserror
   dotnet test DesktopPilot.sln -c Release --no-build --nologo
   ```
5. **For desktop/MCP/UI/Overlay changes**, also run the isolated end-to-end smoke test:
   ```powershell
   .\src\DesktopPilot.App\bin\Release\net9.0-windows10.0.19041.0\DesktopPilot.App.exe --smoke-test | Out-Host
   ```
6. **Open a Pull Request** against `main` using the PR template and link the Issue (e.g., `Fixes #12`).
7. **Wait for CI & Code Owner review:** `CI / build-and-test` must pass 100% on `windows-latest` before the PR moves to `@AbdElrahmanKhattab` for review and merge approval.

## Engineering & Security Invariants

Every PR must preserve these core rules:

1. **Protocol-Layer Enforcement Only:** Safety boundaries (`SafetyPolicy`, `McpBridgeServer`, `SensitiveSessionState`, `RedactionEngine`) must be enforced in C# at the MCP/ACP bridge — never relied upon via prompt wording alone.
2. **Zero Hardcoded User Paths or Secrets:** Never commit personal paths (e.g., `C:\Users\<username>\...`), conversation IDs, API keys, tokens, or `.jsonl` logs. Always resolve paths via environment variables (`AGY_PATH`, `Environment.SpecialFolder`, `AppContext.BaseDirectory`).
3. **No Committed Binaries:** Keep `vendor/nexus-windows/*` and `vendor/whisper-models/*` out of Git. If updating a pinned runtime dependency, update both `SafetyPolicy.ExpectedNexusSha256` and `scripts/setup.ps1` + `vendor/README.md` with verified SHA-256 checksums.
4. **Zero Global Machine Mutation:** Do not write to `~/.gemini/config/mcp_config.json`, system `PATH`, Windows Registry startup keys, scheduled tasks, or browser extensions.
5. **Sensitive Session Privacy:** Features touching output, toasts, history, analytics, or disk persistence must check `SensitiveSessionState.IsActive` so Sensitive Session data never hits disk or Windows Action Center.
6. **Clean Build & Tests:** `dotnet build -c Release` must produce `0 Warning(s), 0 Error(s)`, and new behavior must include xUnit coverage in `tests/DesktopPilot.Tests/`.

## Pull Request Review Process

- CI runs automatically on Windows (`windows-latest`) for every PR (`dotnet build` + `dotnet test` + binary hygiene check).
- Keep PRs focused on one feature or fix with clear reproduction/verification steps so maintainers can test and merge cleanly.
