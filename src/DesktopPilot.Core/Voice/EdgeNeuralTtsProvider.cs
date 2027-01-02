using System.Buffers.Binary;
using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Net.WebSockets;
using System.Security;
using System.Security.Cryptography;
using System.Text;

namespace DesktopPilot.Core.Voice;

/// <summary>
/// Free Microsoft Edge Read Aloud neural TTS over WebSocket (0 MB, 0 API keys, strictly RAM-only).
/// Supports Arabic (ar-EG-SalmaNeural, ar-EG-ShakirNeural, etc.) and English voices.
/// Uses the current Sec-MS-GEC v2 token (CS64 + modified SHA-256) with MUID cookie and automatic clock-skew correction.
/// </summary>
public sealed class EdgeNeuralTtsProvider : IVoiceOutputProvider
{
    public const string TrustedClientToken = "6A5AA1D4EAFF4E9FB37E23D68491D6F4";
    public const string ChromiumFullVersion = "143.0.3650.75";
    public const string ChromiumMajorVersion = "143";
    public const string SecMsGecVersion = "2-" + ChromiumFullVersion;
    private const long WinEpochOffsetSeconds = 11_644_473_600L;

    private static readonly uint[] Sha256Initial =
    [
        0x6A09E667u, 0xBB67AE85u, 0x3C6EF372u, 0xA54FF53Au,
        0x510E527Fu, 0x9B05688Cu, 0x1F83D9ABu, 0x5BE0CD19u
    ];

    private static readonly uint[] Sha256State =
    [
        0xFD9FBEA2u, 0x91243CE7u, 0xBE499094u, 0xCD2E1E0Au,
        0x6C006F49u, 0x04BD35ABu, 0xFEB0A7E4u, 0x03EFFBD2u
    ];

    private static readonly uint[] Sha256Schedule =
    [
        0xEB24BF9Eu, 0x1558691Fu, 0xA0C09EE2u, 0x0CFA32BAu,
        0xA622EE8Cu, 0xD1DD9491u, 0xC0DD25A0u, 0xF9E70AB6u,
        0xF0C31573u, 0x7058CE4Eu, 0x7188E606u, 0x00E5AB33u,
        0xD258B060u, 0x72766564u
    ];

    private static readonly uint[] Sha256RoundConstants =
    [
        0x428A2F98u, 0x71374491u, 0xB5C0FBCFu, 0xE9B5DBA5u, 0x3956C25Bu, 0x59F111F1u, 0x923F82A4u, 0xAB1C5ED5u,
        0xD807AA98u, 0x12835B01u, 0x243185BEu, 0x550C7DC3u, 0x72BE5D74u, 0x80DEB1FEu, 0x9BDC06A7u, 0xC19BF174u,
        0xE49B69C1u, 0xEFBE4786u, 0x0FC19DC6u, 0x240CA1CCu, 0x2DE92C6Fu, 0x4A7484AAu, 0x5CB0A9DCu, 0x76F988DAu,
        0x983E5152u, 0xA831C66Du, 0xB00327C8u, 0xBF597FC7u, 0xC6E00BF3u, 0xD5A79147u, 0x06CA6351u, 0x14292967u,
        0x27B70A85u, 0x2E1B2138u, 0x4D2C6DFCu, 0x53380D13u, 0x650A7354u, 0x766A0ABBu, 0x81C2C92Eu, 0x92722C85u,
        0xA2BFE8A1u, 0xA81A664Bu, 0xC24B8B70u, 0xC76C51A3u, 0xD192E819u, 0xD6990624u, 0xF40E3585u, 0x106AA070u,
        0x19A4C116u, 0x1E376C08u, 0x2748774Cu, 0x34B0BCB5u, 0x391C0CB3u, 0x4ED8AA4Au, 0x5B9CCA4Fu, 0x682E6FF3u,
        0x748F82EEu, 0x78A5636Fu, 0x84C87814u, 0x8CC70208u, 0x90BEFFFAu, 0xA4506CEBu, 0xBEF9A3F7u, 0xC67178F2u
    ];

