using System.Runtime.InteropServices;
using System.Windows.Threading;
using NAudio.CoreAudioApi;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;

namespace BotSpeaker;

/// <summary>
/// The single output stream every local voice plays through. All local playback (the Speak page, CLI
/// requests, and local meeting seats) mixes into one stream on the selected device instead of each clip
/// opening its own.
///
/// On a virtual cable the stream is opened in WASAPI exclusive mode. Windows loopback capture only sees
/// the shared-mode mix, so an exclusive stream reaches the cable's capture side (the meeting app's
/// microphone) without appearing in any recorder's "system audio" loopback of the cable's render side.
/// Without this, a notetaker that loopback-captures every output endpoint hears the local speaker on
/// both its microphone and its system channel. Exclusive mode allows only one stream per device, which
/// is why everything shares this mixer.
/// </summary>
public sealed class MicFeed
{
    /// <summary>A clip attached to the feed. <see cref="MicFeed.Remove"/> detaches it early.</summary>
    public sealed class Input
    {
        internal Input(ISampleProvider source, Action<Exception?> ended) { Source = source; Ended = ended; }
        internal ISampleProvider Source { get; }
        internal Action<Exception?> Ended { get; }
        internal ISampleProvider? Chain;
    }

    private const int ExclusiveLatencyMs = 50;
    private const int SharedLatencyMs = 100;
    private const int AudclntEDeviceInUse = unchecked((int)0x8889000A);
    private const int AudclntEExclusiveModeNotAllowed = unchecked((int)0x8889000E);
    private const int AudclntEUnsupportedFormat = unchecked((int)0x88890008);

    private readonly Dispatcher _dispatcher;
    private readonly object _gate = new();
    private readonly List<Input> _inputs = [];
    private string _deviceId = "";
    private bool _exclusivePreferred = true;
    private int _leases;
    private MMDevice? _device;
    private WasapiOut? _output;
    private MixingSampleProvider? _mixer;
    private int _openGeneration;

    public MicFeed(Dispatcher? dispatcher = null) => _dispatcher = dispatcher ?? Dispatcher.CurrentDispatcher;

    /// <summary>Raised on the dispatcher whenever the open stream, its mode, or its format changes.</summary>
    public event Action? StateChanged;

    public bool IsOpen { get { lock (_gate) return _output is not null; } }

    /// <summary>The share mode of the open stream, or null while closed.</summary>
    public AudioClientShareMode? ActiveMode { get; private set; }

    /// <summary>The device format of the open stream, e.g. "48000 Hz, 16-bit, 2 ch", or null while closed.</summary>
    public string? ActiveFormat { get; private set; }

    public string DeviceId { get { lock (_gate) return _deviceId; } }

    /// <summary>Whether exclusive mode is wanted on virtual cables. Physical outputs always play shared,
    /// so the Speak page never locks other apps out of real speakers.</summary>
    public bool ExclusivePreferred
    {
        get { lock (_gate) return _exclusivePreferred; }
        set
        {
            lock (_gate)
            {
                if (_exclusivePreferred == value) return;
                _exclusivePreferred = value;
            }
            Reopen();
        }
    }

    /// <summary>The mode <paramref name="deviceName"/> would open in.</summary>
    public bool WouldUseExclusive(string deviceName) =>
        ExclusivePreferred && new AudioDevice("", deviceName).IsVirtualCable;

    public void SelectDevice(string deviceId)
    {
        lock (_gate)
        {
            if (_deviceId == deviceId) return;
            _deviceId = deviceId;
        }
        Reopen();
    }

    /// <summary>
    /// Keeps the stream open until the returned handle is disposed, so a meeting owns the device for its
    /// whole length and a busy or locked device fails before the first turn instead of mid-meeting.
    /// </summary>
    public IDisposable Hold()
    {
        lock (_gate) _leases++;
        try { EnsureOpen(); }
        catch
        {
            lock (_gate) _leases--;
            CloseIfIdle();
            throw;
        }
        return new Lease(this);
    }

