using System.ComponentModel;
using System.Runtime.CompilerServices;

namespace BotSpeaker;

/// <summary>Application state and orchestration — the Windows counterpart of the macOS AppModel.</summary>
public sealed class AppModel : INotifyPropertyChanged
{
    private RecallController? _recall;
    public RecallController Recall => _recall ??= new(this);

    public event PropertyChangedEventHandler? PropertyChanged;

    private string _text = "";
    public string Text { get => _text; private set => Set(ref _text, value); }

    private string _selectedScriptId = "";
    public string SelectedScriptId { get => _selectedScriptId; private set => Set(ref _selectedScriptId, value); }

    private bool _isGenerating;
    public bool IsGenerating { get => _isGenerating; private set => Set(ref _isGenerating, value); }

    private string? _errorMessage;
    public string? ErrorMessage { get => _errorMessage; set => Set(ref _errorMessage, value); }

    private bool _hasApiKey;
    public bool HasApiKey { get => _hasApiKey; private set => Set(ref _hasApiKey, value); }

    private List<ElevenLabsVoice> _voices = [];
    public List<ElevenLabsVoice> Voices { get => _voices; private set => Set(ref _voices, value); }

    private bool _isLoadingVoices;
    public bool IsLoadingVoices { get => _isLoadingVoices; private set => Set(ref _isLoadingVoices, value); }

    private string? _voiceLoadError;
    public string? VoiceLoadError { get => _voiceLoadError; private set => Set(ref _voiceLoadError, value); }

    private bool _isRemoteControlled;
    public bool IsRemoteControlled { get => _isRemoteControlled; private set => Set(ref _isRemoteControlled, value); }

    private string _remoteControlStatus = "";
    public string RemoteControlStatus { get => _remoteControlStatus; private set => Set(ref _remoteControlStatus, value); }

    private bool _isHostingMeeting;
    /// <summary>
    /// True while this PC hosts a meeting. The host keeps its composer: Play
    /// routes through the ad hoc speech queue so scripted turns keep priority.
    /// </summary>
    public bool IsHostingMeeting { get => _isHostingMeeting; private set => Set(ref _isHostingMeeting, value); }

    private bool _isHostedMeetingInProgress;
    /// <summary>
    /// True while the hosted meeting is running or paused, when scripted turns
    /// own this PC's output.
    /// </summary>
    public bool IsHostedMeetingInProgress { get => _isHostedMeetingInProgress; private set => Set(ref _isHostedMeetingInProgress, value); }

    /// <summary>
    /// Whether the composer's local playback controls are unavailable: a
    /// paired attendee is always locked, and a host is locked only while its
    /// orchestrated meeting is running or paused.
    /// </summary>
    private bool recallHostActive;
    public bool IsRecallHostActive {
        get => recallHostActive;
        set { recallHostActive = value; Notify(nameof(IsLocalPlaybackLocked)); Notify(nameof(LocalPlaybackLockReason)); }
    }
    public IRecallMeetingSpeech CreateLocalMeetingSpeech(Func<string, System.Text.Json.Nodes.JsonObject, Task<System.Text.Json.Nodes.JsonObject>> remote, CancellationToken token, bool usesRecall = true)
        => new LocalMeetingSpeech(this, remote, token, usesRecall);
    public bool IsLocalPlaybackLocked => IsRecallHostActive || IsRemoteControlled && (!IsHostingMeeting || IsHostedMeetingInProgress);

    public string? LocalPlaybackLockReason
    {
        get
        {
            if (!IsLocalPlaybackLocked) return null;
            if (IsRecallHostActive) return "Local playback resumes when the Recall meeting ends.";
            return IsHostingMeeting
                ? "Local playback resumes when the orchestrated meeting ends. Use Speak to queue ad hoc text."
                : "Playback is controlled by the meeting host.";
        }
    }

    /// <summary>
    /// Plays composer text on this PC through the orchestration controller's
    /// ad hoc speech queue while hosting.
    /// </summary>
    public Func<string, Task>? HostedLocalSpeechHandler { get; set; }

    /// <summary>The one output stream all local speech mixes into; see <see cref="MicFeed"/>.</summary>
    public MicFeed Feed { get; }
    public AudioPlaybackController Player { get; }

