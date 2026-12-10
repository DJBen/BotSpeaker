using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using NAudio.CoreAudioApi;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;

namespace BotSpeaker;

/// <summary>What one routing check found. <see cref="Passed"/> means local speech reaches a microphone and no
/// output loopback, so a notetaker records it only on its microphone channel.</summary>
public sealed record RoutingCheckResult(
    DateTimeOffset CheckedAt,
    string Output,
    string? Mode,
    string? Format,
    IReadOnlyList<string> MicsReached,
    IReadOnlyList<string> LoopbackLeaks,
    IReadOnlyList<string> Unavailable,
    string? DefaultMic,
    string? DefaultCommunicationsMic)
{
    public bool Passed => MicsReached.Count > 0 && LoopbackLeaks.Count == 0;

    /// <summary>Apps that record "the default microphone" (Wispr Flow's default) hear local speech.</summary>
    public bool DefaultMicReached => DefaultMic is not null && MicsReached.Contains(DefaultMic);

    public string Summary
    {
        get
        {
            var lines = new List<string>();
            if (MicsReached.Count == 0)
                lines.Add($"No microphone heard the test tone. Check that {Output} is a virtual cable and its capture side is enabled.");
            else
                lines.Add($"Microphone: {string.Join(", ", MicsReached)} heard the test tone.");
            if (LoopbackLeaks.Count > 0)
                lines.Add($"Leak: {string.Join(", ", LoopbackLeaks)} also carried it, so a notetaker's system audio would include local speech. " +
                    (Mode == "exclusive" ? "Something else is routing the cable to an output." : "Turn on \"Keep local speech off system audio\" in Settings."));
            else
                lines.Add("No output loopback carried it.");
            if (MicsReached.Count > 0 && !DefaultMicReached)
                lines.Add($"Warning: the Windows default microphone is {DefaultMic ?? "unset"}, so apps recording the default microphone (such as Wispr Flow) will not hear local speech.");
            return string.Join("\n", lines);
        }
    }

    public JsonObject ToJson() => new()
    {
        ["checkedAt"] = CheckedAt.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'"),
        ["passed"] = Passed,
        ["output"] = Output,
        ["mode"] = Mode,
        ["format"] = Format,
        ["micsReached"] = Strings(MicsReached),
        ["loopbackLeaks"] = Strings(LoopbackLeaks),
        ["unavailable"] = Strings(Unavailable),
        ["defaultMic"] = DefaultMic,
        ["defaultCommunicationsMic"] = DefaultCommunicationsMic,
        ["defaultMicReached"] = DefaultMicReached,
        ["summary"] = Summary,
    };

    private static JsonArray Strings(IEnumerable<string> values) => new(values.Select(v => (JsonNode?)JsonValue.Create(v)).ToArray());
}

/// <summary>
/// Plays a short tone through the <see cref="MicFeed"/> while listening on every active microphone and on a
/// loopback of every active output, the same endpoints a notetaker can record. Loopbacks Windows refuses to
/// open (for example VB-CABLE's 16-channel input) are reported as unavailable: no recorder can capture them.
/// The tone also reaches any call that uses the cable as its microphone.
/// </summary>
public static class RoutingCheck
{
    public const double ToneHz = 1000;
    private static readonly TimeSpan Lead = TimeSpan.FromMilliseconds(300);
    private static readonly TimeSpan ToneLength = TimeSpan.FromMilliseconds(500);
    private static readonly TimeSpan Tail = TimeSpan.FromMilliseconds(600);

    private sealed class Listener(string name, bool isLoopback, IWaveIn capture) : IDisposable
    {
        private readonly List<float> _samples = [];
        public string Name { get; } = name;
        public bool IsLoopback { get; } = isLoopback;
        public bool Failed { get; private set; }
        public int SampleRate => capture.WaveFormat.SampleRate;

        public void Start()
        {
            var format = capture.WaveFormat;
            capture.DataAvailable += (_, e) =>
            {
                var mono = ToneDetector.DecodeMono(e.Buffer.AsSpan(0, e.BytesRecorded), format);
                lock (_samples) _samples.AddRange(mono);
            };
            capture.RecordingStopped += (_, e) => { if (e.Exception is not null) Failed = true; };
            capture.StartRecording();
        }

        public float[] Samples { get { lock (_samples) return [.. _samples]; } }
        public void Stop() { try { capture.StopRecording(); } catch (Exception) { } }
        public void Dispose() => capture.Dispose();
    }