    private const uint Sha256Adjustment = 0xC9DC06A7u;
    private const uint Sha256Sigma0Adjustment = 0x059C0B80u;
    private const uint Sha256Sigma1Adjustment = 0x000B92C0u;

    private static readonly uint[] Sha256BlockConstants = BuildBlockConstants();

    private static readonly (uint Coeff, uint Offset)[] Cs64Coefficients =
    [
        (0xE82E91B1u, 0xB32700D0u),
        (0x44DE24C6u, 0x88DFF51Du),
        (0x3BEB65BCu, 0x29514038u),
        (0xC89C5933u, 0xB328CBDFu),
        (0x8D1EC211u, 0xD405B4D5u),
        (0x314EF5D5u, 0x26E55F3Cu),
        (0xE92491B1u, 0x607801C6u),
        (0xF0A5B9D5u, 0x82B2C1FBu),
        (0x06064CF3u, 0xFA51A3DAu),
        (0xDA79FA60u, 0x207CC464u),
        (0xBED20560u, 0x3C3C74F3u),
        (0x89F9C9F8u, 0xD2D14B61u),
        (0x35FA38C6u, 0xBB04A2C1u),
        (0xCB49E3C6u, 0xC5626167u)
    ];

    private const uint Cs64Factor = 0x82893933u;
    private const uint Cs64Adjustment0 = 0xF2F90B1Au;
    private const uint Cs64Adjustment1 = 0x0B1A0000u;

    private const int ShortPhraseCacheCapacity = 64;
    private const int ShortPhraseMaxLength = 60;

    private static double _clockSkewSeconds;
    private static int _clockPreSynced;
    private static readonly object CacheLock = new();
    private static readonly Dictionary<string, LinkedListNode<(string Key, TtsAudioPayload Payload)>> ShortPhraseMap = new(StringComparer.Ordinal);
    private static readonly LinkedList<(string Key, TtsAudioPayload Payload)> ShortPhraseLru = new();

    public string ProviderId => VoiceModelCatalog.TtsProviderEdge;
    public bool IsOnline => true;

    public static void ClearShortPhraseCache()
    {
        lock (CacheLock)
        {
            ShortPhraseMap.Clear();
            ShortPhraseLru.Clear();
        }
    }

    public async Task WarmUpAsync(string? voiceId = null, CancellationToken ct = default)
    {
        if (Interlocked.CompareExchange(ref _clockPreSynced, 1, 0) == 0)
        {
            try
            {
                await TrySyncClockSkewAsync(ct);
            }
            catch
            {
                Interlocked.Exchange(ref _clockPreSynced, 0);
            }
        }
    }

    public bool IsAvailableForVoice(string voiceId) =>
        !string.IsNullOrWhiteSpace(voiceId) &&
        VoiceModelCatalog.FindTtsVoice(ProviderId, voiceId) is not null;

    /// <summary>
    /// Generates a Sec-MS-GEC v2 token in "&lt;16-hex CS64&gt;-&lt;64-hex SHA256&gt;" format.
    /// </summary>
    public static string GenerateSecMsGec(DateTimeOffset? nowUtc = null)
    {
        double unixSec = nowUtc.HasValue
            ? nowUtc.Value.ToUnixTimeSeconds()
            : (DateTimeOffset.UtcNow.ToUnixTimeSeconds() + Volatile.Read(ref _clockSkewSeconds));

        double ticks = unixSec + WinEpochOffsetSeconds;
        ticks -= ticks % 300.0;
        long ticks100ns = (long)(ticks * 10_000_000.0);

        var data = Encoding.ASCII.GetBytes($"{ticks100ns}{TrustedClientToken}");
        var digest = ComputeTokenSha256(data);
        var (csLo, csHi) = ComputeCs64(data, digest);

        Span<byte> csBytes = stackalloc byte[8];
        BinaryPrimitives.WriteUInt32LittleEndian(csBytes[..4], csLo);
        BinaryPrimitives.WriteUInt32LittleEndian(csBytes[4..8], csHi);

        return $"{Convert.ToHexString(csBytes)}-{Convert.ToHexString(digest)}";
    }

