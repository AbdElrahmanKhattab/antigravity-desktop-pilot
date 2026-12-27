# Contributing to Antigravity Desktop Pilot

Thanks for helping improve Antigravity Desktop Pilot! Follow this guide so pull requests stay fast to review, safe by design, and green in CI.

## Development Workflow

1. **Fork & clone** the repository.
2. **Create a topic branch** from `main` (e.g., `git checkout -b feat/my-improvement` or `fix/focus-edge-case`).
3. **Bootstrap local binaries & verify your environment:**
   ```powershell
   .\scripts\setup.ps1
   .\src\DesktopPilot.App\bin\Release\net9.0-windows10.0.19041.0\DesktopPilot.App.exe --doctor | Out-Host
   ```
4. **Build and test locally** before pushing:
   ```powershell
   dotnet build DesktopPilot.sln -c Release --nologo
   dotnet test DesktopPilot.sln -c Release --no-build --nologo
   ```
5. **For desktop/MCP/UI changes**, also run the isolated end-to-end smoke test:
   ```powershell
   .\src\DesktopPilot.App\bin\Release\net9.0-windows10.0.19041.0\DesktopPilot.App.exe --smoke-test | Out-Host
   ```
6. **Open a Pull Request** against `main` using the PR template.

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
