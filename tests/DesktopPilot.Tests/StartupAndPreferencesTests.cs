using System.Text.Json.Nodes;
using DesktopPilot.Core.Settings;
using Xunit;

namespace DesktopPilot.Tests;

public sealed class StartupAndPreferencesTests : IDisposable
{
    private readonly string _tempRoot;

    public StartupAndPreferencesTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"desktop-pilot-startup-tests-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempRoot);
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_tempRoot)) Directory.Delete(_tempRoot, recursive: true); } catch { }
    }

    [Fact]
    public void UserPreferences_EnableAutoUpdateCheck_DefaultsToTrueAndPersistsBothStates()
    {
        var settingsPath = Path.Combine(_tempRoot, "settings.json");
        var store = new UserPreferencesStore(settingsPath);

        var initial = store.Load();
        Assert.True(initial.EnableAutoUpdateCheck);

        store.Save(initial with { EnableAutoUpdateCheck = false, SelectedModel = "gemini-4-neon-medium" });
        var disabled = store.Load();
        Assert.False(disabled.EnableAutoUpdateCheck);
        Assert.Equal("gemini-4-neon-medium", disabled.SelectedModel);

        store.Save(disabled with { EnableAutoUpdateCheck = true });
        var reenabled = store.Load();
        Assert.True(reenabled.EnableAutoUpdateCheck);
    }

    [Fact]
    public void UserPreferences_LegacyFileWithoutNewProperty_LoadsDefaultAndPreservesExistingSettings()
    {
        var settingsPath = Path.Combine(_tempRoot, "legacy-settings.json");
        File.WriteAllText(settingsPath, """
        {
          "SelectedModel": "gemini-4-neon-high",
          "VisualFallbackEnabled": false,
          "EnableWindowsToasts": false,
          "OrbLeft": 120.5,
          "OrbTop": 44.0
        }
        """);

        var store = new UserPreferencesStore(settingsPath);
        var loaded = store.Load();

        Assert.True(loaded.EnableAutoUpdateCheck);
        Assert.Equal("gemini-4-neon-high", loaded.SelectedModel);
        Assert.False(loaded.VisualFallbackEnabled);
        Assert.False(loaded.EnableWindowsToasts);
        Assert.Equal(120.5, loaded.OrbLeft);
        Assert.Equal(44.0, loaded.OrbTop);
    }

    [Fact]
    public void UserPreferences_MergeEnableAutoUpdateCheck_PreservesUnrelatedAndUnknownProperties()
    {
        var settingsPath = Path.Combine(_tempRoot, "merge-settings.json");
        File.WriteAllText(settingsPath, """
        {
          "SelectedModel": "gemini-4-neon-high",
          "EnableWindowsToasts": false,
          "CustomFutureFlag": "keep-me"
        }
        """);

        var store = new UserPreferencesStore(settingsPath);
        store.MergeEnableAutoUpdateCheck(false);

        var loaded = store.Load();
        Assert.False(loaded.EnableAutoUpdateCheck);
        Assert.Equal("gemini-4-neon-high", loaded.SelectedModel);
        Assert.False(loaded.EnableWindowsToasts);

        var raw = JsonNode.Parse(File.ReadAllText(settingsPath))!.AsObject();
        Assert.Equal("keep-me", raw["CustomFutureFlag"]?.GetValue<string>());
    }

    [Fact]
    public void StartupShortcutManager_OptInCreatesShortcut_AndOptOutRemovesOnlyAppShortcut()
    {
        var startupDir = Path.Combine(_tempRoot, "Startup");
        Directory.CreateDirectory(startupDir);

        var unrelatedShortcut = Path.Combine(startupDir, "OtherApp.lnk");
        File.WriteAllText(unrelatedShortcut, "unrelated");

        var fakeExe = Path.Combine(_tempRoot, "DesktopPilot.App.exe");
        File.WriteAllText(fakeExe, "fake-exe");

        string? writtenTarget = null;
        string? writtenWorkDir = null;
        var manager = new StartupShortcutManager(startupDir, (lnkPath, target, workDir, _, _) =>
        {
            writtenTarget = target;
            writtenWorkDir = workDir;
            File.WriteAllText(lnkPath, $"TARGET={target}");
        });

        Assert.False(manager.IsEnabled());

        var enableResult = manager.Enable(fakeExe, _tempRoot);
        Assert.True(enableResult.Success);
        Assert.True(manager.IsEnabled());
        Assert.Equal(Path.GetFullPath(fakeExe), writtenTarget);
        Assert.Equal(Path.GetFullPath(_tempRoot), writtenWorkDir);

        // Upgrade / opt-out / uninstall removes only our shortcut and leaves unrelated shortcuts untouched.
        var disableResult = manager.Disable();
        Assert.True(disableResult.Success);
        Assert.False(manager.IsEnabled());
        Assert.True(File.Exists(unrelatedShortcut));

        // Idempotent second disable succeeds cleanly.
        var secondDisable = manager.Disable();
        Assert.True(secondDisable.Success);
    }

    [Fact]
    public void StartupShortcutManager_MissingTargetExe_FailsGracefullyWithoutCreatingShortcut()
    {
        var startupDir = Path.Combine(_tempRoot, "StartupMissingExe");
        var missingExe = Path.Combine(_tempRoot, "DoesNotExist.exe");
        var manager = new StartupShortcutManager(startupDir, (lnk, _, _, _, _) => File.WriteAllText(lnk, "should-not-happen"));

        var result = manager.Enable(missingExe, _tempRoot);

        Assert.False(result.Success);
        Assert.False(manager.IsEnabled());
        Assert.NotNull(result.Error);
    }

    [Fact]
    public void StartupShortcutManager_WriterException_FailsGracefully()
    {
        var startupDir = Path.Combine(_tempRoot, "StartupThrow");
        var fakeExe = Path.Combine(_tempRoot, "DesktopPilot.App.exe");
        File.WriteAllText(fakeExe, "fake-exe");

        var manager = new StartupShortcutManager(startupDir, (_, _, _, _, _) => throw new IOException("Access denied"));

        var result = manager.Enable(fakeExe, _tempRoot);

        Assert.False(result.Success);
        Assert.Contains("Access denied", result.Error);
    }
}
