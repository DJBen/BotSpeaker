using System.IO;
using System.Net.Http;
using BotSpeaker;
using NAudio.Wave;

// Offline coverage for local-speech routing: no audio devices are opened.
static class Program
{
    static int failures;
    static void Check(bool condition, string label)
    {
        if (condition) Console.WriteLine("PASS " + label);
        else { Console.Error.WriteLine("FAIL " + label); failures++; }
    }

    static float[] Sine(double hz, int rate, double seconds, double amplitude) =>
        Enumerable.Range(0, (int)(rate * seconds)).Select(i => (float)(amplitude * Math.Sin(2 * Math.PI * hz * i / rate))).ToArray();

    static int Main()
    {
        // Tone detection
        var tone = Sine(1000, 48000, 0.5, 0.125);
        Check(ToneDetector.Contains(tone, 48000, 1000), "detects a 500 ms 1 kHz tone at -18 dBFS");
        Check(ToneDetector.Contains(Sine(1000, 44100, 0.5, 0.002), 44100, 1000), "detects a quiet tone at 44.1 kHz");
        Check(!ToneDetector.Contains(Sine(500, 48000, 0.5, 0.125), 48000, 1000), "ignores a different frequency");
        Check(!ToneDetector.Contains(Sine(1000, 48000, 0.06, 0.125), 48000, 1000), "ignores a blip shorter than 100 ms");
        Check(!ToneDetector.Contains(Sine(1000, 48000, 0.5, 0.0003), 48000, 1000), "ignores a tone below -60 dBFS");
        var random = new Random(7);
        var noise = Enumerable.Range(0, 48000).Select(_ => (float)(random.NextDouble() * 0.2 - 0.1)).ToArray();
        Check(!ToneDetector.Contains(noise, 48000, 1000), "ignores broadband noise");
        var speechLike = Sine(1000, 48000, 0.5, 0.05).Zip(Sine(1700, 48000, 0.5, 0.1), (a, b) => a + b).ToArray();
        Check(!ToneDetector.Contains(speechLike, 48000, 1000), "ignores a tone that is a minority of the signal");
        var delayed = new float[24000].Concat(tone).Concat(new float[24000]).ToArray();
        Check(ToneDetector.Contains(delayed, 48000, 1000), "finds a tone after capture latency");

        // Decoding captured buffers
        var pcm16 = new byte[8];
        BitConverter.GetBytes((short)16384).CopyTo(pcm16, 0); BitConverter.GetBytes((short)-16384).CopyTo(pcm16, 2);
        BitConverter.GetBytes((short)8192).CopyTo(pcm16, 4); BitConverter.GetBytes((short)8192).CopyTo(pcm16, 6);
        var mono16 = ToneDetector.DecodeMono(pcm16, new WaveFormat(48000, 16, 2));
        Check(mono16.Length == 2 && Math.Abs(mono16[0]) < 1e-6 && Math.Abs(mono16[1] - 0.25f) < 1e-4, "averages 16-bit stereo to mono");
        var pcm24 = new byte[] { 0x00, 0x00, 0x40 }; // 0x400000 = 0.5
        Check(Math.Abs(ToneDetector.DecodeMono(pcm24, new WaveFormatExtensible(48000, 24, 1))[0] - 0.5f) < 1e-4, "decodes 24-bit PCM");
        var negative24 = new byte[] { 0x00, 0x00, 0xC0 }; // -0.5
        Check(Math.Abs(ToneDetector.DecodeMono(negative24, new WaveFormat(48000, 24, 1))[0] + 0.5f) < 1e-4, "decodes negative 24-bit PCM");
        var floats = new byte[8]; BitConverter.GetBytes(0.75f).CopyTo(floats, 0); BitConverter.GetBytes(0.25f).CopyTo(floats, 4);
        Check(Math.Abs(ToneDetector.DecodeMono(floats, WaveFormat.CreateIeeeFloatWaveFormat(48000, 2))[0] - 0.5f) < 1e-6, "decodes float stereo");
        Check(Math.Abs(ToneDetector.DecodeMono(floats, new WaveFormatExtensible(48000, 32, 2))[0] - 0.5f) < 1e-6, "treats 32-bit extensible capture formats as float");

        // Exclusive-mode PCM encoding
        var out16 = new byte[8];
        MicFeed.PcmSink.Write([1f, -1f, 0.5f, 2f], out16, 16);
        Check(BitConverter.ToInt16(out16, 0) == short.MaxValue && BitConverter.ToInt16(out16, 2) == -short.MaxValue
            && BitConverter.ToInt16(out16, 4) == 16384 && BitConverter.ToInt16(out16, 6) == short.MaxValue, "encodes and clamps 16-bit PCM");
        var out24 = new byte[6];
        MicFeed.PcmSink.Write([0.5f, -1f], out24, 24);
        int first = out24[0] | out24[1] << 8 | (sbyte)out24[2] << 16, second = out24[3] | out24[4] << 8 | (sbyte)out24[5] << 16;
        Check(first == 4194304 && second == -8388607, "encodes 24-bit PCM");
        var sink = new MicFeed.PcmSink(new SignalSource([0.25f, 0.25f, 0.25f]), new WaveFormatExtensible(48000, 16, 1));
        var bytes = new byte[10];
        Check(sink.Read(bytes, 0, 10) == 6, "a sink returns only the samples its source produced");

        // Verdicts
        RoutingCheckResult Result(string[] mics, string[] leaks, string? defaultMic) =>
            new(DateTimeOffset.UnixEpoch, "CABLE Input (VB-Audio Virtual Cable)", "exclusive", "48000 Hz, 16-bit, 2 ch", mics, leaks, [], defaultMic, defaultMic);
        const string cable = "CABLE Output (VB-Audio Virtual Cable)";
        var good = Result([cable], [], cable);
        Check(good.Passed && good.DefaultMicReached && !good.Summary.Contains("Warning"), "mic-only routing passes without warnings");
        var leak = Result([cable], ["CABLE Input (VB-Audio Virtual Cable)"], cable);
        Check(!leak.Passed && leak.Summary.Contains("Leak: CABLE Input"), "a loopback that hears the tone fails the check");
        var silent = Result([], [], cable);
        Check(!silent.Passed && silent.Summary.Contains("No microphone"), "no microphone fails the check");
        var otherDefault = Result([cable], [], "Microphone Array");
        Check(otherDefault.Passed && !otherDefault.DefaultMicReached && otherDefault.Summary.Contains("default microphone is Microphone Array"),
            "a different default microphone passes with a warning");
        var json = leak.ToJson();
        Check(json["passed"]!.GetValue<bool>() == false && json["loopbackLeaks"]!.AsArray().Count == 1 && json["mode"]!.GetValue<string>() == "exclusive",
            "results serialize for ground truth and the API");

        // Exclusive mode applies only to virtual cables
        Check(new AudioDevice("", "CABLE Input (VB-Audio Virtual Cable)").IsVirtualCable && !new AudioDevice("", "Speakers (Realtek)").IsVirtualCable,
            "virtual cables are told apart from speakers");

        NetworkFallbackChecks().GetAwaiter().GetResult();

        Console.WriteLine(failures == 0 ? "All routing tests passed." : $"{failures} routing test(s) failed.");
        return failures == 0 ? 0 : 1;
    }

