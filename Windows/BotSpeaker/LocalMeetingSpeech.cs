using System.Text.Json.Nodes;
using System.Windows.Threading;
using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace BotSpeaker;

/// <summary>Adapts local playback to the prepare/dispatch lifecycle used by Recall. Each local speaker
/// turn gets its own player so overlapping local speakers can play together on the selected output.
/// When usesRecall is false, nothing is sent to Recall, so local-only meetings need no Recall setup.</summary>
public sealed class LocalMeetingSpeech : IRecallMeetingSpeech
{
    private sealed class Job(string path, JsonObject state)
    {
        public readonly string Path = path;
        public readonly JsonObject State = state;
        public WasapiOut? Player;
        public AudioFileReader? Audio;
        public void Release() { var player = Player; Player = null; player?.Dispose(); Audio?.Dispose(); Audio = null; }
    }
    private readonly AppModel model;
    private readonly Func<string, JsonObject, Task<JsonObject>> remote;
    private readonly bool usesRecall;
    private readonly string output, speechModel;
    private readonly CancellationTokenSource cancellation;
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
        cancellation = CancellationTokenSource.CreateLinkedTokenSource(token);
        model.IsRecallHostActive = true;
    }
    private static bool IsLocal(string? bot) => bot == "local" || bot?.StartsWith("local:", StringComparison.Ordinal) == true;
    public async Task<JsonObject> HandleAsync(string action, JsonObject body)
    {
        if (action == "prepare" && IsLocal(body["botId"]?.GetValue<string>()))
        {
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
            if (action == "cancel") { job.Release(); if (job.State["status"]?.GetValue<string>() != "finished_dispatching") job.State["status"] = "cancelled"; }
            else if (action == "dispatch") {
                if (job.State["status"]?.GetValue<string>() != "prepared") throw new AppException("Host speech is no longer prepared.");
                cancellation.Token.ThrowIfCancellationRequested();
                using var device = AudioDeviceManager.Device(output) ?? throw new AppException("Host output is no longer available.");
                if (device.State != DeviceState.Active) throw new AppException("Host output is no longer available.");
                job.Audio = new AudioFileReader(job.Path) { Volume = (float)model.OutputVolume };
                var player = job.Player = new WasapiOut(device, AudioClientShareMode.Shared, true, 100);
                player.Init(job.Audio);
                player.PlaybackStopped += (_, args) => dispatcher.InvokeAsync(() => {
                    if (job.Player != player || job.State["status"]?.GetValue<string>() != "dispatched") return;
                    job.State["status"] = args.Exception == null ? "finished_dispatching" : "failed";
                    if (args.Exception != null) job.State["error"] = args.Exception.Message;
                    job.Release();
                });
                job.State["status"] = "dispatched";
                job.State["acceptedAtEpoch"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0;
                player.Play();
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
    private JsonArray LocalJobs() => new(jobs.Values.Select(job => (JsonNode)job.State.DeepClone()).ToArray());
    public void Dispose()
    {
        cancellation.Cancel();
        foreach (var job in jobs.Values) { job.Release(); job.State["status"] = "cancelled"; }
        jobs.Clear(); cancellation.Dispose(); model.IsRecallHostActive = false;
    }
}
