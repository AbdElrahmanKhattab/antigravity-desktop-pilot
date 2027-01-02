using System.Text.Json.Nodes;
using DesktopPilot.Core.Audit;
using DesktopPilot.Core.Mcp;
using DesktopPilot.Core.Privacy;
using DesktopPilot.Core.Safety;
using DesktopPilot.Core.Voice;
using Xunit;

namespace DesktopPilot.Tests;

public sealed class LiveSteeringAndDetourTests
{
    private static byte[] MakePcm(short amplitude, int ms)
    {
        int samples = (WinMmAudioRecorder.SampleRate * ms) / 1000;
        var buf = new byte[samples * 2];
        for (int i = 0; i < samples; i++)
        {
            short v = (i % 2 == 0) ? amplitude : (short)-amplitude;
            buf[i * 2] = (byte)(v & 0xFF);
            buf[i * 2 + 1] = (byte)((v >> 8) & 0xFF);
        }
        return buf;
    }

    [Fact]
    public void HandsFree_EchoGuard_Blocks_Speaker_Feedback_And_Enforces_350ms_Tail_While_Supporting_Headphones_BargeIn()
    {
        var engine = new HandsFreeVoiceEngine(preBufferMs: 200, silenceEndMs: 300, minSpeechMs: 100)
        {
            AllowVoiceBargeInWhileSpeaking = false,
            EchoTailCooldownMs = 350
        };
        engine.StartListening();

        var t = new DateTimeOffset(2027, 1, 2, 1, 0, 0, TimeSpan.Zero);
        // Establish low room noise floor
        engine.ProcessPcmChunk(MakePcm(80, 100), t);

        // Pilot starts speaking over speakers -> loud sound MUST NOT trigger barge-in or capture
        engine.SetPilotSpeaking(true, t);
        var r1 = engine.ProcessPcmChunk(MakePcm(4500, 100), t.AddMilliseconds(50));
        var r2 = engine.ProcessPcmChunk(MakePcm(4500, 100), t.AddMilliseconds(150));
        Assert.False(r1.BargeInTriggered);
        Assert.False(r2.BargeInTriggered);
        Assert.Equal(HandsFreeState.Listening, engine.State);

        // Pilot stops speaking -> within 350ms echo tail, residual echo is still ignored
        engine.SetPilotSpeaking(false, t.AddMilliseconds(200));
        var rTail = engine.ProcessPcmChunk(MakePcm(4000, 100), t.AddMilliseconds(400)); // +200ms < 350ms
        Assert.Equal(HandsFreeState.Listening, engine.State);
        Assert.False(rTail.UtteranceReady);

        // After 350ms tail expires, real user speech IS captured even while Pilot is busy executing tools!
        engine.IsPilotBusy = true;
        engine.ProcessPcmChunk(MakePcm(3500, 150), t.AddMilliseconds(600));
        Assert.Equal(HandsFreeState.CapturingSpeech, engine.State);
        var done = engine.ProcessPcmChunk(MakePcm(50, 350), t.AddMilliseconds(800));
        Assert.True(done.UtteranceReady);
        Assert.NotNull(done.WavStream);
        done.WavStream!.Dispose();

        // With Headphones Barge-In enabled, loud speech while speaking DOES trigger immediate barge-in
        engine.AllowVoiceBargeInWhileSpeaking = true;
        engine.SetPilotSpeaking(true, t.AddMilliseconds(1000));
        engine.ProcessPcmChunk(MakePcm(5000, 100), t.AddMilliseconds(1050));
        var barge = engine.ProcessPcmChunk(MakePcm(5000, 100), t.AddMilliseconds(1150));
        Assert.True(barge.BargeInTriggered);
    }