    public static async Task<RoutingCheckResult> RunAsync(MicFeed feed, string outputName, CancellationToken token = default)
    {
        var listeners = new List<Listener>();
        var unavailable = new List<string>();
        string? defaultMic, defaultCommunicationsMic;
        using (var enumerator = new MMDeviceEnumerator())
        {
            defaultMic = DefaultName(enumerator, Role.Console);
            defaultCommunicationsMic = DefaultName(enumerator, Role.Communications);
            foreach (var (flow, loopback) in new[] { (DataFlow.Capture, false), (DataFlow.Render, true) })
            {
                foreach (var device in enumerator.EnumerateAudioEndPoints(flow, DeviceState.Active))
                {
                    var name = device.FriendlyName;
                    Listener? listener = null;
                    try
                    {
                        listener = new Listener(name, loopback, loopback ? new WasapiLoopbackCapture(device) : new WasapiCapture(device));
                        listener.Start();
                        listeners.Add(listener);
                    }
                    catch (Exception)
                    {
                        listener?.Dispose();
                        unavailable.Add(name);
                    }
                }
            }
        }

        string? mode = null, format = null;
        try
        {
            await Task.Delay(Lead, token);
            var played = new TaskCompletionSource<Exception?>(TaskCreationOptions.RunContinuationsAsynchronously);
            var tone = new SignalGenerator(48000, 1) { Type = SignalGeneratorType.Sin, Frequency = ToneHz, Gain = 0.125 }.Take(ToneLength);
            var input = feed.Add(tone, error => played.TrySetResult(error));
            mode = feed.ActiveMode?.ToString().ToLowerInvariant();
            format = feed.ActiveFormat;
            using (token.Register(() => { feed.Remove(input); played.TrySetCanceled(token); }))
            {
                if (await played.Task is Exception error) throw new AppException($"The test tone could not play: {error.Message}");
            }
            await Task.Delay(Tail, token);
        }
        finally
        {
            foreach (var listener in listeners) listener.Stop();
        }

        var micsReached = new List<string>();
        var leaks = new List<string>();
        foreach (var listener in listeners)
        {
            if (listener.Failed) { unavailable.Add(listener.Name); continue; }
            if (!ToneDetector.Contains(listener.Samples, listener.SampleRate, ToneHz)) continue;
            (listener.IsLoopback ? leaks : micsReached).Add(listener.Name);
        }
        foreach (var listener in listeners) listener.Dispose();
        return new RoutingCheckResult(DateTimeOffset.UtcNow, outputName, mode, format, micsReached, leaks, unavailable, defaultMic, defaultCommunicationsMic);
    }

    private static string? DefaultName(MMDeviceEnumerator enumerator, Role role)
    {
        try
        {
            if (!enumerator.HasDefaultAudioEndpoint(DataFlow.Capture, role)) return null;
            using var device = enumerator.GetDefaultAudioEndpoint(DataFlow.Capture, role);
            return device.FriendlyName;
        }
        catch (COMException) { return null; }
    }
}

/// <summary>Finds a steady sine tone in captured audio. Pure functions, so the detector is testable offline.</summary>
public static class ToneDetector
{
    private const double MinimumRms = 0.001;          // -60 dBFS
    private const double MinimumToneShare = 0.6;      // share of block power at the tone frequency
    private const int MinimumConsecutiveBlocks = 5;   // 100 ms of 20 ms blocks

    public static bool Contains(ReadOnlySpan<float> samples, int sampleRate, double frequency)
    {
        int block = Math.Max(1, sampleRate / 50);
        int run = 0;
        for (int start = 0; start + block <= samples.Length; start += block)
        {
            var slice = samples.Slice(start, block);
            double energy = 0;
            foreach (var s in slice) energy += s * s;
            double meanPower = energy / block;
            bool tone = Math.Sqrt(meanPower) >= MinimumRms && TonePower(slice, sampleRate, frequency) / meanPower >= MinimumToneShare;
            run = tone ? run + 1 : 0;
            if (run >= MinimumConsecutiveBlocks) return true;
        }
        return false;
    }