    public static string GenerateMuid() => Convert.ToHexString(RandomNumberGenerator.GetBytes(16));

    public static string FormatRatePercent(double speechRate)
    {
        double clamped = VoiceModelCatalog.ClampSpeechRate(speechRate);
        int pct = (int)Math.Round((clamped - 1.0) * 100.0);
        return pct >= 0 ? $"+{pct}%" : $"{pct}%";
    }

    public static string ToFullEdgeVoiceName(string voiceId)
    {
        if (string.IsNullOrWhiteSpace(voiceId)) return voiceId;
        if (voiceId.StartsWith("Microsoft Server Speech Text to Speech Voice (", StringComparison.Ordinal))
            return voiceId;

        var parts = voiceId.Trim().Split('-', 3, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 3)
            return $"Microsoft Server Speech Text to Speech Voice ({parts[0]}-{parts[1]}, {parts[2]})";
        return voiceId;
    }

    public static string BuildSsml(string text, string voiceId, double speechRate)
    {
        var escaped = SecurityElement.Escape(text) ?? text;
        var rate = FormatRatePercent(speechRate);
        var fullVoice = ToFullEdgeVoiceName(voiceId);
        return $"<speak version='1.0' xmlns='http://www.w3.org/2001/10/synthesis' xml:lang='en-US'>" +
               $"<voice name='{fullVoice}'><prosody pitch='+0Hz' rate='{rate}' volume='+0%'>{escaped}</prosody></voice></speak>";
    }

    public async Task<TtsAudioPayload?> SynthesizeAsync(
        string text,
        string voiceId,
        double speechRate = 1.0,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(text) || string.IsNullOrWhiteSpace(voiceId))
            return null;

        var trimmed = text.Trim();
        var cacheKey = trimmed.Length <= ShortPhraseMaxLength
            ? $"{voiceId}|{VoiceModelCatalog.ClampSpeechRate(speechRate):0.00}|{trimmed}"
            : null;

        if (cacheKey is not null && TryGetCachedPhrase(cacheKey, out var cached))
            return cached;

        // Pre-sync clock skew once if startup WarmUp hasn't finished yet (prevents 10s+ 403 retry on skewed clocks)
        if (Volatile.Read(ref _clockPreSynced) == 0)
            await WarmUpAsync(voiceId, ct);

        for (int attempt = 0; attempt < 3; attempt++)
        {
            try
            {
                var payload = await SynthesizeOnceAsync(trimmed, voiceId, speechRate, ct);
                if (payload is not null && cacheKey is not null)
                    CacheShortPhrase(cacheKey, payload);
                return payload;
            }
            catch (WebSocketException ex) when (attempt < 2)
            {
                if (ex.Message.Contains("403", StringComparison.Ordinal))
                    await TrySyncClockSkewAsync(ct);
                else
                    await Task.Delay(200 * (attempt + 1), ct);
            }
        }