    /// <summary>The most recent routing check on this PC, from Settings, the CLI, or a local meeting.</summary>
    public RoutingCheckResult? LastRoutingCheck { get => _lastRoutingCheck; private set => Set(ref _lastRoutingCheck, value); }
    private RoutingCheckResult? _lastRoutingCheck;

    /// <summary>Plays a short tone through the feed and reports which microphones and loopbacks heard it.</summary>
    public async Task<RoutingCheckResult> CheckRoutingAsync(CancellationToken token = default)
    {
        if (string.IsNullOrEmpty(SelectedDeviceId)) throw new AppException("Choose an audio output in Settings.");
        Player.SelectOutputDevice(SelectedDeviceId);
        var result = await RoutingCheck.RunAsync(Feed, SelectedDeviceName, token);
        LastRoutingCheck = result;
        return result;
    }

    /// <summary>Whether local speech on a virtual cable plays in exclusive mode so loopback recorders cannot see it.</summary>
    public bool ExclusiveMicFeed
    {
        get => Settings.ExclusiveMicFeed;
        set
        {
            Settings.ExclusiveMicFeed = value;
            Settings.Save();
            Feed.ExclusivePreferred = value;
            Notify();
            Notify(nameof(MicFeedDescription));
        }
    }

    /// <summary>How local speech reaches the selected output, for Settings and status.</summary>
    public string MicFeedDescription
    {
        get
        {
            var name = SelectedDeviceName;
            if (!SelectedDeviceAvailable) return "No output selected.";
            var mode = Feed.WouldUseExclusive(name) ? "exclusive" : "shared";
            var open = Feed.ActiveFormat is string format ? $" Open: {Feed.ActiveMode?.ToString().ToLowerInvariant()}, {format}." : "";
            return $"Local speech plays to {name} in {mode} mode.{open}";
        }
    }
    public AudioDeviceManager Devices { get; } = new();
    public List<CustomSpeechScript> CustomScripts => Settings.CustomScripts;

    public readonly AppSettings Settings;
    private readonly CredentialStore _credentials = new();
    private readonly ElevenLabsClient _client = new();
    private CancellationTokenSource? _generationCancellation;
    private Guid _generationId = Guid.NewGuid();
    private string? _currentSpeechSignature;

    /// <summary>
    /// Raised when something other than the orchestration controller takes
    /// over or stops the player (the Stop button, the tray Stop item, Play on a
    /// script), so an in-flight ad hoc speech request can be finalized.
    /// </summary>
    public event Action? PlaybackTakenOver;

    public List<SpeechScript> BundledScripts { get; } =
        ExampleExcerpt.All.Select(e => e.SpeechScript).ToList();

    public IReadOnlyList<ExampleScenario> BundledScriptGroups => ExampleExcerpt.Scenarios;

    public List<SpeechScript> AvailableScripts =>
        BundledScripts.Concat(CustomScripts.Select(c =>
            new SpeechScript($"custom:{c.Id}", c.Title, c.Detail ?? "Custom script", c.Text, c.Id))).ToList();

    /// <summary>Built-in scripts are role templates; only named copies are playable.</summary>
    public List<SpeechScript> PlayableScripts => AvailableScripts.Where(s => s.IsCustom).ToList();

    public SpeechScript SelectedScript =>
        AvailableScripts.FirstOrDefault(s => s.Id == SelectedScriptId) ?? BundledScripts[0];

    public string VoiceId
    {
        get => Settings.VoiceId;
        set
        {
            Settings.VoiceId = value; Settings.Save();
            Notify(); Notify(nameof(SelectedVoiceName)); Notify(nameof(DefaultTemplateSpeakerName));
        }
    }

    public static readonly string[] ModelIds = ["eleven_flash_v2", "eleven_v3"];
    public string ModelId
    {
        get => ModelIds.Contains(Settings.ModelId) ? Settings.ModelId : ModelIds[0];
        set
        {
            if (!ModelIds.Contains(value)) throw new AppException("Choose eleven_flash_v2 or eleven_v3.");
            Settings.ModelId = value;
            Settings.Save();
            Notify();
        }
    }