    private sealed class Lease(MicFeed feed) : IDisposable
    {
        private int _disposed;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 1) return;
            lock (feed._gate) feed._leases--;
            feed.CloseIfIdle();
        }
    }

    /// <summary>
    /// Mixes <paramref name="source"/> into the feed, opening the device if needed. <paramref name="ended"/>
    /// runs on the dispatcher once the source runs dry (null) or the device fails (the exception). It does
    /// not run after <see cref="Remove"/>.
    /// </summary>
    public Input Add(ISampleProvider source, Action<Exception?> ended)
    {
        var input = new Input(source, ended);
        lock (_gate) _inputs.Add(input);
        try
        {
            EnsureOpen();
            Attach(input);
        }
        catch
        {
            lock (_gate) _inputs.Remove(input);
            CloseIfIdle();
            throw;
        }
        return input;
    }

    public void Remove(Input? input)
    {
        if (input is null) return;
        MixingSampleProvider? mixer;
        ISampleProvider? chain;
        lock (_gate)
        {
            if (!_inputs.Remove(input)) return;
            mixer = _mixer;
            chain = input.Chain;
            input.Chain = null;
        }
        if (mixer is not null && chain is not null) mixer.RemoveMixerInput(chain);
        CloseIfIdle();
    }

    private void Attach(Input input)
    {
        MixingSampleProvider? mixer;
        lock (_gate) mixer = _mixer;
        if (mixer is null) return;
        var chain = Convert(input.Source, mixer.WaveFormat);
        lock (_gate)
        {
            if (!_inputs.Contains(input) || _mixer != mixer) return;
            input.Chain = chain;
        }
        // Never call into the mixer while holding _gate: the mixer raises MixerInputEnded from the audio
        // thread while holding its own lock.
        mixer.AddMixerInput(chain);
    }

    private static ISampleProvider Convert(ISampleProvider source, WaveFormat target)
    {
        var provider = source;
        if (provider.WaveFormat.Encoding != WaveFormatEncoding.IeeeFloat)
            throw new AppException("Local audio must be decoded to floating-point samples before playback.");
        if (provider.WaveFormat.Channels == 2 && target.Channels == 1)
            provider = new StereoToMonoSampleProvider(provider) { LeftVolume = 0.5f, RightVolume = 0.5f };
        if (provider.WaveFormat.SampleRate != target.SampleRate)
            provider = new WdlResamplingSampleProvider(provider, target.SampleRate);
        if (provider.WaveFormat.Channels == 1 && target.Channels == 2)
            provider = new MonoToStereoSampleProvider(provider);
        if (provider.WaveFormat.Channels != target.Channels)
            throw new AppException($"Cannot play {provider.WaveFormat.Channels}-channel audio on a {target.Channels}-channel output.");
        return provider;
    }

    private void EnsureOpen()
    {
        lock (_gate)
        {
            if (_output is not null) return;
            OpenLocked();
        }
        RaiseStateChanged();
    }

    private void OpenLocked()
    {
        var device = AudioDeviceManager.Device(_deviceId)
            ?? throw new AppException("The selected audio device is no longer available.");
        try
        {
            if (device.State != DeviceState.Active) throw new AppException("The selected audio device is no longer available.");
            bool exclusive = _exclusivePreferred && new AudioDevice(device.ID, device.FriendlyName).IsVirtualCable;
            WaveFormat deviceFormat;
            using (var client = device.AudioClient)
            {
                deviceFormat = exclusive
                    ? NegotiateExclusiveFormat(client) ?? throw new AppException(
                        $"{device.FriendlyName} accepts no 16- or 24-bit PCM format in exclusive mode. Turn off \"Keep local speech off system audio\" in Settings to play it in shared mode.")
                    : client.MixFormat;
            }

            var mixer = new MixingSampleProvider(WaveFormat.CreateIeeeFloatWaveFormat(deviceFormat.SampleRate, deviceFormat.Channels))
            {
                // Silence keeps the stream (and with it exclusive ownership) alive between clips.
                ReadFully = true,
            };
            int generation = ++_openGeneration;
            mixer.MixerInputEnded += (_, e) => _dispatcher.BeginInvoke(() => OnMixerInputEnded(generation, e.SampleProvider));

            IWaveProvider sink = exclusive ? new PcmSink(mixer, deviceFormat) : new SampleToWaveProvider(mixer);
            var output = new WasapiOut(device, exclusive ? AudioClientShareMode.Exclusive : AudioClientShareMode.Shared,
                useEventSync: true, latency: exclusive ? ExclusiveLatencyMs : SharedLatencyMs);
            try
            {
                output.Init(sink);
            }
            catch (COMException error)
            {
                output.Dispose();
                throw OpenFailure(error, device.FriendlyName, exclusive);
            }
            output.PlaybackStopped += (_, e) => _dispatcher.BeginInvoke(() => OnPlaybackStopped(generation, e.Exception));
            output.Play();

            _device = device;
            _output = output;
            _mixer = mixer;
            ActiveMode = exclusive ? AudioClientShareMode.Exclusive : AudioClientShareMode.Shared;
            ActiveFormat = $"{deviceFormat.SampleRate} Hz, {deviceFormat.BitsPerSample}-bit, {deviceFormat.Channels} ch";
            device = null!;
        }
        finally
        {
            device?.Dispose();
        }
    }

    private static AppException OpenFailure(COMException error, string deviceName, bool exclusive) => error.HResult switch
    {
        AudclntEDeviceInUse => new AppException(exclusive
            ? $"Another app is playing to {deviceName}, so BotSpeaker cannot take it exclusively. Close that app (or set its speaker to a different device) and try again."
            : $"{deviceName} is in use by another app in exclusive mode."),
        AudclntEExclusiveModeNotAllowed => new AppException(
            $"Windows blocks exclusive use of {deviceName}. In Sound settings, open {deviceName} → Properties → Advanced and turn on \"Allow applications to take exclusive control of this device\"."),
        AudclntEUnsupportedFormat => new AppException($"{deviceName} rejected BotSpeaker's audio format."),
        _ => new AppException($"Could not open {deviceName}: {error.Message}"),
    };

    /// <summary>The first PCM format the device accepts in exclusive mode, preferring 48 kHz stereo 16-bit.</summary>
    internal static WaveFormat? NegotiateExclusiveFormat(AudioClient client)
    {
        foreach (var rate in new[] { 48000, 44100, 96000 })
            foreach (var bits in new[] { 16, 24 })
                foreach (var channels in new[] { 2, 1 })
                {
                    var format = new WaveFormatExtensible(rate, bits, channels);
                    try
                    {
                        if (client.IsFormatSupported(AudioClientShareMode.Exclusive, format)) return format;
                    }
                    catch (COMException) { }
                }
        return null;
    }

    private void OnMixerInputEnded(int generation, ISampleProvider chain)
    {
        Input? input;
        lock (_gate)
        {
            if (generation != _openGeneration) return;
            input = _inputs.FirstOrDefault(i => ReferenceEquals(i.Chain, chain));
            if (input is null) return;
            _inputs.Remove(input);
            input.Chain = null;
        }
        input.Ended(null);
        CloseIfIdle();
    }

    private void OnPlaybackStopped(int generation, Exception? error)
    {
        List<Input> failed;
        lock (_gate)
        {
            if (generation != _openGeneration) return;
            failed = [.. _inputs];
            _inputs.Clear();
            CloseLocked();
        }
        RaiseStateChanged();
        var reason = error ?? new AppException("The audio output stopped unexpectedly.");
        foreach (var input in failed) input.Ended(reason);
    }

    private void CloseIfIdle()
    {
        lock (_gate)
        {
            if (_output is null || _inputs.Count > 0 || _leases > 0) return;
            CloseLocked();
        }
        RaiseStateChanged();
    }

    /// <summary>Reopens on the current device and mode, carrying attached inputs over at their positions.</summary>
    private void Reopen()
    {
        List<Input> carried;
        bool wanted;
        lock (_gate)
        {
            wanted = _output is not null || _inputs.Count > 0 || _leases > 0;
            CloseLocked();
            carried = [.. _inputs];
            foreach (var input in carried) input.Chain = null;
        }
        if (wanted)
        {
            try
            {
                EnsureOpen();
                foreach (var input in carried) Attach(input);
            }
            catch (Exception error)
            {
                lock (_gate) _inputs.RemoveAll(carried.Contains);
                foreach (var input in carried) input.Ended(error);
            }
        }
        RaiseStateChanged();
    }

    private void CloseLocked()
    {
        _openGeneration++;
        var output = _output;
        var device = _device;
        _output = null;
        _device = null;
        _mixer = null;
        ActiveMode = null;
        ActiveFormat = null;
        if (output is not null)
        {
            try { output.Stop(); } catch (Exception) { }
            output.Dispose();
        }
        device?.Dispose();
    }

    private void RaiseStateChanged()
    {
        if (StateChanged is { } handler) _dispatcher.BeginInvoke(handler);
    }

    /// <summary>Converts the float mix to the integer PCM format an exclusive stream needs.</summary>
    internal sealed class PcmSink(ISampleProvider source, WaveFormat format) : IWaveProvider
    {
        private float[] _buffer = [];
        public WaveFormat WaveFormat { get; } = format;

        public int Read(byte[] buffer, int offset, int count)
        {
            int bytesPerSample = WaveFormat.BitsPerSample / 8;
            int samples = count / bytesPerSample;
            if (_buffer.Length < samples) _buffer = new float[samples];
            int read = source.Read(_buffer, 0, samples);
            Write(_buffer.AsSpan(0, read), buffer.AsSpan(offset), WaveFormat.BitsPerSample);
            return read * bytesPerSample;
        }

        internal static void Write(ReadOnlySpan<float> samples, Span<byte> destination, int bits)
        {
            for (int i = 0; i < samples.Length; i++)
            {
                float clamped = Math.Clamp(samples[i], -1f, 1f);
                if (bits == 16)
                {
                    short value = (short)Math.Round(clamped * short.MaxValue);
                    destination[i * 2] = (byte)value;
                    destination[i * 2 + 1] = (byte)(value >> 8);
                }
                else
                {
                    int value = (int)Math.Round(clamped * 8388607);
                    destination[i * 3] = (byte)value;
                    destination[i * 3 + 1] = (byte)(value >> 8);
                    destination[i * 3 + 2] = (byte)(value >> 16);
                }
            }
        }
    }
}