        return null;
    }

    private static bool TryGetCachedPhrase(string key, out TtsAudioPayload payload)
    {
        lock (CacheLock)
        {
            if (ShortPhraseMap.TryGetValue(key, out var node))
            {
                ShortPhraseLru.Remove(node);
                ShortPhraseLru.AddFirst(node);
                payload = node.Value.Payload;
                return true;
            }
        }
        payload = null!;
        return false;
    }

    private static void CacheShortPhrase(string key, TtsAudioPayload payload)
    {
        lock (CacheLock)
        {
            if (ShortPhraseMap.TryGetValue(key, out var existing))
            {
                ShortPhraseLru.Remove(existing);
                ShortPhraseMap.Remove(key);
            }
            var node = ShortPhraseLru.AddFirst((key, payload));
            ShortPhraseMap[key] = node;
            while (ShortPhraseLru.Count > ShortPhraseCacheCapacity)
            {
                var last = ShortPhraseLru.Last;
                if (last is null) break;
                ShortPhraseLru.RemoveLast();
                ShortPhraseMap.Remove(last.Value.Key);
            }
        }
    }

    private static async Task<TtsAudioPayload?> SynthesizeOnceAsync(
        string text,
        string voiceId,
        double speechRate,
        CancellationToken ct)
    {
        var connId = Guid.NewGuid().ToString("N");
        var secMsGec = GenerateSecMsGec();
        var uri = new Uri(
            $"wss://speech.platform.bing.com/consumer/speech/synthesize/readaloud/edge/v1" +
            $"?TrustedClientToken={TrustedClientToken}&Sec-MS-GEC={secMsGec}&Sec-MS-GEC-Version={SecMsGecVersion}&ConnectionId={connId}");

        using var ws = new ClientWebSocket();
        ws.Options.SetRequestHeader("Origin", "chrome-extension://jdiccldimpdaibmpdkjnbmckianbfold");
        ws.Options.SetRequestHeader(
            "User-Agent",
            $"Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/{ChromiumMajorVersion}.0.0.0 Safari/537.36 Edg/{ChromiumMajorVersion}.0.0.0");
        ws.Options.SetRequestHeader("Accept-Language", "en-US,en;q=0.9");
        ws.Options.SetRequestHeader("Pragma", "no-cache");
        ws.Options.SetRequestHeader("Cache-Control", "no-cache");
        ws.Options.SetRequestHeader("Cookie", $"muid={GenerateMuid()};");

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(15));

        await ws.ConnectAsync(uri, timeoutCts.Token);

        var ts = DateTime.UtcNow.ToString(
            "ddd MMM dd yyyy HH:mm:ss 'GMT+0000 (Coordinated Universal Time)'",
            CultureInfo.InvariantCulture);

        var configMsg =
            $"X-Timestamp:{ts}\r\n" +
            "Content-Type:application/json; charset=utf-8\r\n" +
            "Path:speech.config\r\n\r\n" +
            "{\"context\":{\"synthesis\":{\"audio\":{\"metadataoptions\":{\"sentenceBoundaryEnabled\":\"true\",\"wordBoundaryEnabled\":\"false\"}," +
            "\"outputFormat\":\"audio-24khz-48kbitrate-mono-mp3\"}}}}\r\n";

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

    private static async Task<bool> TrySyncClockSkewAsync(CancellationToken ct)
    {
        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
            using var req = new HttpRequestMessage(
                HttpMethod.Head,
                $"https://speech.platform.bing.com/consumer/speech/synthesize/readaloud/voices/list?trustedclienttoken={TrustedClientToken}");
            using var resp = await http.SendAsync(req, ct);
            if (resp.Headers.Date is { } serverDate)
            {
                double skew = (serverDate - DateTimeOffset.UtcNow).TotalSeconds;
                Volatile.Write(ref _clockSkewSeconds, skew);
                return Math.Abs(skew) >= 1.0;
            }
        }
        catch { }
        return false;
    }

    private static Task SendTextAsync(ClientWebSocket ws, string message, CancellationToken ct)
    {
        var bytes = Encoding.UTF8.GetBytes(message);
        return ws.SendAsync(bytes, WebSocketMessageType.Text, endOfMessage: true, ct);
    }

    private static uint[] BuildBlockConstants()
    {
        var arr = (uint[])Sha256RoundConstants.Clone();
        arr[14] = Sha256Adjustment;
        return arr;
    }

    private static uint Rol16(uint v) => (v << 16) | (v >> 16);

    private static uint Sigma0(uint v) =>
        ((v >> 7) | (v << 25)) ^ ((v >> 18) | (v << 14)) ^ (v >> 3);

    private static uint Sigma1(uint v) =>
        ((v >> 17) | (v << 15)) ^ ((v >> 19) | (v << 13)) ^ (v >> 10);

    private static uint BigSigma0(uint v) =>
        ((v >> 2) | (v << 30)) ^ ((v >> 13) | (v << 19)) ^ ((v >> 22) | (v << 10));

    private static uint BigSigma1(uint v) =>
        ((v >> 6) | (v << 26)) ^ ((v >> 11) | (v << 21)) ^ ((v >> 25) | (v << 7));

    private static void ExpandSha256Schedule(uint[] words, int firstWord = 16)
    {
        unchecked
        {
            for (int i = firstWord; i < 64; i++)
                words[i] = Sigma1(words[i - 2]) + words[i - 7] + Sigma0(words[i - 15]) + words[i - 16];
        }
    }

    private static void Sha256Rounds(ReadOnlySpan<uint> initialState, uint[] words, int firstRound, Span<uint> output)
    {
        uint a = initialState[0], b = initialState[1], c = initialState[2], d = initialState[3];
        uint e = initialState[4], f = initialState[5], g = initialState[6], h = initialState[7];
        var constants = firstRound == 14 ? Sha256BlockConstants : Sha256RoundConstants;

        unchecked
        {
            for (int i = firstRound; i < 64; i++)
            {
                uint t1 = h + BigSigma1(e) + (g ^ (e & (f ^ g))) + constants[i] + words[i];
                uint t2 = BigSigma0(a) + ((a & b) | (c & (a | b)));
                h = g;
                g = f;
                f = e;
                e = d + t1;
                d = c;
                c = b;
                b = a;
                a = t1 + t2;
            }
        }

        output[0] = a; output[1] = b; output[2] = c; output[3] = d;
        output[4] = e; output[5] = f; output[6] = g; output[7] = h;
    }

    private static uint[] ComputeTokenSha256Init(ReadOnlySpan<byte> prefix7)
    {
        var words = new uint[64];
        words[14] = ((uint)prefix7[0] << 16) | ((uint)prefix7[1] << 8) | prefix7[2];
        words[15] = BinaryPrimitives.ReadUInt32BigEndian(prefix7.Slice(3, 4));

        unchecked
        {
            for (int i = 16; i < 30; i++)
            {
                uint val = Sha256Schedule[i - 16];
                if (i - 2 >= 14)
                    val += i == 16 ? (Sigma1(words[i - 2]) ^ Sha256Sigma1Adjustment) : Sigma1(words[i - 2]);
                if (i - 7 >= 14)
                    val += words[i - 7];
                if (i - 15 >= 14)
                    val += i == 29 ? (Sigma0(words[i - 15]) ^ Sha256Sigma0Adjustment) : Sigma0(words[i - 15]);
                words[i] = val;
            }

            words[30] = Sigma1(words[28]) + words[23] + Sigma0(words[15]) + words[14] + Sha256Adjustment - Sha256RoundConstants[14];
        }

        ExpandSha256Schedule(words, 31);
        Span<uint> working = stackalloc uint[8];
        Sha256Rounds(Sha256State, words, firstRound: 14, working);

        var state = new uint[8];
        unchecked
        {
            for (int i = 0; i < 8; i++)
                state[i] = Sha256Initial[i] + working[i];
        }
        return state;
    }

    private static byte[] ComputeTokenSha256(ReadOnlySpan<byte> data)
    {
        if (data.Length < 7)
            throw new ArgumentException("Token input must contain at least 7 bytes.", nameof(data));

        int totalLen = 57 + data.Length;
        int remLen = data.Length - 7;
        int padZeros = (((55 - totalLen) % 64) + 64) % 64;
        var padded = new byte[remLen + 1 + padZeros + 8];
        data[7..].CopyTo(padded);
        padded[remLen] = 0x80;
        BinaryPrimitives.WriteUInt64BigEndian(padded.AsSpan(padded.Length - 8, 8), (ulong)totalLen * 8UL);

        var state = ComputeTokenSha256Init(data[..7]);
        var words = new uint[64];
        Span<uint> working = stackalloc uint[8];

        for (int off = 0; off < padded.Length; off += 64)
        {
            for (int w = 0; w < 16; w++)
                words[w] = BinaryPrimitives.ReadUInt32BigEndian(padded.AsSpan(off + w * 4, 4));
            ExpandSha256Schedule(words, 16);
            Sha256Rounds(state, words, firstRound: 0, working);
            unchecked
            {
                for (int i = 0; i < 8; i++)
                    state[i] += working[i];
            }
        }

        var digest = new byte[32];
        for (int i = 0; i < 8; i++)
            BinaryPrimitives.WriteUInt32BigEndian(digest.AsSpan(i * 4, 4), state[i]);
        return digest;
    }

    private static (uint Lo, uint Hi) ComputeCs64(ReadOnlySpan<byte> data, ReadOnlySpan<byte> digest)
    {
        unchecked
        {
            uint keyA = BinaryPrimitives.ReadUInt32LittleEndian(digest[..4]) | 1u;
            uint keyB = BinaryPrimitives.ReadUInt32LittleEndian(digest.Slice(4, 4)) | 1u;
            uint factor0 = keyA * Cs64Factor;
            uint factor1 = keyB * Cs64Factor;

            var terms = new List<uint>(Cs64Coefficients.Length + 24);
            var offsets = new List<uint>(Cs64Coefficients.Length + 24);

            for (int i = 0; i < Cs64Coefficients.Length; i++)
            {
                var (coeff, offset) = Cs64Coefficients[i];
                terms.Add(coeff * ((i & 1) == 0 ? factor0 : factor1));
                offsets.Add(offset);
            }

            // Prefixed with single 0x00 byte, zero-padded to even count of little-endian 32-bit words
            int prefixedLen = 1 + data.Length;
            int paddedBytes = (prefixedLen + 3) & ~3;
            int wordCount = paddedBytes / 4;
            if ((wordCount & 1) != 0) wordCount++;
            var buf = new byte[wordCount * 4];
            data.CopyTo(buf.AsSpan(1));

            for (int i = 0; i < wordCount; i++)
            {
                uint word = BinaryPrimitives.ReadUInt32LittleEndian(buf.AsSpan(i * 4, 4));
                uint term = word * ((i & 1) == 0 ? keyA : keyB);
                uint offset = Rol16(word) * ((i & 1) == 0 ? 0xEF0569FBu : 0xC31713DBu);
                if (i == 0)
                {
                    term += Cs64Adjustment0 * factor0;
                    offset += Cs64Adjustment1;
                }
                terms.Add(term);
                offsets.Add(offset);
            }

            uint swapAcc = 0, swapLast = 0, state = 0, acc = 0;
            for (int i = 0; i < terms.Count; i += 2)
            {
                uint x = terms[i];
                uint y = terms[i + 1];

                uint t = Rol16(offsets[i] + x);
                uint q = t * 0x76F50F34u;
                swapAcc += Rol16(q) * 0xC3EFEA97u + q;

                t = Rol16(offsets[i + 1] + y);
                q = t * 0x1881CE3Cu;
                swapLast = Rol16(q) * 0x35BD1EC9u + q;
                swapAcc += swapLast;

                state = state * keyA + x;
                state = Rol16(state) * 0xCF98B111u;
                state = Rol16(state) * 0x87085B9Fu;
                state = Rol16(state) * 0x12CEB96Du;
                state = Rol16(state) * 0x257E1D83u;
                acc += state;

                t = state * keyB + y;
                t = Rol16(t) * 0xA27416F5u;
                t = Rol16(t) * 0xD38396FFu;
                state = Rol16(Rol16(t) * 0x7C932B89u) * 0xBFA49F69u;
                acc += state;
            }

            return (swapLast ^ state, swapAcc ^ acc);
        }
    }
}