    public string SelectedDeviceId
    {
        get => Settings.OutputDeviceId;
        set
        {
            Settings.OutputDeviceId = value;
            Settings.Save();
            Notify();
            Notify(nameof(SelectedDeviceName));
            try { Player.SelectOutputDevice(value); } catch (AppException) { }
            Notify(nameof(MicFeedDescription));
        }
    }

    public bool LoopEnabled
    {
        get => Settings.LoopEnabled;
        set { Settings.LoopEnabled = value; Settings.Save(); Player.IsLooping = value; Notify(); }
    }

    public double OutputVolume
    {
        get => Settings.OutputVolume;
        set
        {
            Settings.OutputVolume = Math.Clamp(value, 0, 1);
            Settings.Save();
            Player.Volume = (float)Settings.OutputVolume;
            Notify();
        }
    }

    public string SelectedVoiceName =>
        Voices.FirstOrDefault(v => v.Id == VoiceId)?.Name
        ?? $"Voice ID {VoiceId[..Math.Min(8, VoiceId.Length)]}…";

    /// <summary>
    /// The speaker name a role template starts with: the bare name of the selected voice, or
    /// empty until the voice catalog has loaded. Typing a name of your own overrides it.
    /// </summary>
    public string DefaultTemplateSpeakerName =>
        Voices.FirstOrDefault(v => v.Id == VoiceId)?.ShortName ?? "";

    public string SelectedDeviceName =>
        Devices.OutputDevices.FirstOrDefault(d => d.Id == SelectedDeviceId)?.Name ?? "Output unavailable";

    public bool SelectedDeviceAvailable => Devices.OutputDevices.Any(d => d.Id == SelectedDeviceId);

    public AppModel()
    {
        Settings = AppSettings.Load();
        Feed = new MicFeed { ExclusivePreferred = Settings.ExclusiveMicFeed };
        Feed.StateChanged += () => Notify(nameof(MicFeedDescription));
        Player = new AudioPlaybackController(Feed);
        Player.OutputFailed += message => ErrorMessage = message;

        // Copies created from a built-in template carry its detail text; the
        // templates were rewritten, so stale derived copies are dropped.
        if (Settings.CustomScripts.RemoveAll(c => c.Detail is not null) > 0)
        {
            Settings.Save();
        }

        var requestedId = string.IsNullOrEmpty(Settings.SelectedScriptId)
            ? BundledScripts[0].Id
            : Settings.SelectedScriptId;
        var initialScript = AvailableScripts.FirstOrDefault(s => s.Id == requestedId) ?? BundledScripts[0];
        _selectedScriptId = initialScript.Id;
        _text = initialScript.Text;
        if (initialScript.IsCustom)
        {
            Settings.LastPlayableScriptId = initialScript.Id;
            Settings.Save();
        }

        HasApiKey = !string.IsNullOrEmpty(_credentials.Read());
        Player.IsLooping = Settings.LoopEnabled;
        Player.Volume = (float)Settings.OutputVolume;
        Devices.Refresh();

        if (string.IsNullOrEmpty(SelectedDeviceId))
        {
            var cable = Devices.OutputDevices.FirstOrDefault(d => d.IsVirtualCable);
            if (cable is not null) SelectedDeviceId = cable.Id;
        }
        else
        {
            try { Player.SelectOutputDevice(SelectedDeviceId); } catch (AppException) { }
        }
    }

    public void SaveApiKey(string key)
    {
        var trimmed = key.Trim();
        if (trimmed.Length == 0) throw new AppException("Enter an ElevenLabs API key.");
        _credentials.Save(trimmed);
        HasApiKey = true;
    }

    public async Task ValidateAndSaveApiKeyAsync(string key)
    {
        var trimmed = key.Trim();
        if (trimmed.Length == 0) throw new AppException("Enter an ElevenLabs API key.");
        await _client.ValidateAsync(trimmed);
        SaveApiKey(trimmed);
        await RefreshVoicesAsync();
    }

    public void RemoveApiKey()
    {
        _credentials.Delete();
        HasApiKey = false;
        Voices = [];
        VoiceLoadError = null;
    }

    public async Task LoadVoicesIfNeededAsync()
    {
        if (Voices.Count > 0 || IsLoadingVoices) return;
        await RefreshVoicesAsync();
    }

    public void RefreshAudioDevices()
    {
        Devices.Refresh();
        Notify(nameof(SelectedDeviceName));
        Notify(nameof(SelectedDeviceAvailable));
    }

