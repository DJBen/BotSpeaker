using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace BotSpeaker;

/// <summary>Portable meeting plans (version 1) use one-based speaker numbers, independent of live bot IDs.
/// Same format as the macOS app; see docs/meeting-plans.md.</summary>
public static class MeetingPlanFile
{
    public static OrchestratedMeetingTemplate Parse(string json, string? id = null)
    {
        JsonObject plan;
        try { plan = JsonNode.Parse(json) as JsonObject ?? throw new AppException("A meeting plan must be a JSON object."); }
        catch (JsonException error) { throw new AppException("The meeting plan is not valid JSON: " + error.Message); }
        try { return Parse(plan, id ?? Guid.NewGuid().ToString().ToUpperInvariant()); }
        catch (InvalidOperationException) { throw new AppException("A meeting plan field has the wrong type."); }
        catch (FormatException) { throw new AppException("A meeting plan field has the wrong type."); }
    }

    private static OrchestratedMeetingTemplate Parse(JsonObject plan, string id)
    {
        if (plan["version"]?.GetValue<int>() != 1) throw new AppException("Unsupported plan version. Use version 1.");
        var title = plan["title"]?.GetValue<string>()?.Trim() ?? "";
        var speakers = plan["speakers"] as JsonArray ?? [];
        var turns = plan["turns"] as JsonArray ?? [];
        var roles = speakers.Select(s => s?["role"]?.GetValue<string>()?.Trim() ?? "").ToArray();
        if (title.Length == 0 || speakers.Count is < 2 or > 15 || roles.Any(r => r.Length == 0) || turns.Count is < 1 or > 450)
            throw new AppException("A plan needs a title, 2–15 speakers with roles, and 1–450 turns.");
        var genders = speakers.Select(s => s?["gender"]?.GetValue<string>() ?? "").ToArray();
        var group = new HashSet<int>();
        var paragraphs = new List<string>();
        var cues = new List<MeetingSlide?>();
        var overlaps = new List<int>();
        var words = 0;
        for (int index = 0; index < turns.Count; index++)
        {
            var turn = turns[index] as JsonObject ?? throw new AppException($"Turn {index + 1} must be an object.");
            var speaker = turn["speaker"]?.GetValue<int>() ?? 0;
            var text = turn["text"]?.GetValue<string>()?.Trim() ?? "";
            if (speaker < 1 || speaker > speakers.Count || text.Length == 0)
                throw new AppException($"Turn {index + 1} needs text and a valid one-based speaker number.");
            var cue = MeetingSlide.Read(turn["slideCue"]);
            if (turn["overlapWithPrevious"]?.GetValue<bool>() == true)
            {
                if (cue != null) throw new AppException("Place the slide cue on the first turn of an overlap group.");
                if (index == 0 || group.Contains(speaker))
                    throw new AppException($"Turn {index + 1} cannot overlap: each simultaneous speaker must be different, and the first turn cannot overlap.");
                overlaps.Add(index);
            }
            else group.Clear();
            group.Add(speaker);
            var line = string.Join(" ", text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries));
            paragraphs.Add($"{{{{speaker_{speaker}}}}}: {line}");
            cues.Add(cue);
            words += text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Length;
        }
        return new OrchestratedMeetingTemplate(id, title, $"{speakers.Count} speakers · {words} words", roles, genders,
            string.Join("\n\n", paragraphs)) { SlideCues = [.. cues], OverlapTurnIndices = [.. overlaps] };
    }

    public static string Serialize(OrchestratedMeetingTemplate template)
    {
        var turns = template.ParseTurns(template.Text);
        var plan = new JsonObject
        {
            ["version"] = 1,
            ["title"] = template.Title,
            ["speakers"] = new JsonArray(template.SpeakerRoles.Select((role, index) => {
                var speaker = new JsonObject { ["role"] = role };
                if (template.DefaultVoiceGenders.ElementAtOrDefault(index) is { Length: > 0 } gender) speaker["gender"] = gender;
                return (JsonNode)speaker;
            }).ToArray()),
            ["turns"] = new JsonArray(turns.Select(turn => {
                var item = new JsonObject { ["speaker"] = turn.SpeakerIndex + 1, ["text"] = turn.Text };
                if (turn.OverlapWithPrevious) item["overlapWithPrevious"] = true;
                if (turn.SlideCue != null) item["slideCue"] = turn.SlideCue.ToJson();
                return (JsonNode)item;
            }).ToArray())
        };
        return plan.ToJsonString(new JsonSerializerOptions { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
    }
}

/// <summary>Imported plans persist under %APPDATA%\BotSpeaker so they survive restarts.</summary>
public static class MeetingPlanLibrary
{
    private static string StorePath => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "BotSpeaker", "imported-meeting-plans.json");
    private static List<OrchestratedMeetingTemplate>? imported;

    public static IReadOnlyList<OrchestratedMeetingTemplate> Imported => imported ??= Load();

    public static OrchestratedMeetingTemplate Import(string path)
    {
        var template = MeetingPlanFile.Parse(File.ReadAllText(path)) with { IsImported = true };
        var updated = Imported.Append(template).ToList();
        Save(updated);
        imported = updated;
        return template;
    }

    private static List<OrchestratedMeetingTemplate> Load()
    {
        try
        {
            if (!File.Exists(StorePath)) return [];
            var entries = JsonNode.Parse(File.ReadAllText(StorePath)) as JsonArray ?? [];
            var result = new List<OrchestratedMeetingTemplate>();
            foreach (var entry in entries)
            {
                try { result.Add(MeetingPlanFile.Parse(entry!["plan"]!.ToJsonString(), entry["id"]!.GetValue<string>()) with { IsImported = true }); }
                catch (Exception error) { System.Diagnostics.Trace.TraceWarning("Skipping saved meeting plan: {0}", error.Message); }
            }
            return result;
        }
        catch (Exception error)
        {
            System.Diagnostics.Trace.TraceWarning("Could not read imported meeting plans: {0}", error.Message);
            return [];
        }
    }

    private static void Save(IEnumerable<OrchestratedMeetingTemplate> templates)
    {
        var entries = new JsonArray(templates.Select(t => (JsonNode)new JsonObject {
            ["id"] = t.Id, ["plan"] = JsonNode.Parse(MeetingPlanFile.Serialize(t)) }).ToArray());
        Directory.CreateDirectory(Path.GetDirectoryName(StorePath)!);
        var temporary = StorePath + ".tmp";
        File.WriteAllText(temporary, entries.ToJsonString());
        File.Move(temporary, StorePath, overwrite: true);
    }
}
