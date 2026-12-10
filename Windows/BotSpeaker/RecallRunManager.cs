using System.Text.Json.Nodes;

namespace BotSpeaker;

/// <summary>App-owned CLI meeting plans; navigation and CLI exit do not interrupt a run.</summary>
public sealed class RecallRunManager(Func<string, JsonObject, Task<JsonObject>> request,
    Func<CancellationToken, IRecallMeetingSpeech>? localSpeech = null)
{
    private sealed class Run(RecallMeetingTurn[] turns)
    {
        public readonly RecallMeetingTurn[] Turns = turns;
        public readonly string Id = Guid.NewGuid().ToString();
        public string Status = "created";
        public string? Error;
        public int Index = -1;
        public bool Skip;
        public readonly string[] TurnStatuses = turns.Select(_ => "upcoming").ToArray();
        public readonly JsonArray History = [];
        public CancellationTokenSource? Cancellation;
        public Task? Task;
        public void Record(int index, string status)
        {
            TurnStatuses[index] = status;
            History.Add(new JsonObject { ["turn"] = index + 1, ["status"] = status, ["at"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0 });
        }
        public JsonObject Snapshot() => new() { ["id"] = Id, ["status"] = Status,
            ["turnIndex"] = Index, ["turnCount"] = Turns.Length, ["error"] = Error,
            ["turns"] = new JsonArray(Turns.Select((turn, index) => (JsonNode)new JsonObject {
                ["turn"] = index + 1, ["botId"] = turn.BotId, ["voice"] = turn.Voice, ["text"] = turn.Text,
                ["slideCue"] = turn.SlideCue?.ToJson(), ["overlapWithPrevious"] = turn.OverlapWithPrevious,
                ["status"] = TurnStatuses[index] }).ToArray()),
            ["history"] = History.DeepClone() };
    }
    private readonly Dictionary<string, Run> runs = [];
    public bool HasActiveRuns => runs.Values.Any(run => run.Task is { IsCompleted: false });
    public JsonArray Snapshots() => new(runs.Values.Select(run => (JsonNode)run.Snapshot()).ToArray());
    public async Task StopAllAsync()
    {
        foreach (var run in runs.Values) run.Cancellation?.Cancel();
        await Task.WhenAll(runs.Values.Select(run => run.Task ?? Task.CompletedTask));
    }
    public async Task StopForBotsAsync(HashSet<string> bots)
    {
        var affected = runs.Values.Where(run => run.Turns.Any(turn => bots.Contains(turn.BotId))).ToArray();
        foreach (var run in affected) run.Cancellation?.Cancel();
        await Task.WhenAll(affected.Select(run => run.Task ?? Task.CompletedTask));
    }
    public async Task<JsonObject> HandleAsync(string action, JsonObject body)
    {
        if (action == "meeting-create")
        {
            var items = body["turns"] as JsonArray ?? throw new AppException("Provide a JSON plan with a turns array.");
            if (items.Count is < 1 or > 450) throw new AppException("Provide between 1 and 450 turns.");
            var turns = items.Select(item => {
                var target = item?["botId"]?.GetValue<string>();
                if (target != "local" && !Guid.TryParse(target, out _)) throw new AppException("Every turn needs a bot UUID or local.");
                var voice = item?["voice"]?.GetValue<string>()?.Trim();
                var text = item?["text"]?.GetValue<string>()?.Trim();
                if (string.IsNullOrEmpty(voice) || string.IsNullOrEmpty(text)) throw new AppException("Every turn needs voice and text.");
                bool overlap;
                try { overlap = item?["overlapWithPrevious"]?.GetValue<bool>() ?? false; }
                catch (InvalidOperationException) { throw new AppException("overlapWithPrevious must be true or false."); }
                var cue = MeetingSlide.Read(item?["slideCue"]);
                if (cue != null && overlap) throw new AppException("Place the slide cue on the first turn of an overlap group.");
                return new RecallMeetingTurn(target == "local" ? target : Guid.Parse(target!).ToString(), voice, text, cue, overlap);
            }).ToArray();
            RecallTurnRunner.Validate(turns);
            var created = new Run(turns);
            runs.Add(created.Id, created);
            return new() { ["ok"] = true, ["meeting"] = created.Snapshot() };
        }
        var id = body["id"]?.GetValue<string>() ?? "";
        if (!runs.TryGetValue(id, out var current)) throw new AppException("Unknown Recall meeting plan.");
        switch (action)
        {
            case "meeting-status": break;
            case "meeting-start":
                if (current.Task is { IsCompleted: false } || current.Status == "starting") throw new AppException("Meeting is already running.");
                int startTurn = 1;
                if (body["startTurn"] is JsonNode rawStart && (rawStart is not JsonValue value || !value.TryGetValue(out startTurn)))
                    throw new AppException("startTurn must be an integer.");
                if (startTurn < 1 || startTurn > current.Turns.Length) throw new AppException("startTurn must be between 1 and the turn count.");
                var start = startTurn - 1;
                var bots = current.Turns.Skip(start).Select(turn => turn.BotId).ToHashSet();
                if (current.Turns.Any(turn => turn.SlideCue != null) && current.Turns.FirstOrDefault(turn => !turn.IsLocal) is { } presenter) bots.Add(presenter.BotId);
                bots.Remove("local");
                if (runs.Values.Any(run => run.Task is { IsCompleted: false } && run.Turns.Any(turn => bots.Contains(turn.BotId))))
                    throw new AppException("A speaker bot is already used by another running meeting plan.");
                for (int index = start; index < current.Turns.Length; index++) current.TurnStatuses[index] = "upcoming";
                current.Status = "starting";
                current.Cancellation = new();
                current.Error = null; current.Index = -1; current.Skip = false;
                current.Task = ExecuteAsync(current, start, bots);
                break;
            case "meeting-stop":
                current.Cancellation?.Cancel();
                if (current.Task != null) await current.Task;
                else current.Status = "stopped";
                break;
            case "meeting-skip":
                if (current.Status != "running") throw new AppException("A turn must be running to skip it.");
                current.Skip = true;
                break;
            default: throw new AppException("Unknown Recall meeting action.");
        }
        return new() { ["ok"] = true, ["meeting"] = current.Snapshot() };
    }
    private async Task ExecuteAsync(Run run, int start, HashSet<string> remoteBots)
    {
        try
        {
            var token = run.Cancellation!.Token;
            using var host = run.Turns.Skip(start).Any(turn => turn.IsLocal)
                ? localSpeech?.Invoke(token) ?? throw new AppException("Host speech is unavailable.") : null;
            Func<string, JsonObject, Task<JsonObject>> dispatch = host == null ? request : host.HandleAsync;
            var response = remoteBots.Count == 0 ? new JsonObject { ["bots"] = new JsonArray() } : await request("list", new() { ["activeOnly"] = true }).WaitAsync(token);
            token.ThrowIfCancellationRequested();
            var ready = response["bots"]!.AsArray().Where(bot => bot?["status"]?.GetValue<string>() == "in_call_recording")
                .Select(bot => bot!["id"]!.GetValue<string>()).ToHashSet();
            if (!remoteBots.IsSubsetOf(ready)) throw new AppException("Every speaker bot must be in_call_recording before starting.");
            run.Status = "preparing";
            void ClearPreparing() { for (int i = 0; i < run.Turns.Length; i++) if (run.TurnStatuses[i] == "preparing") run.TurnStatuses[i] = "upcoming"; }
            await RecallTurnRunner.RunAsync(run.Turns, dispatch, index => {
                ClearPreparing();
                run.Index = index; run.Skip = false; run.Status = "running";
                for (int i = index; i < RecallTurnRunner.GroupEnd(run.Turns, index); i++) run.TurnStatuses[i] = "playing";
            }, token, () => run.Skip, index => {
                ClearPreparing();
                run.Index = index; run.TurnStatuses[index] = "preparing";
            }, start, (index, _, skipped) => run.Record(index, skipped ? "skipped" : "completed"));
            run.Status = "finished";
        }
        catch (Exception error)
        {
            run.Status = error is OperationCanceledException ? "stopped" : "failed";
            if (error is not OperationCanceledException) run.Error = error.Message;
            for (int i = 0; i < run.Turns.Length; i++)
                if (run.TurnStatuses[i] is "playing" or "preparing") run.Record(i, run.Status);
        }
        finally { run.Cancellation?.Dispose(); run.Cancellation = null; }
    }
}