    public async Task RefreshVoicesAsync()
    {
        var apiKey = _credentials.Read();
        if (string.IsNullOrEmpty(apiKey))
        {
            Voices = [];
            VoiceLoadError = "Add an ElevenLabs API key to load voices.";
            return;
        }

        IsLoadingVoices = true;
        VoiceLoadError = null;
        try
        {
            Voices = await _client.ListVoicesAsync(apiKey);
            if (Voices.Count == 0) VoiceLoadError = "No voices are available for this ElevenLabs account.";
        }
        catch (Exception error)
        {
            VoiceLoadError = error.Message;
        }
        finally
        {
            IsLoadingVoices = false;
            Notify(nameof(SelectedVoiceName));
            Notify(nameof(DefaultTemplateSpeakerName));
        }
    }

    public void SelectScript(string id)
    {
        if (IsLocalPlaybackLocked) return;
        if (id == SelectedScriptId) return;
        var script = AvailableScripts.FirstOrDefault(s => s.Id == id);
        if (script is null) return;
        CancelGeneration(resetPlayer: true);
        _currentSpeechSignature = null;
        ErrorMessage = null;
        SelectedScriptId = script.Id;
        Text = script.Text;
        Settings.SelectedScriptId = script.Id;
        if (script.IsCustom)
        {
            Settings.LastPlayableScriptId = script.Id;
        }
        Settings.Save();
        Notify(nameof(SelectedScript));
    }

    public void DeleteCustomScript(Guid id)
    {
        var index = CustomScripts.FindIndex(c => c.Id == id);
        if (index < 0) return;
        var scriptId = $"custom:{id}";
        bool wasSelected = SelectedScriptId == scriptId;

        if (wasSelected)
        {
            CancelGeneration(resetPlayer: true);
            _currentSpeechSignature = null;
            ErrorMessage = null;
        }
        CustomScripts.RemoveAt(index);

        if (Settings.LastPlayableScriptId == scriptId)
        {
            Settings.LastPlayableScriptId = CustomScripts.Count > 0
                ? $"custom:{CustomScripts[0].Id}"
                : "";
        }
        Settings.Save();

        if (wasSelected)
        {
            var fallback = CustomScripts.Count > 0
                ? $"custom:{CustomScripts[0].Id}"
                : BundledScripts[0].Id;
            SelectScript(fallback);
        }
        Notify(nameof(AvailableScripts));
    }

    /// <summary>
    /// Creates a durable custom script from a built-in role template. Name
    /// substitution happens here once; later playback does not depend on the
    /// name field and receives its own cache namespace.
    /// </summary>
    public void CreateNamedScriptFromSelectedTemplate(string speakerName)
    {
        var template = SelectedScript;
        if (template.IsCustom)
        {
            throw new AppException("Choose a role template first.");
        }
        var name = speakerName.Trim();
        if (name.Length == 0) throw new AppException("Enter the speaker's name.");

        var resolvedText = template.Text.Replace(ExampleExcerpt.NamePlaceholder, name);
        if (resolvedText == template.Text)
        {
            throw new AppException("This template does not contain a name placeholder.");
        }

        var script = new CustomSpeechScript
        {
            Title = $"{name} — {template.Title}",
            Text = resolvedText,
            Detail = template.Detail,
        };
        CustomScripts.Add(script);
        Settings.Save();
        SelectScript($"custom:{script.Id}");
        Notify(nameof(AvailableScripts));
    }

    public SpeechScript SaveCustomScript(Guid? editingId, string title, string text)
    {
        title = title.Trim();
        text = text.Trim();
        if (title.Length == 0) throw new AppException("Give this script a name.");
        if (text.Length == 0) throw new AppException("Add some text to the script.");

        Guid id;
        if (editingId is Guid existing && CustomScripts.FirstOrDefault(c => c.Id == existing) is CustomSpeechScript found)
        {
            id = existing;
            found.Title = title;
            found.Text = text;
        }
        else
        {
            var script = new CustomSpeechScript { Title = title, Text = text };
            id = script.Id;
            CustomScripts.Add(script);
        }
        Settings.Save();

        var scriptId = $"custom:{id}";
        if (scriptId == SelectedScriptId)
        {
            CancelGeneration(resetPlayer: true);
            _currentSpeechSignature = null;
            Text = text;
            ErrorMessage = null;
            Notify(nameof(SelectedScript));
        }
        else
        {
            SelectScript(scriptId);
        }
        Notify(nameof(AvailableScripts));
        return SelectedScript;
    }