    [Fact]
    public void VoiceAddressGate_Ignores_Friend_Chatter_And_Routes_Wake_Steering_Detour_And_Stop()
    {
        // 1. Talking to a friend in the room (idle OR mid-task) -> silently ignored!
        Assert.Equal(VoiceDirectiveKind.Ignore,
            VoiceAddressGate.Classify("والله الجو النهارده حلو أوي يلا ننزل نجيب قهوة", isTaskActive: false, inFollowUpWindow: false, hasPendingResume: false).Kind);
        Assert.Equal(VoiceDirectiveKind.Ignore,
            VoiceAddressGate.Classify("إزيك يا صاحبي عامل إيه في الشغل", isTaskActive: true, inFollowUpWindow: false, hasPendingResume: false).Kind);

        // 2. Wake word while idle -> NewPrompt with wake word cleanly stripped
        var wakeIdle = VoiceAddressGate.Classify("يا بايلوت افتح Brave وشغّل 2048", isTaskActive: false, inFollowUpWindow: false, hasPendingResume: false);
        Assert.Equal(VoiceDirectiveKind.NewPrompt, wakeIdle.Kind);
        Assert.True(wakeIdle.MatchedWakeWord);
        Assert.Equal("افتح Brave وشغّل 2048", wakeIdle.CleanedText);

        // 3. Follow-up window while idle -> NewPrompt without needing wake word
        var follow = VoiceAddressGate.Classify("كمّل الجيم", isTaskActive: false, inFollowUpWindow: true, hasPendingResume: false);
        Assert.Equal(VoiceDirectiveKind.NewPrompt, follow.Kind);

        // 4. Mid-task direct steering WITHOUT wake word ("وقف الشرح وما تشرحليش أي حركة بعد كده")
        var steerNoWake = VoiceAddressGate.Classify("وقف الشرح وما تشرحليش أي حركة بعد كده والعب بس", isTaskActive: true, inFollowUpWindow: false, hasPendingResume: false);
        Assert.Equal(VoiceDirectiveKind.LiveSteering, steerNoWake.Kind);

        // 5. Mid-task direct steering to ADD explanation box ("اشرحلي الحركات اللي هتعملها بعد كده في مربع")
        var steerAddBox = VoiceAddressGate.Classify("اشرحلي الحركات اللي هتعملها بعد كده في مربع", isTaskActive: true, inFollowUpWindow: false, hasPendingResume: false);
        Assert.Equal(VoiceDirectiveKind.LiveSteering, steerAddBox.Kind);

        // 6. Mid-task wake word arbitrary steering ("Pilot play more aggressively")
        var steerWake = VoiceAddressGate.Classify("Pilot, play more aggressively", isTaskActive: true, inFollowUpWindow: false, hasPendingResume: false);
        Assert.Equal(VoiceDirectiveKind.LiveSteering, steerWake.Kind);
        Assert.Equal("play more aggressively", steerWake.CleanedText);

        // 7. Mid-task Detour & Auto-Resume ("اعمل الإيميل والـ Calendar الأول وبعد كده ارجع للـ Blender")
        var detourAr = VoiceAddressGate.Classify("اعمل الإيميل والـ Calendar الأول وبعد كده ارجع للـ Blender", isTaskActive: true, inFollowUpWindow: false, hasPendingResume: false);
        Assert.Equal(VoiceDirectiveKind.DetourAndResume, detourAr.Kind);

        var detourEn = VoiceAddressGate.Classify("Pilot check my email first then come back to Blender", isTaskActive: true, inFollowUpWindow: false, hasPendingResume: false);
        Assert.Equal(VoiceDirectiveKind.DetourAndResume, detourEn.Kind);

        // 8. Explicit Stop & Cancel Pending Resume
        Assert.Equal(VoiceDirectiveKind.Stop,
            VoiceAddressGate.Classify("وقف", isTaskActive: true, inFollowUpWindow: false, hasPendingResume: false).Kind);
        Assert.Equal(VoiceDirectiveKind.CancelPendingResume,
            VoiceAddressGate.Classify("لغّي الرجوع", isTaskActive: false, inFollowUpWindow: false, hasPendingResume: true).Kind);

        // 9. Strict Wake-Word mode (Sensitive Session) ignores non-wake mid-task utterances
        Assert.Equal(VoiceDirectiveKind.Ignore,
            VoiceAddressGate.Classify("وقف الشرح", isTaskActive: true, inFollowUpWindow: false, hasPendingResume: false, strictWakeWordOnly: true).Kind);
    }

