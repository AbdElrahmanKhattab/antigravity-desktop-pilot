using DesktopPilot.Core.Commands;
using DesktopPilot.Core.Settings;
using DesktopPilot.Core.Ui;
using Xunit;

namespace DesktopPilot.Tests;

public sealed class HudPhase3Tests
{
    [Fact]
    public void OrbStateMapper_Respects_Priority_And_Sensitive_Purple_Override()
    {
        var now = new DateTimeOffset(2026, 12, 28, 12, 0, 10, TimeSpan.Zero);

        // Error wins over everything
        var err = OrbStateMapper.Resolve(HudPhase.Thinking, activeToolCount: 2, isSensitive: false, now,
            lastErrorUtc: now.AddMilliseconds(-500), lastWakeUtc: now.AddMilliseconds(-100));
        Assert.Equal(HudOrbState.Error, err);

        // Wake beats thinking
        var wake = OrbStateMapper.Resolve(HudPhase.Thinking, activeToolCount: 1, isSensitive: false, now,
            lastWakeUtc: now.AddMilliseconds(-200));
        Assert.Equal(HudOrbState.Wake, wake);

        // Active tool during thinking -> Tool state
        var tool = OrbStateMapper.Resolve(HudPhase.Thinking, activeToolCount: 1, isSensitive: false, now);
        Assert.Equal(HudOrbState.Tool, tool);

        // Done hold window -> Success
        var done = OrbStateMapper.Resolve(HudPhase.Idle, activeToolCount: 0, isSensitive: false, now,
            lastDoneUtc: now.AddMilliseconds(-800));
        Assert.Equal(HudOrbState.Success, done);

        // Sensitive Session overrides accent to Antigravity Sensitive Purple (#A855F7)
        var sensSnap = OrbStateMapper.BuildSnapshot(HudOrbState.Idle, isSensitive: true, userAccentHex: "#38BDF8");
        Assert.Equal("#A855F7", sensSnap.AccentHex);
        Assert.Equal("SENSITIVE STANDBY", sensSnap.StatusLabel);

        // Default idle uses Antigravity Sky Cyan (#38BDF8)
        var idleSnap = OrbStateMapper.BuildSnapshot(HudOrbState.Idle, isSensitive: false);
        Assert.Equal("#38BDF8", idleSnap.AccentHex);
    }

    [Fact]
    public void OrbParamSmoother_Eases_Smoothly_Toward_Target_Row()
    {
        var smoother = new OrbParamSmoother(tauSeconds: 0.32);
        float startMorph = smoother.Current[0];
        Assert.Equal(0f, startMorph);

        // Step once (16ms): should move smoothly without snapping to 1.0
        var afterOne = smoother.Step(HudOrbState.Hard, 0.016);
        Assert.InRange(afterOne[0], 0.01f, 0.20f);

        // After ~3 seconds of 16ms steps, should converge close to Hard morph (1.0)
        for (int i = 0; i < 200; i++)
            smoother.Step(HudOrbState.Hard, 0.016);

        Assert.InRange(smoother.Current[0], 0.98f, 1.01f);
        Assert.False(float.IsNaN(smoother.Current[0]));
    }

    [Fact]
    public void AdhdPromptFormatter_Applies_Only_When_Enabled()
    {
        const string raw = "Help me organize my desktop";
        Assert.Equal(raw, AdhdPromptFormatter.Apply(raw, adhdModeEnabled: false));

        var decorated = AdhdPromptFormatter.Apply(raw, adhdModeEnabled: true);
        Assert.StartsWith("[ADHD_MODE:", decorated);
        Assert.EndsWith(raw, decorated);
        // Idempotent if called twice
        Assert.Equal(decorated, AdhdPromptFormatter.Apply(decorated, adhdModeEnabled: true));
    }

    [Fact]
    public void HudSessionFeed_Honors_SensitiveMode_UntrustedTagging_And_Wipe()
    {
        var feed = new HudSessionFeed(maxItems: 20);
        Assert.True(feed.AllowCopy);

        feed.AddTranscript("YOU", "Search docs");
        feed.AddAction("look", "Found 12 links", untrustedData: true);
        Assert.Single(feed.GetTranscript());
        Assert.Contains("UNTRUSTED DATA", feed.GetActions()[0].Summary);

        // Entering Sensitive Mode disables copy and redacts action summaries
        feed.SetSensitiveMode(true);
        Assert.False(feed.AllowCopy);
        feed.AddAction("act", "typed secret password");
        Assert.Contains("[Redacted in Sensitive Session]", feed.GetActions()[0].Summary);
        Assert.DoesNotContain("secret", feed.GetActions()[0].Summary);

        // Ending Sensitive Mode wipes all RAM entries
        feed.SetSensitiveMode(false);
        Assert.True(feed.AllowCopy);
        Assert.Empty(feed.GetTranscript());
        Assert.Empty(feed.GetActions());
    }

    [Fact]
    public void HudSessionFeed_Tracks_LiveThought_And_VoiceTranscript_With_SensitiveRedaction()
    {
        var feed = new HudSessionFeed();
        feed.SetLiveThought("Opening Brave and searching for 2048 game");
        feed.SetLiveVoiceTranscript("Open Brave and search 2048");

        Assert.Equal("Opening Brave and searching for 2048 game", feed.LiveThought);
        Assert.Equal("Open Brave and search 2048", feed.LiveVoiceTranscript);

        feed.SetSensitiveMode(true);
        Assert.Equal("", feed.LiveThought);
        Assert.Equal("", feed.LiveVoiceTranscript);

        feed.SetLiveThought("Reading bank balance");
        feed.SetLiveVoiceTranscript("My pin is 1234");
        Assert.Equal("[Scoped thinking…]", feed.LiveThought);
        Assert.Equal("[Voice input redacted]", feed.LiveVoiceTranscript);

        feed.Clear();
        Assert.Equal("", feed.LiveThought);
        Assert.Equal("", feed.LiveVoiceTranscript);
    }

    [Fact]
    public void SlashCommandRouter_And_Preferences_Support_Hud_And_AdhdMode()
    {
        Assert.Equal(SlashCommandKind.ToggleHud, SlashCommandRouter.TryParse("/hud"));
        Assert.Equal(SlashCommandKind.ToggleHud, SlashCommandRouter.TryParse("/orb"));

        var tempFile = Path.Combine(Path.GetTempPath(), $"dp-prefs-p3-{Guid.NewGuid():N}.json");
        var store = new UserPreferencesStore(tempFile);
        store.Save(new UserPreferences { AdhdModeEnabled = true, HudAccentHex = "#818CF8" });

        var loaded = store.Load();
        Assert.True(loaded.AdhdModeEnabled);
        Assert.Equal("#818CF8", loaded.HudAccentHex);

        if (File.Exists(tempFile)) File.Delete(tempFile);
    }
}