    public async Task PrimaryActionAsync()
    {
        if (IsLocalPlaybackLocked)
        {
            ErrorMessage = LocalPlaybackLockReason;
            return;
        }
        if (IsHostingMeeting)
        {
            await HostedPrimaryActionAsync();
        }
        else
        {
            await GenerateOrToggleAsync(forceRegenerate: false);
        }
    }

    /// <summary>
    /// Host-side Play: toggles the ad hoc request that is already playing this
    /// text, otherwise queues the composer text as a local speech request.
    /// </summary>
    private async Task HostedPrimaryActionAsync()
    {
        ErrorMessage = null;
        if (_currentSpeechSignature is string signature
            && signature.StartsWith("orchestration|adhoc|", StringComparison.Ordinal)
            && (Player.HasAudio || IsGenerating))
        {
            if (Player.IsPlaying || Player.IsBuffering)
            {
                Player.Pause();
            }
            else
            {
                Player.Play();
            }
            return;
        }
        var trimmed = Text.Trim();
        if (trimmed.Length == 0)
        {
            ErrorMessage = "Paste some text first.";
            return;
        }
        if (!SelectedScript.IsCustom)
        {
            ErrorMessage = "Create a named script from this template before playback.";
            return;
        }
        if (HostedLocalSpeechHandler is not Func<string, Task> handler)
        {
            ErrorMessage = "Ad hoc speech is unavailable.";
            return;
        }
        try
        {
            await handler(trimmed);
        }
        catch (Exception error)
        {
            ErrorMessage = error.Message;
        }
    }

    public void ActivateRemoteControl(string status, bool hosting = false)
    {
        IsRemoteControlled = true;
        IsHostingMeeting = hosting;
        IsHostedMeetingInProgress = false;
        RemoteControlStatus = status;
        Settings.LoopEnabled = false;
        Settings.Save();
        Player.IsLooping = false;
        Notify(nameof(LoopEnabled));
        ErrorMessage = null;
    }

    public void UpdateRemoteControlStatus(string status)
    {
        if (!IsRemoteControlled) return;
        RemoteControlStatus = status;
    }

    public void SetHostedMeetingInProgress(bool inProgress)
    {
        if (!IsHostingMeeting) return;
        IsHostedMeetingInProgress = inProgress;
    }

    public void DeactivateRemoteControl()
    {
        StopOrchestratedTurn();
        IsRemoteControlled = false;
        IsHostingMeeting = false;
        IsHostedMeetingInProgress = false;
        RemoteControlStatus = "";
        Text = SelectedScript.Text;
        ErrorMessage = null;
    }

    /// <summary>
    /// Warms the persistent orchestration cache without loading or starting the
    /// audio player. The assigned turn can then begin from local files.
    /// </summary>
    public async Task PrepareOrchestratedTurnAsync(
        string turnText, string cacheNamespace, CancellationToken cancellation)
    {
        var modelId = ModelId;
        var plans = SpeechTextChunker.Chunks(turnText);
        if (plans.Count == 0) throw new AppException("The turn to prepare is empty.");
        var apiKey = _credentials.Read();
        if (string.IsNullOrEmpty(apiKey))
        {
            HasApiKey = false;
            throw new AppException("Add your ElevenLabs API key before preparing the meeting.");
        }

        foreach (var plan in plans)
        {
            cancellation.ThrowIfCancellationRequested();
            _ = await _client.SynthesizeAsync(
                plan.Text, VoiceId, modelId, apiKey,

                cacheNamespace, bypassCache: false, cancellation);
        }
    }

