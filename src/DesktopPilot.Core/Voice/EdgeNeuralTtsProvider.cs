using System.IO;
using System.Net.WebSockets;
using System.Security;
using System.Security.Cryptography;
using System.Text;

namespace DesktopPilot.Core.Voice;

/// <summary>
/// Free Microsoft Edge Read Aloud neural TTS over WebSocket (0 MB, 0 API keys, strictly RAM-only).
/// Supports Arabic (ar-EG-SalmaNeural, ar-EG-ShakirNeural, etc.) and English voices.
/// </summary>
public sealed class EdgeNeuralTtsProvider : IVoiceOutputProvider
{
    public const string TrustedClientToken = "6A5AA1D4EAFF4E9FB37E23D68491D6F4";
    public const string SecMsGecVersion = "1-130.0.2849.68";
    private const long WinEpochOffsetSeconds = 11_644_473_600L;

    public string ProviderId => VoiceModelCatalog.TtsProviderEdge;
    public bool IsOnline => true;

    public bool IsAvailableForVoice(string voiceId) =>
        !string.IsNullOrWhiteSpace(voiceId) &&
        VoiceModelCatalog.FindTtsVoice(ProviderId, voiceId) is not null;

    public static string GenerateSecMsGec(DateTimeOffset? nowUtc = null)
    {
        var utc = nowUtc ?? DateTimeOffset.UtcNow;
        long unixSec = utc.ToUnixTimeSeconds();
        long winSec = unixSec + WinEpochOffsetSeconds;
        long roundedWinSec = winSec - (winSec % 300);
        long ticks100ns = roundedWinSec * 10_000_000L;
        string toHash = $"{ticks100ns}{TrustedClientToken}";
        var hash = SHA256.HashData(Encoding.ASCII.GetBytes(toHash));
        return Convert.ToHexString(hash);
    }

    public static string FormatRatePercent(double speechRate)
    {
        double clamped = VoiceModelCatalog.ClampSpeechRate(speechRate);
        int pct = (int)Math.Round((clamped - 1.0) * 100.0);
        return pct >= 0 ? $"+{pct}%" : $"{pct}%";
    }

    public static string BuildSsml(string text, string voiceId, double speechRate)
    {
        var escaped = SecurityElement.Escape(text) ?? text;
        var rate = FormatRatePercent(speechRate);
        var xmlLang = voiceId.Length >= 5 ? voiceId[..5] : "en-US";
        return $"<speak version='1.0' xmlns='http://www.w3.org/2001/10/synthesis' xml:lang='{xmlLang}'>" +
               $"<voice name='{voiceId}'><prosody pitch='+0Hz' rate='{rate}' volume='+0%'>{escaped}</prosody></voice></speak>";
    }

    public async Task<TtsAudioPayload?> SynthesizeAsync(
        string text,
        string voiceId,
        double speechRate = 1.0,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(text) || string.IsNullOrWhiteSpace(voiceId))
            return null;

        var connId = Guid.NewGuid().ToString("N");
        var secMsGec = GenerateSecMsGec();
        var uri = new Uri(
            $"wss://speech.platform.bing.com/consumer/speech/synthesize/readaloud/edge/v1" +
            $"?TrustedClientToken={TrustedClientToken}&Sec-MS-GEC={secMsGec}&Sec-MS-GEC-Version={SecMsGecVersion}&ConnectionId={connId}");

        using var ws = new ClientWebSocket();
        ws.Options.SetRequestHeader("Origin", "chrome-extension://jdiccldimpdaibmpdkjnbmckianbfold");
        ws.Options.SetRequestHeader("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/130.0.0.0 Safari/537.36 Edg/130.0.0.0");
        ws.Options.SetRequestHeader("Pragma", "no-cache");
        ws.Options.SetRequestHeader("Cache-Control", "no-cache");

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(15));

        await ws.ConnectAsync(uri, timeoutCts.Token);

        var ts = DateTime.UtcNow.ToString("ddd MMM dd yyyy HH:mm:ss 'GMT+0000 (Coordinated Universal Time)'",
            System.Globalization.CultureInfo.InvariantCulture);

        var configMsg =
            $"X-Timestamp:{ts}\r\n" +
            "Content-Type:application/json; charset=utf-8\r\n" +
            "Path:speech.config\r\n\r\n" +
            "{\"context\":{\"synthesis\":{\"audio\":{\"metadataoptions\":{\"sentenceBoundaryEnabled\":\"false\",\"wordBoundaryEnabled\":\"false\"}," +
            "\"outputFormat\":\"audio-24khz-48kbitrate-mono-mp3\"}}}}";

        await SendTextAsync(ws, configMsg, timeoutCts.Token);

        var reqId = Guid.NewGuid().ToString("N");
        var ssml = BuildSsml(text, voiceId, speechRate);
        var ssmlMsg =
            $"X-RequestId:{reqId}\r\n" +
            "Content-Type:application/ssml+xml\r\n" +
            $"X-Timestamp:{ts}Z\r\n" +
            "Path:ssml\r\n\r\n" +
            ssml;

        await SendTextAsync(ws, ssmlMsg, timeoutCts.Token);

        using var audioOut = new MemoryStream();
        var recvBuf = new byte[16384];
        using var msgBuf = new MemoryStream();

        while (ws.State == WebSocketState.Open)
        {
            msgBuf.SetLength(0);
            WebSocketReceiveResult result;
            do
            {
                result = await ws.ReceiveAsync(recvBuf, timeoutCts.Token);
                if (result.MessageType == WebSocketMessageType.Close)
                    break;
                msgBuf.Write(recvBuf, 0, result.Count);
            } while (!result.EndOfMessage);

            if (result.MessageType == WebSocketMessageType.Close)
                break;

            var frame = msgBuf.ToArray();
            if (result.MessageType == WebSocketMessageType.Text)
            {
                var txt = Encoding.UTF8.GetString(frame);
                if (txt.Contains("Path:turn.end", StringComparison.OrdinalIgnoreCase))
                    break;
            }
            else if (result.MessageType == WebSocketMessageType.Binary && frame.Length > 2)
            {
                int headerLen = (frame[0] << 8) | frame[1];
                int dataOffset = 2 + headerLen;
                if (dataOffset < frame.Length)
                {
                    var headerText = Encoding.ASCII.GetString(frame, 2, headerLen);
                    if (headerText.Contains("Path:audio", StringComparison.OrdinalIgnoreCase))
                        audioOut.Write(frame, dataOffset, frame.Length - dataOffset);
                }
            }
        }

        try
        {
            if (ws.State == WebSocketState.Open)
                await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "done", CancellationToken.None);
        }
        catch { }

        if (audioOut.Length == 0) return null;
        return new TtsAudioPayload(audioOut.ToArray(), "mp3", SampleRate: 24000, Channels: 1, BitsPerSample: 16);
    }

    private static Task SendTextAsync(ClientWebSocket ws, string message, CancellationToken ct)
    {
        var bytes = Encoding.UTF8.GetBytes(message);
        return ws.SendAsync(bytes, WebSocketMessageType.Text, endOfMessage: true, ct);
    }
}
