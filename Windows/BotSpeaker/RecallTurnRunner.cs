using System.Text.Json.Nodes;

namespace BotSpeaker;

public sealed record MeetingSlide(string Preset, int Slide)
{
    public static MeetingSlide? Read(JsonNode? node)
    {
        if (node == null) return null;
        if (node is not JsonObject) throw new AppException("slideCue requires preset and slide.");
        string? preset; int number;
        try { preset = node["preset"]?.GetValue<string>(); number = node["slide"]?.GetValue<int>() ?? 0; }
        catch (Exception error) when (error is InvalidOperationException or FormatException) { throw new AppException("Choose a valid slide from a bundled preset."); }
        var deck = RecallController.SlideDecks.FirstOrDefault(deck => deck.Id == preset);
        if (deck == null || number < 1 || number > deck.Titles.Length)
            throw new AppException("Choose a valid slide from a bundled preset.");
        return new(deck.Id, number);
    }
    public JsonObject ToJson() => new() { ["preset"] = Preset, ["slide"] = Slide };
}

public sealed record RecallMeetingTurn(string BotId, string Voice, string Text, MeetingSlide? SlideCue = null, bool OverlapWithPrevious = false)
{
    /// <summary>Local speakers use "local" or "local:NAME"; they play on this computer instead of a Recall bot.</summary>
    public bool IsLocal => BotId == "local" || BotId.StartsWith("local:", StringComparison.Ordinal);
}

public interface IRecallMeetingSpeech : IDisposable
{
    Task<JsonObject> HandleAsync(string action, JsonObject body);
}

/// <summary>Prepares the selected suffix before starting, then advances on estimated clip completion.
/// Turns marked OverlapWithPrevious are dispatched together with the preceding group.</summary>
public static class RecallTurnRunner
{
    public static void Validate(IReadOnlyList<RecallMeetingTurn> turns)
    {
        var presenter = turns.FirstOrDefault(turn => !turn.IsLocal)?.BotId;
        var group = new HashSet<string>();
        for (int index = 0; index < turns.Count; index++)
        {
            var turn = turns[index];
            if (turn.SlideCue != null)
            {
                if (presenter == null) throw new AppException("Slide cues require a Recall speaker bot to present.");
                if (turn.OverlapWithPrevious) throw new AppException("Place the slide cue on the first turn of an overlap group.");
            }
            if (!turn.OverlapWithPrevious) group.Clear();
            if ((index == 0 && turn.OverlapWithPrevious) || !group.Add(turn.BotId))
                throw new AppException("Overlapping turns need different speakers and a preceding turn.");
        }
    }

    /// <summary>Returns the exclusive end of the overlap group that starts at index.</summary>
    public static int GroupEnd(IReadOnlyList<RecallMeetingTurn> turns, int index)
    {
        var end = index + 1;
        while (end < turns.Count && turns[end].OverlapWithPrevious) end++;
        return end;
    }

    public static async Task RunAsync(IReadOnlyList<RecallMeetingTurn> turns,
        Func<string, JsonObject, Task<JsonObject>> request, Action<int> progress, CancellationToken token,
        Func<bool>? skipRequested = null, Action<int>? preparing = null, int startAt = 0,
        Action<int, JsonObject, bool>? completed = null)
    {
        if (startAt < 0 || startAt >= turns.Count) throw new AppException("Start turn is outside the plan.");
        Validate(turns);
        var presenter = turns.FirstOrDefault(turn => !turn.IsLocal)?.BotId;
        var ids = new List<string>();
        var done = new HashSet<string>();
        try
        {
            // Bound synthesis concurrency to one and never send partial meetings
            // when a later clip fails to prepare.
            for (int index = startAt; index < turns.Count; index++)
            {
                var turn = turns[index];
                token.ThrowIfCancellationRequested();
                preparing?.Invoke(index);
                var response = await request("prepare", new() { ["botId"] = turn.BotId, ["voice"] = turn.Voice, ["text"] = turn.Text });
                var id = response["job"]?["id"]?.GetValue<string>() ?? throw new InvalidOperationException("Recall did not return a speech job.");
                ids.Add(id);
                await WaitFor(id, "prepared", allowSkip: false);
            }
            var position = startAt;
            while (position < turns.Count)
            {
                var end = GroupEnd(turns, position);
                token.ThrowIfCancellationRequested();
                progress(position);
                // When starting partway, restore the most recent slide so the meeting shows the right context.
                var cue = position == startAt
                    ? turns.Take(position + 1).LastOrDefault(turn => turn.SlideCue != null)?.SlideCue
                    : turns[position].SlideCue;
                if (cue is not null && presenter is not null) {
                    await request("screenshare-start", new() { ["botId"] = presenter, ["preset"] = cue.Preset, ["slide"] = cue.Slide });
                    token.ThrowIfCancellationRequested();
                }
                // Dispatch every distinct speaker in the group before waiting for any of them.
                for (int current = position; current < end; current++)
                {
                    token.ThrowIfCancellationRequested();
                    if (skipRequested?.Invoke() == true) break;
                    await request("dispatch", new() { ["id"] = ids[current - startAt] });
                }
                for (int current = position; current < end; current++)
                {
                    var id = ids[current - startAt];
                    await WaitFor(id, "finished_dispatching", allowSkip: true);
                    var skipped = skipRequested?.Invoke() == true;
                    if (completed != null)
                    {
                        var status = await request("status", new());
                        var job = status["jobs"]?.AsArray().FirstOrDefault(j => j?["id"]?.GetValue<string>() == id)?.AsObject();
                        completed(current, (JsonObject?)job?.DeepClone() ?? new JsonObject(), skipped);
                    }
                    done.Add(id);
                }
                position = end;
            }
        }
        finally
        {
            // Also release preloaded clips on Stop, synthesis failure, or dispatch failure.
            foreach (var id in ids.Where(id => !done.Contains(id)))
            {
                try { await request("cancel", new() { ["id"] = id }); }
                catch (Exception error) { System.Diagnostics.Trace.TraceWarning("Recall job cleanup failed: {0}", error.Message); }
            }
        }

        async Task WaitFor(string id, string expected, bool allowSkip)
        {
            while (true)
            {
                token.ThrowIfCancellationRequested();
                if (allowSkip && skipRequested?.Invoke() == true)
                {
                    await request("cancel", new() { ["id"] = id });
                    return;
                }
                var status = await request("status", new());
                var job = status["jobs"]!.AsArray().FirstOrDefault(j => j?["id"]?.GetValue<string>() == id)
                    ?? throw new InvalidOperationException("Speech job was lost.");
                var state = job["status"]?.GetValue<string>();
                if (state == expected) return;
                if (state is "failed" or "cancelled") throw new InvalidOperationException(job["error"]?.GetValue<string>() ?? "Speech was cancelled.");
                await Task.Delay(20, token);
            }
        }
    }
}