    /// <summary>
    /// Generates and plays arbitrary text through the configured output,
    /// returning after the audio has been fully generated and queued.
    /// Orchestrated turns and ad hoc speech requests both route through here;
    /// <paramref name="voiceId"/> overrides the composer's voice for a single
    /// request. Playback completion is reported through
    /// <see cref="AudioPlaybackController.PlaybackFinished"/>.
    /// </summary>
    public async Task PlayOrchestratedTurnAsync(
        string turnText, string cacheNamespace, CancellationToken cancellation, string? voiceId = null)
    {
        if (IsRecallHostActive) throw new AppException("Wait until the Recall host turn finishes before starting local speech.");
        var modelId = ModelId;
        var effectiveVoiceId = string.IsNullOrWhiteSpace(voiceId) ? VoiceId : voiceId;
        var plans = SpeechTextChunker.Chunks(turnText);
        if (plans.Count == 0) throw new AppException("The assigned turn is empty.");
        var apiKey = _credentials.Read();
        if (string.IsNullOrEmpty(apiKey))
        {
            HasApiKey = false;
            throw new AppException("Add your ElevenLabs API key in Settings.");
        }
        if (string.IsNullOrEmpty(SelectedDeviceId))
        {
            throw new AppException("Choose an audio output in Settings.");
        }

        CancelGeneration(resetPlayer: true, notify: false);
        Player.SelectOutputDevice(SelectedDeviceId);
        Text = turnText;
        Player.IsLooping = false;
        Player.BeginSequence(plans.Count);
        _currentSpeechSignature = $"orchestration|{cacheNamespace}|{effectiveVoiceId}|{modelId}|{turnText}";
        IsGenerating = true;
        var taskId = Guid.NewGuid();
        _generationId = taskId;

        try
        {
            foreach (var plan in plans)
            {
                cancellation.ThrowIfCancellationRequested();
                var clip = await _client.SynthesizeAsync(
                    plan.Text, effectiveVoiceId, modelId, apiKey,

                    cacheNamespace, bypassCache: false, cancellation);
                cancellation.ThrowIfCancellationRequested();
                if (_generationId != taskId) throw new OperationCanceledException();
                Player.Append(clip.AudioPath, clip.Timing, plan.SourceRange);
            }
            if (_generationId != taskId) throw new OperationCanceledException();
            Player.FinishSequence();
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception error)
        {
            if (_generationId == taskId)
            {
                Player.FinishSequence();
                Player.Stop();
                ErrorMessage = error.Message;
            }
            throw;
        }
        finally
        {
            if (_generationId == taskId)
            {
                IsGenerating = false;
            }
        }
    }

    /// <summary>
    /// Plays a pre-recorded audio file through the configured output using the
    /// same player as synthesized speech, so pause, stop, preemption, and the
    /// finished callback all behave the same. Returns once the file is
    /// decoded and queued; completion arrives through
    /// <see cref="AudioPlaybackController.PlaybackFinished"/>.
    /// </summary>
    public void PlayAudioFile(string path, string displayName)
    {
        if (IsRecallHostActive) throw new AppException("Wait until the Recall meeting ends before starting local audio.");
        if (string.IsNullOrEmpty(SelectedDeviceId))
        {
            throw new AppException("Choose an audio output in Settings.");
        }
        CancelGeneration(resetPlayer: true, notify: false);
        Player.SelectOutputDevice(SelectedDeviceId);
        Text = displayName;
        Player.IsLooping = false;
        Player.BeginSequence(1);
        _currentSpeechSignature = $"audio|{path}";
        try
        {
            Player.Append(path, new SpeechTiming(), new TextSpan(0, 0));
            Player.FinishSequence();
        }
        catch (Exception error)
        {
            Player.FinishSequence();
            Player.Stop();
            var failure = new AppException($"Could not play {System.IO.Path.GetFileName(path)}: {error.Message}");
            ErrorMessage = failure.Message;
            throw failure;
        }
    }

    /// <summary>
    /// Restores the composer after ad hoc speech played outside a paired
    /// session, so the spoken text does not linger as if it were the script.
    /// </summary>
    public void FinishAdHocSpeech()
    {
        if (IsRemoteControlled && !IsHostingMeeting) return;
        CancelGeneration(resetPlayer: true, notify: false);
        _currentSpeechSignature = null;
        Text = SelectedScript.Text;
    }

    public void PauseOrchestratedTurn()
    {
        if (!IsRemoteControlled) return;
        Player.Pause();
    }

    public void ResumeOrchestratedTurn()
    {
        if (!IsRemoteControlled) return;
        Player.Play();
    }

