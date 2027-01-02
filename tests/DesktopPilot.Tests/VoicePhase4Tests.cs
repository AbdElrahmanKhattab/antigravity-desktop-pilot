using System.Text;
using DesktopPilot.Core.Commands;
using DesktopPilot.Core.Voice;
using Xunit;

namespace DesktopPilot.Tests;

public sealed class VoicePhase4Tests
{
    private static byte[] MakePcmChunk(int durationMs, short amplitude)
    {
        int bytes = durationMs * PcmRingBuffer.BytesPerMillisecond;
        var buf = new byte[bytes];
        for (int i = 0; i < bytes; i += 2)
        {
            short s = (i / 2) % 2 == 0 ? amplitude : (short)-amplitude;
            buf[i] = (byte)(s & 0xFF);
            buf[i + 1] = (byte)((s >> 8) & 0xFF);
        }
        return buf;
    }

    [Fact]
    public void PcmRingBuffer_Keeps_Exact_Rolling_PreBuffer_And_Wipes_Cleanly()
    {
        var ring = new PcmRingBuffer(durationMs: 400); // 12,800 bytes
        Assert.Equal(12_800, ring.CapacityBytes);

        // Write 600ms (6 x 100ms chunks tagged with 1..6) -> should retain only chunks 3..6
        for (byte tag = 1; tag <= 6; tag++)
        {
            var chunk = new byte[3200];
            Array.Fill(chunk, tag);
            ring.Write(chunk);
        }

        var drained = ring.DrainToBytes();
        Assert.Equal(12_800, drained.Length);
        Assert.Equal((byte)3, drained[0]);
        Assert.Equal((byte)6, drained[^1]);

        ring.Clear();
        Assert.Equal(0, ring.CountBytes);
        Assert.Empty(ring.DrainToBytes());
    }

    [Fact]
    public void AdaptiveNoiseFloor_Adapts_To_Silence_And_Detects_Speech()
    {
        var nf = new AdaptiveNoiseFloor(alpha: 0.2, minSpeechRms: 400.0, speechMultiplier: 2.5);
        for (int i = 0; i < 10; i++)
            nf.ObserveSilence(200.0);

        Assert.InRange(nf.CurrentFloorRms, 190.0, 210.0);
        Assert.False(nf.IsSpeech(300.0));
        Assert.True(nf.IsSpeech(600.0));
    }

    [Fact]
    public void HandsFreeVoiceEngine_Prepends_PreBuffer_And_Produces_Valid_InRam_Wav()
    {
        var engine = new HandsFreeVoiceEngine(preBufferMs: 400, silenceEndMs: 300, minSpeechMs: 200);
        engine.StartListening();
        var t = new DateTimeOffset(2026, 12, 28, 12, 0, 0, TimeSpan.Zero);

        var quiet = MakePcmChunk(100, 120);
        var speech = MakePcmChunk(100, 3500);

        // 400ms ambient pre-buffer
        for (int i = 0; i < 4; i++)
        {
            var r = engine.ProcessPcmChunk(quiet, t.AddMilliseconds(i * 100));
            Assert.False(r.UtteranceReady);
        }

        // 300ms speech
        for (int i = 0; i < 3; i++)
        {
            var r = engine.ProcessPcmChunk(speech, t.AddMilliseconds(400 + i * 100));
            Assert.False(r.UtteranceReady);
            Assert.Equal(HandsFreeState.CapturingSpeech, engine.State);
        }

        // 300ms trailing silence -> completes utterance!
        HandsFreeFrameResult? final = null;
        for (int i = 0; i < 3; i++)
            final = engine.ProcessPcmChunk(quiet, t.AddMilliseconds(700 + i * 100));

        Assert.NotNull(final);
        Assert.True(final!.UtteranceReady);
        Assert.NotNull(final.WavStream);
        using var wav = final.WavStream!;
        var bytes = wav.ToArray();
        Assert.Equal("RIFF", Encoding.ASCII.GetString(bytes, 0, 4));
        Assert.Equal("WAVE", Encoding.ASCII.GetString(bytes, 8, 4));
        // Must include 400ms pre-buffer + 300ms speech + 300ms silence = 1000ms = 32,000 bytes + 44 header
        Assert.Equal(44 + 32_000, bytes.Length);
    }

    [Fact]
    public void HandsFreeVoiceEngine_Supports_FollowUpWindow_BargeIn_MicMutex_And_SensitiveWipe()
    {
        var engine = new HandsFreeVoiceEngine(followUpWindowMs: 5000);
        var t0 = new DateTimeOffset(2026, 12, 28, 12, 0, 0, TimeSpan.Zero);

        // Mic mutex between Orb PTT and Hands-Free
        Assert.True(engine.TryAcquireMicOwner("hands-free"));
        Assert.False(engine.TryAcquireMicOwner("orb-ptt"));
        engine.ReleaseMicOwner("hands-free");
        Assert.True(engine.TryAcquireMicOwner("orb-ptt"));
        engine.ReleaseMicOwner("orb-ptt");

        // Follow-up window
        engine.StartListening();
        engine.OpenFollowUpWindow(t0);
        Assert.True(engine.IsInFollowUpWindow(t0.AddSeconds(3)));
        Assert.False(engine.IsInFollowUpWindow(t0.AddSeconds(6)));

        // Headphones barge-in requires 2 consecutive loud frames while Pilot is speaking
        engine.AllowVoiceBargeInWhileSpeaking = true;
        engine.SetPilotSpeaking(true, t0.AddSeconds(7));
        var loud = MakePcmChunk(100, 6000);
        var r1 = engine.ProcessPcmChunk(loud, t0.AddSeconds(7));
        Assert.False(r1.BargeInTriggered); // single transient click ignored
        var r2 = engine.ProcessPcmChunk(loud, t0.AddSeconds(7).AddMilliseconds(100));
        Assert.True(r2.BargeInTriggered);

        // Sensitive wipe resets state to Off
        engine.WipeAllRamBuffers();
        Assert.Equal(HandsFreeState.Off, engine.State);
    }

    [Fact]
    public void SlashCommandRouter_Parses_HandsFree_Commands()
    {
        Assert.Equal(SlashCommandKind.ToggleHandsFree, SlashCommandRouter.TryParse("/handsfree"));
        Assert.Equal(SlashCommandKind.ToggleHandsFree, SlashCommandRouter.TryParse("/hf"));
    }
}