    static async Task NetworkFallbackChecks()
    {
        static HttpRequestException Tls() => new(HttpRequestError.SecureConnectionError, "The SSL connection could not be established", new IOException("reset"));

        // A TLS reset on a host with IPv6 switches it to IPv4 and retries once with the same body.
        var inner = new ScriptedHandler(Tls());
        using (var client = new HttpClient(new IPv4FallbackHandler(inner, (_, _) => Task.FromResult(true))))
        {
            var response = await client.PostAsync("https://fallback.example/api/v1/bot/", new StringContent("{\"a\":1}", System.Text.Encoding.UTF8, "application/json"));
            Check(response.StatusCode == System.Net.HttpStatusCode.OK, "retries a TLS reset and succeeds");
            Check(inner.Calls == 2, "retries exactly once");
            Check(inner.Bodies[1] == "{\"a\":1}" && inner.ContentTypes[1] == "application/json; charset=utf-8", "the retry carries the same body and content type");
            Check(NetworkHttp.IPv4OnlyHosts.Contains("fallback.example"), "marks the host IPv4-only");
            await client.GetAsync("https://fallback.example/next");
            Check(inner.Calls == 3, "later requests to that host go straight through");
        }

        // No IPv6 addresses: nothing to fall back from, so the error surfaces.
        var noV6 = new ScriptedHandler(Tls());
        using (var client = new HttpClient(new IPv4FallbackHandler(noV6, (_, _) => Task.FromResult(false))))
        {
            var threw = false;
            try { await client.GetAsync("https://v4only.example/"); } catch (HttpRequestException) { threw = true; }
            Check(threw && noV6.Calls == 1 && !NetworkHttp.IPv4OnlyHosts.Contains("v4only.example"), "does not retry hosts without IPv6");
        }

        // Errors after the request may have reached the server are never retried.
        var late = new ScriptedHandler(new HttpRequestException(HttpRequestError.ResponseEnded, "ended early"));
        using (var client = new HttpClient(new IPv4FallbackHandler(late, (_, _) => Task.FromResult(true))))
        {
            var threw = false;
            try { await client.PostAsync("https://late.example/", new StringContent("x")); } catch (HttpRequestException) { threw = true; }
            Check(threw && late.Calls == 1, "does not retry a failure after the request was sent");
        }

        // A second failure after falling back surfaces instead of looping.
        var twice = new ScriptedHandler(Tls(), Tls());
        using (var client = new HttpClient(new IPv4FallbackHandler(twice, (_, _) => Task.FromResult(true))))
        {
            var threw = false;
            try { await client.GetAsync("https://twice.example/"); } catch (HttpRequestException) { threw = true; }
            Check(threw && twice.Calls == 2, "gives up after one IPv4 retry");
        }

        using var real = NetworkHttp.Create(TimeSpan.FromSeconds(5));
        Check(real.Timeout == TimeSpan.FromSeconds(5), "Create applies the timeout");
    }

    sealed class ScriptedHandler(params Exception[] failures) : HttpMessageHandler
    {
        public int Calls;
        public readonly List<string?> Bodies = [];
        public readonly List<string?> ContentTypes = [];
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++;
            Bodies.Add(request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken));
            ContentTypes.Add(request.Content?.Headers.ContentType?.ToString());
            if (Calls <= failures.Length) throw failures[Calls - 1];
            return new HttpResponseMessage(System.Net.HttpStatusCode.OK);
        }
    }

    sealed class SignalSource(float[] samples) : ISampleProvider
    {
        private int position;
        public WaveFormat WaveFormat { get; } = WaveFormat.CreateIeeeFloatWaveFormat(48000, 1);
        public int Read(float[] buffer, int offset, int count)
        {
            int n = Math.Min(count, samples.Length - position);
            Array.Copy(samples, position, buffer, offset, n);
            position += n;
            return n;
        }
    }
}