    public void StopOrchestratedTurn()
    {
        CancelGeneration(resetPlayer: false, notify: false);
        Player.FinishSequence();
        Player.Stop();
        _currentSpeechSignature = null;
    }

    public async Task RegenerateAsync() => await GenerateOrToggleAsync(forceRegenerate: true);

    private async Task GenerateOrToggleAsync(bool forceRegenerate)
    {
        ErrorMessage = null;
        var trimmed = Text.Trim();
        if (trimmed.Length == 0)
        {
            ErrorMessage = "Paste some text first.";
            return;
        }

        var script = SelectedScript;
        if (!script.IsCustom)
        {
            // Guards the tray Play item and hotkey; the composer hides playback for templates.
            ErrorMessage = "Create a named script from this template before playback.";
            return;
        }
        var signature = $"{script.Id}|{VoiceId}|{ModelId}|{trimmed}";
        if (!forceRegenerate && _currentSpeechSignature == signature && (Player.HasAudio || IsGenerating))
        {
            if (Player.IsPlaying || Player.IsBuffering)
            {
                Player.Pause();
            }
            else
            {
                Player.Play();
            }
            return;
        }

        var apiKey = _credentials.Read();
        if (string.IsNullOrEmpty(apiKey))
        {
            HasApiKey = false;
            ErrorMessage = "Add your ElevenLabs API key in Settings.";
            return;
        }

        if (string.IsNullOrEmpty(SelectedDeviceId))
        {
            ErrorMessage = "Choose an audio output in Settings.";
            return;
        }

        var plans = SpeechTextChunker.Chunks(Text);
        if (plans.Count == 0)
        {
            ErrorMessage = "Paste some text first.";
            return;
        }

        try
        {
            CancelGeneration(resetPlayer: false);
            Player.SelectOutputDevice(SelectedDeviceId);
            Player.IsLooping = LoopEnabled;
            Player.BeginSequence(plans.Count);
            _currentSpeechSignature = signature;
            IsGenerating = true;

            var taskId = Guid.NewGuid();
            _generationId = taskId;
            var cancellation = new CancellationTokenSource();
            _generationCancellation = cancellation;
            await GenerateSequentiallyAsync(
                plans, VoiceId, ModelId, apiKey, script.CacheNamespace, forceRegenerate, taskId, cancellation.Token);
        }
        catch (AppException error)
        {
            ErrorMessage = error.Message;
            IsGenerating = false;
        }
    }

    public void StopPlayback()
    {
        CancelGeneration(resetPlayer: false);
        Player.FinishSequence();
        Player.Stop();
        _currentSpeechSignature = null;
    }

    private async Task GenerateSequentiallyAsync(
        List<SpeechChunkPlan> plans,
        string voiceId,
        string modelId,
        string apiKey,
        string cacheNamespace,
        bool bypassCache,
        Guid taskId,
        CancellationToken cancellation)
    {
        try
        {
            foreach (var plan in plans)
            {
                cancellation.ThrowIfCancellationRequested();
                var clip = await _client.SynthesizeAsync(
                    plan.Text, voiceId, modelId, apiKey,

                    cacheNamespace, bypassCache, cancellation);
                cancellation.ThrowIfCancellationRequested();
                if (_generationId != taskId) return;
                Player.Append(clip.AudioPath, clip.Timing, plan.SourceRange);
            }
            if (_generationId != taskId) return;
            Player.FinishSequence();
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception error)
        {
            if (_generationId != taskId) return;
            Player.FinishSequence();
            ErrorMessage = Player.GeneratedChunkCount > 0
                ? $"Generation stopped after {Player.GeneratedChunkCount} of {plans.Count} sections: {error.Message}"
                : error.Message;
        }
        finally
        {
            if (_generationId == taskId)
            {
                IsGenerating = false;
                _generationCancellation = null;
            }
        }
    }

    private void CancelGeneration(bool resetPlayer, bool notify = true)
    {
        _generationCancellation?.Cancel();
        _generationCancellation = null;
        _generationId = Guid.NewGuid();
        IsGenerating = false;
        if (resetPlayer) Player.Reset();
        if (notify) PlaybackTakenOver?.Invoke();
    }

    private void Set<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return;
        field = value;
        Notify(name);
    }

    private void Notify([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