    /// <summary>Mean power at <paramref name="frequency"/> (Goertzel), on the same scale as mean sample power.</summary>
    public static double TonePower(ReadOnlySpan<float> samples, int sampleRate, double frequency)
    {
        double coefficient = 2 * Math.Cos(2 * Math.PI * frequency / sampleRate);
        double s1 = 0, s2 = 0;
        foreach (var x in samples)
        {
            double s0 = x + coefficient * s1 - s2;
            s2 = s1;
            s1 = s0;
        }
        double magnitudeSquared = s1 * s1 + s2 * s2 - coefficient * s1 * s2;
        double amplitude = 2 * Math.Sqrt(Math.Max(magnitudeSquared, 0)) / samples.Length;
        return amplitude * amplitude / 2;
    }

    /// <summary>Averages all channels of a WASAPI buffer (float or 16/24/32-bit PCM) to mono floats.</summary>
    public static float[] DecodeMono(ReadOnlySpan<byte> bytes, WaveFormat format)
    {
        int channels = Math.Max(1, format.Channels);
        int bytesPerSample = format.BitsPerSample / 8;
        if (bytesPerSample == 0) return [];
        int frames = bytes.Length / (bytesPerSample * channels);
        bool isFloat = format.Encoding == WaveFormatEncoding.IeeeFloat
            || format is WaveFormatExtensible extensible && extensible.SubFormat == NAudio.Dmo.AudioMediaSubtypes.MEDIASUBTYPE_IEEE_FLOAT;
        var mono = new float[frames];
        for (int frame = 0; frame < frames; frame++)
        {
            double sum = 0;
            for (int channel = 0; channel < channels; channel++)
            {
                var at = bytes.Slice((frame * channels + channel) * bytesPerSample, bytesPerSample);
                sum += (isFloat, bytesPerSample) switch
                {
                    (true, 4) => BitConverter.ToSingle(at),
                    (true, 8) => BitConverter.ToDouble(at),
                    (false, 2) => BitConverter.ToInt16(at) / 32768.0,
                    (false, 3) => ((at[2] << 24) | (at[1] << 16) | (at[0] << 8)) / 2147483648.0,
                    (false, 4) => BitConverter.ToInt32(at) / 2147483648.0,
                    _ => 0,
                };
            }
            mono[frame] = (float)(sum / channels);
        }
        return mono;
    }
}

/// <summary>Makes a capture endpoint the Windows default microphone, through the shell's IPolicyConfig.</summary>
public static class DefaultMicrophone
{
    [ComImport, Guid("870af99c-171d-4f9e-af0d-e63df40c2bc9")]
    private class PolicyConfigClient { }

    // Undocumented but stable since Windows 7; only SetDefaultEndpoint is called, earlier slots keep vtable order.
    [ComImport, Guid("f8679f50-850a-41cf-9c72-430f290290c8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPolicyConfig
    {
        void GetMixFormat(); void GetDeviceFormat(); void ResetDeviceFormat(); void SetDeviceFormat();
        void GetProcessingPeriod(); void SetProcessingPeriod(); void GetShareMode(); void SetShareMode();
        void GetPropertyValue(); void SetPropertyValue();
        [PreserveSig] int SetDefaultEndpoint([MarshalAs(UnmanagedType.LPWStr)] string deviceId, Role role);
        void SetEndpointVisibility();
    }

    /// <summary>Sets the default (console and multimedia) microphone; the communications default is left alone.</summary>
    public static string Set(string nameOrId)
    {
        using var enumerator = new MMDeviceEnumerator();
        var devices = enumerator.EnumerateAudioEndPoints(DataFlow.Capture, DeviceState.Active).ToList();
        try
        {
            var device = devices.FirstOrDefault(d => d.ID == nameOrId)
                ?? devices.FirstOrDefault(d => string.Equals(d.FriendlyName, nameOrId, StringComparison.OrdinalIgnoreCase))
                ?? devices.FirstOrDefault(d => d.FriendlyName.Contains(nameOrId, StringComparison.OrdinalIgnoreCase))
                ?? throw new AppException($"No microphone matches \"{nameOrId}\".");
            var policy = (IPolicyConfig)new PolicyConfigClient();
            try
            {
                foreach (var role in new[] { Role.Console, Role.Multimedia })
                {
                    int hr = policy.SetDefaultEndpoint(device.ID, role);
                    if (hr != 0) throw new AppException($"Windows refused to make {device.FriendlyName} the default microphone (0x{hr:X8}).");
                }
            }
            finally { Marshal.ReleaseComObject(policy); }
            return device.FriendlyName;
        }
        finally
        {
            foreach (var d in devices) d.Dispose();
        }
    }
}
