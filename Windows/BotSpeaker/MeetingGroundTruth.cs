using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace BotSpeaker;

/// <summary>Estimated-timing ground truth for orchestrated meetings (gt_final_v1), matching macOS.</summary>
public static class MeetingGroundTruth
{
    // Seat-based keys remain unique even when meeting display names collide.
    public static string Key(int index) => $"speaker_{index + 1}";

    public static JsonObject Turn(int speaker, string name, string text, double start, double duration, bool local) => new()
    {
        ["speaker_key"] = Key(speaker), ["speaker_name"] = name,
        ["text"] = Regex.Replace(text, @"\[[^\]]*\]", "").Trim(),
        ["start_ms"] = Math.Max(0, (int)Math.Round(start * 1000)), ["end_ms"] = Math.Max(0, (int)Math.Round((start + duration) * 1000)),
        ["confidence"] = "low", ["cluster"] = null, ["provenance"] = "orchestrated",
        ["why"] = local ? "Script identity; local playback start plus clip duration. Not recording-aligned."
                        : "Script identity; Recall acceptance plus clip duration. Remote playback latency is unknown.",
    };

    /// <summary>Writes gt_final.json. Each speaker carries the recorder channel its audio was routed to:
    /// "mic" for seats played on this computer (the recording owner's side), "system" for Recall bots. With
    /// <paramref name="routing"/> (the pre-meeting routing check) evaluations can tell whether "mic" held.</summary>
    public static string Save(string meetingId, IReadOnlyList<string> names, IReadOnlySet<int> localSpeakers, DateTimeOffset origin, IEnumerable<JsonObject> turns, string? root = null, JsonObject? routing = null)
    {
        var speakers = new JsonArray(names.Select((name, index) => {
            var speaker = new JsonObject { ["speaker_key"] = Key(index), ["name"] = name, ["ax_pids"] = new JsonArray() };
            if (localSpeakers.Contains(index)) speaker["recorder"] = true;
            speaker["channel"] = localSpeakers.Contains(index) ? "mic" : "system";
            return (JsonNode)speaker;
        }).ToArray());
        var artifact = new JsonObject
        {
            ["cluster_priors"] = null, ["meeting_id"] = meetingId, ["schema"] = "gt_final_v1", ["speakers"] = speakers,
            ["text_provenance"] = "script",
            ["timing"] = new JsonObject { ["basis"] = "estimated_playback", ["origin"] = origin.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'"), ["recording_aligned"] = false },
            ["turns"] = new JsonArray(turns.Select(turn => (JsonNode)turn.DeepClone()).ToArray()),
        };
        if (routing is not null) artifact["routing"] = routing.DeepClone();
        root ??= Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "BotSpeaker", "GroundTruth");
        var directory = Path.Combine(root, Guid.NewGuid().ToString().ToUpperInvariant());
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, "gt_final.json");
        File.WriteAllText(path, artifact.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
        return path;
    }
}
