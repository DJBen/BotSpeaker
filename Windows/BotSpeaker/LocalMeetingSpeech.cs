using System.Text.Json.Nodes;
using System.Windows.Threading;
using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace BotSpeaker;

/// <summary>Adapts local playback to the prepare/dispatch lifecycle used by Recall. Each local speaker
/// turn is mixed into the app's <see cref="MicFeed"/>, which the meeting holds open from start to end, so
/// overlapping local speakers play together and, on a virtual cable, stay off every output loopback.
/// Before the first local turn the routing check proves that (unless turned off in settings).
/// When usesRecall is false, nothing is sent to Recall, so local-only meetings need no Recall setup.</summary>
public sealed class LocalMeetingSpeech : IRecallMeetingSpeech
{
    private sealed class Job(string path, JsonObject state)
    {
        public readonly string Path = path;
        public readonly JsonObject State = state;
        public MicFeed.Input? Input;
        public AudioFileReader? Audio;
        public void Release(MicFeed feed) { var input = Input; Input = null; feed.Remove(input); Audio?.Dispose(); Audio = null; }
    }
    private readonly AppModel model;
    private readonly Func<string, JsonObject, Task<JsonObject>> remote;
    private readonly bool usesRecall;
    private readonly string output, speechModel;
    private readonly CancellationTokenSource cancellation;
    private readonly IDisposable feedLease;
    private Task<RoutingCheckResult>? routingCheck;

    /// <summary>The routing check this meeting ran before its first local turn, if any.</summary>
    public RoutingCheckResult? Routing { get; private set; }
    private readonly Dictionary<string, Job> jobs = [];
    private readonly Dispatcher dispatcher = Dispatcher.CurrentDispatcher;
    public LocalMeetingSpeech(AppModel model, Func<string, JsonObject, Task<JsonObject>> remote, CancellationToken token, bool usesRecall = true)
    {
        if (model.IsLocalPlaybackLocked || model.Player.IsPlaying || model.IsGenerating)
            throw new AppException("Stop local playback or leave the hosted meeting before starting host speech.");
        this.model = model; this.remote = remote; this.usesRecall = usesRecall;
        output = model.SelectedDeviceId; speechModel = model.ModelId;
        using var device = AudioDeviceManager.Device(output);
        if (device == null || device.State != DeviceState.Active) throw new AppException("Choose an available host output in Settings.");
        model.Player.SelectOutputDevice(output);
        // Owning the device for the whole meeting surfaces a busy or locked cable now, not mid-meeting.
        feedLease = model.Feed.Hold();
        cancellation = CancellationTokenSource.CreateLinkedTokenSource(token);
        model.IsRecallHostActive = true;
    }
    private static bool IsLocal(string? bot) => bot == "local" || bot?.StartsWith("local:", StringComparison.Ordinal) == true;
    public async Task<JsonObject> HandleAsync(string action, JsonObject body)
    {
        if (action == "prepare" && IsLocal(body["botId"]?.GetValue<string>()))
        {
            await EnsureRoutingAsync();
            var key = new CredentialStore().Read();
            if (string.IsNullOrEmpty(key)) throw new AppException("Configure ElevenLabs before preparing host speech.");
            var clip = await new ElevenLabsClient().SynthesizeAsync(body["text"]!.GetValue<string>(), body["voice"]!.GetValue<string>(),
                speechModel, key, "recall-host", false, cancellation.Token);
            cancellation.Token.ThrowIfCancellationRequested();
            using var prepared = new AudioFileReader(clip.AudioPath);
            var id = "local-" + Guid.NewGuid();
            var state = new JsonObject { ["id"] = id, ["status"] = "prepared", ["durationSeconds"] = prepared.TotalTime.TotalSeconds };
            jobs.Add(id, new(clip.AudioPath, state));
            return new() { ["job"] = state.DeepClone() };
        }
        if (body["id"]?.GetValue<string>() is string jobId && jobs.TryGetValue(jobId, out var job))
        {
            if (action == "cancel") { job.Release(model.Feed); if (job.State["status"]?.GetValue<string>() != "finished_dispatching") job.State["status"] = "cancelled"; }
            else if (action == "dispatch") {
                if (job.State["status"]?.GetValue<string>() != "prepared") throw new AppException("Host speech is no longer prepared.");
                cancellation.Token.ThrowIfCancellationRequested();
                job.Audio = new AudioFileReader(job.Path) { Volume = (float)model.OutputVolume };
                job.State["status"] = "dispatched";
                job.State["acceptedAtEpoch"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0;
                MicFeed.Input? input = null;
                try
                {
                    input = job.Input = model.Feed.Add(job.Audio, error => {
                        if (job.Input != input || job.State["status"]?.GetValue<string>() != "dispatched") return;
                        job.State["status"] = error == null ? "finished_dispatching" : "failed";
                        if (error != null) job.State["error"] = error.Message;
                        job.Release(model.Feed);
                    });
                }
                catch
                {
                    job.State["status"] = "prepared";
                    job.State.Remove("acceptedAtEpoch");
                    job.Release(model.Feed);
                    throw;
                }
            }
            else if (action != "status") throw new AppException("Unsupported action for host speech.");
            return new() { ["job"] = job.State.DeepClone() };
        }
        if (!usesRecall)
        {
            if (action == "status") return new() { ["ok"] = true, ["jobs"] = LocalJobs() };
            throw new AppException("This meeting plays only on this computer and does not use Recall.");
        }
        var result = await remote(action, body);
        if (action == "status") {
            var states = result["jobs"]!.AsArray();
            foreach (var entry in LocalJobs()) states.Add(entry!.DeepClone());
        }
        return result;
    }
    /// <summary>Runs the routing check once, before the first local turn is synthesized. A failure stops the
    /// meeting: local speech would otherwise reach the notetaker's system channel or no microphone at all.</summary>
    private async Task EnsureRoutingAsync()
    {
        if (!model.Settings.CheckRoutingBeforeMeetings) return;
        routingCheck ??= dispatcher.InvokeAsync(() => model.CheckRoutingAsync(cancellation.Token)).Task.Unwrap();
        var result = await routingCheck;
        Routing = result;
        if (!result.Passed)
            throw new AppException("Audio routing check failed, so the meeting did not start.\n" + result.Summary +
                "\nRun the check from Settings → Audio routing, or turn off the pre-meeting check there.");
    }

    private JsonArray LocalJobs() => new(jobs.Values.Select(job => (JsonNode)job.State.DeepClone()).ToArray());
    public void Dispose()
    {
        cancellation.Cancel();
        foreach (var job in jobs.Values) { job.Release(model.Feed); job.State["status"] = "cancelled"; }
        jobs.Clear(); cancellation.Dispose(); feedLease.Dispose(); model.IsRecallHostActive = false;
    }
}