    [Fact]
    public void TaskDetourStack_Pushes_Pops_And_Builds_Detour_And_AutoResume_Prompts()
    {
        var stack = new TaskDetourStack();
        Assert.False(stack.HasPendingResume);

        var cp = new TaskCheckpoint("Build a low-poly chair in Blender", "blender", 99123, DateTimeOffset.UtcNow);
        stack.Push(cp);
        Assert.True(stack.HasPendingResume);
        Assert.Equal(1, stack.Count);

        var inject = TaskDetourStack.BuildDetourInjectionText("check my calendar", cp);
        Assert.Contains("PRIORITY_DETOUR_AND_RESUME", inject);
        Assert.Contains("blender", inject);
        Assert.Contains("99123", inject);

        Assert.True(stack.TryPop(out var popped));
        Assert.Equal("blender", popped!.ActiveAppName);
        Assert.False(stack.HasPendingResume);

        var resume = TaskDetourStack.BuildAutoResumePrompt(popped);
        Assert.Contains("AUTO_RESUME_PAUSED_TASK", resume);
        Assert.Contains("Build a low-poly chair in Blender", resume);
    }

    [Fact]
    public async Task McpBridgeServer_Delivers_LiveSteering_On_Next_Tool_Call_And_Redacts_In_SensitiveSession()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"dp-steer-{Guid.NewGuid():N}");
        try
        {
            var backend = new StubBackend();
            var sensitive = new SensitiveSessionState();
            await using var server = new McpBridgeServer(
                backend,
                new SafetyPolicy { AllowForeground = true },
                new AuditLogger(tempDir),
                sensitiveState: sensitive);

            string? deliveredText = null;
            server.LiveSteeringDelivered += d => deliveredText = d;

            server.EnqueueLiveSteering("وقف الشرح والعب بس");
            Assert.True(server.HasPendingLiveSteering);

            var resp = await server.ProcessJsonRpcAsync(new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = 1,
                ["method"] = "tools/call",
                ["params"] = new JsonObject
                {
                    ["name"] = "look",
                    ["arguments"] = new JsonObject { ["window"] = 555, ["show"] = "elements" }
                }
            }, CancellationToken.None);

            Assert.False(server.HasPendingLiveSteering);
            Assert.Equal("وقف الشرح والعب بس", deliveredText);
            Assert.Equal(555, server.LastActiveHwnd);
            var text = resp!["result"]!["content"]![0]!["text"]!.GetValue<string>();
            Assert.Contains("[LIVE_USER_STEERING", text);
            Assert.Contains("وقف الشرح والعب بس", text);

            // Second tool call does NOT repeat already-delivered steering
            var resp2 = await server.ProcessJsonRpcAsync(new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = 2,
                ["method"] = "tools/call",
                ["params"] = new JsonObject
                {
                    ["name"] = "look",
                    ["arguments"] = new JsonObject { ["window"] = 555, ["show"] = "elements" }
                }
            }, CancellationToken.None);
            Assert.DoesNotContain("[LIVE_USER_STEERING", resp2!["result"]!["content"]![0]!["text"]!.GetValue<string>());

            // Sensitive Session redacts PII inside live steering when RedactPrompts is ON
            sensitive.Start(new SensitiveScope
            {
                Hwnd = 555,
                Rect = new ScopeRect(0, 0, 1200, 900),
                InitialWindowRect = new ScopeRect(0, 0, 1920, 1080),
                AllowImages = false,
                RedactionOptions = new RedactionOptions { RedactPrompts = true, RedactEmails = true }
            });
            server.EnqueueLiveSteering("Reply to test@example.com");
            var drained = server.DrainLiveSteering();
            Assert.Single(drained);
            Assert.DoesNotContain("test@example.com", drained[0]);
            Assert.Contains("[EMAIL_1]", drained[0]);
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true);
        }
    }

    private sealed class StubBackend : IMcpBackend
    {
        public Task<JsonObject> ForwardRequestAsync(string method, JsonNode? @params, JsonNode? idNode, CancellationToken ct = default) =>
            Task.FromResult(new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = idNode?.DeepClone(),
                ["result"] = new JsonObject
                {
                    ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = "ok" })
                }
            });
    }
}
