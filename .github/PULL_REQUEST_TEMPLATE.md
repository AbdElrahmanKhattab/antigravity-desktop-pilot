## Summary
<!-- Briefly describe what this PR changes and why. -->

## Type of Change
- [ ] Bug fix
- [ ] New feature
- [ ] Performance / latency optimization
- [ ] Safety / privacy hardening
- [ ] Documentation / tooling

## Verification Performed
- [ ] `dotnet build DesktopPilot.sln -c Release --nologo` (`0 Warning(s), 0 Error(s)`)
- [ ] `dotnet test DesktopPilot.sln -c Release --no-build --nologo` (all tests pass)
- [ ] `DesktopPilot.App.exe --doctor | Out-Host`
- [ ] `DesktopPilot.App.exe --smoke-test | Out-Host` *(required for MCP/ACP/UI changes)*

## Safety & Hygiene Checklist
- [ ] Safety rules are enforced at the protocol/code layer, not via prompt text alone.
- [ ] Sensitive Session behavior verified (no disk/toast/history leakage when active).
- [ ] No hardcoded local paths (`C:\Users\...`), secrets, tokens, or large binaries committed.
- [ ] Zero changes to `~/.gemini/config/mcp_config.json`, `PATH`, or Windows Registry.
