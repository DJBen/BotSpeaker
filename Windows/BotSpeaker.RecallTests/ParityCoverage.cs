using System.IO;
using System.Net.Http;
using System.Text.Json.Nodes;
using BotSpeaker;

/// <summary>Windows coverage for features ported from macOS: overlap groups, start-turn,
/// turn history, portable plans, ground truth, and departed-bot removal.</summary>
internal static class ParityCoverage
{
    static void Check(bool condition, string label) { if (!condition) throw new Exception(label); Console.WriteLine("PASS " + label); }
    static void Rejects(Action action, string label)
    {
        try { action(); } catch (AppException) { Console.WriteLine("PASS " + label); return; }
        throw new Exception("Expected rejection: " + label);
    }

    sealed class FakeJobs
    {
        public readonly Dictionary<string, string> Jobs = [];
        public readonly List<string> Events = [];
        public readonly Dictionary<string, string> Text = [];
        public Task<JsonObject> Handle(string action, JsonObject body)
        {
            JsonObject response = new();
            switch (action)
            {
                case "prepare":
                    var id = Jobs.Count.ToString();
                    Jobs[id] = "prepared"; Text[id] = body["text"]!.GetValue<string>();
                    response["job"] = new JsonObject { ["id"] = id };
                    break;
                case "screenshare-start": Events.Add("slide " + body["slide"]); break;
                case "dispatch":
                    var job = body["id"]!.GetValue<string>();
                    Events.Add("dispatch " + Text[job]);
                    Jobs[job] = "finished_dispatching";
                    break;
                case "cancel": Jobs[body["id"]!.GetValue<string>()] = "cancelled"; break;
                case "list":
                    response["bots"] = new JsonArray(Bots.Select(b => (JsonNode)new JsonObject { ["id"] = b, ["status"] = "in_call_recording" }).ToArray());
                    break;
                case "status":
                    response["jobs"] = new JsonArray(Jobs.Select(pair => (JsonNode)new JsonObject {
                        ["id"] = pair.Key, ["status"] = pair.Value, ["acceptedAtEpoch"] = 1.0, ["durationSeconds"] = 2.0 }).ToArray());
                    break;
            }
            return Task.FromResult(response);
        }
        public string[] Bots = [];
    }

    internal static async Task Run()
    {
        // Every bundled template parses, and the macOS-only quick and five-person plans are now in the Windows library.
        foreach (var id in new[] { "five-person-release-check", "four-person-sprint-check", "release-deep-dive", "incident-workshop", "customer-research" })
            Check(OrchestratedMeetingTemplate.All.Any(t => t.Id == id), "library includes " + id);
        foreach (var template in OrchestratedMeetingTemplate.All)
        {
            var parsed = template.ParseTurns(template.Text);
            Check(parsed.Count > 0 && template.DefaultSpeakerNames.Count >= template.SpeakerCount, "template parses with a cast: " + template.Id);
        }
        var incident = OrchestratedMeetingTemplate.All.Single(t => t.Id == "incident-workshop");
        Check(incident.HasOverlap && incident.ParseTurns(incident.Text).Count(t => t.OverlapWithPrevious) == incident.OverlapTurnIndices.Length,
            "bundled overlap groups survive parsing");

        // Portable plan round trip and validation match docs/meeting-plans.md.
        var exported = MeetingPlanFile.Serialize(incident);
        var reimported = MeetingPlanFile.Parse(exported, "round-trip");
        Check(reimported.Text == incident.Text && reimported.OverlapTurnIndices.SequenceEqual(incident.OverlapTurnIndices)
            && reimported.SpeakerRoles.SequenceEqual(incident.SpeakerRoles), "exported plan reimports unchanged");
        var presentation = OrchestratedMeetingTemplate.All.First(t => t.Id.StartsWith("present-"));
        Check(MeetingPlanFile.Parse(MeetingPlanFile.Serialize(presentation)).SlideCues.SequenceEqual(presentation.SlideCues), "slide cues round trip");
        string Plan(string turns, int speakers = 2) =>
            $$"""{"version":1,"title":"T","speakers":[{{string.Join(",", Enumerable.Range(0, speakers).Select(i => $$"""{"role":"R{{i}}"}"""))}}],"turns":[{{turns}}]}""";
        Rejects(() => MeetingPlanFile.Parse(Plan("""{"speaker":1,"text":"a","overlapWithPrevious":true}""")), "first turn cannot overlap");
        Rejects(() => MeetingPlanFile.Parse(Plan("""{"speaker":1,"text":"a"},{"speaker":1,"text":"b","overlapWithPrevious":true}""")), "overlap needs distinct speakers");
        Rejects(() => MeetingPlanFile.Parse(Plan("""{"speaker":3,"text":"a"}""")), "speaker numbers are one-based and bounded");
        Rejects(() => MeetingPlanFile.Parse(Plan("""{"speaker":1,"text":"a"}""", speakers: 1)), "plans need two speakers");
        Rejects(() => MeetingPlanFile.Parse("""{"version":2,"title":"T","speakers":[],"turns":[]}"""), "unsupported version rejected");
        Rejects(() => MeetingPlanFile.Parse("not json"), "invalid JSON rejected");
        var multiline = MeetingPlanFile.Parse(Plan("""{"speaker":1,"text":"one\ntwo"},{"speaker":2,"text":"b","overlapWithPrevious":true}"""));
        Check(multiline.Text == "{{speaker_1}}: one two\n\n{{speaker_2}}: b" && multiline.OverlapTurnIndices.SequenceEqual([1]), "line breaks normalize and overlaps import");

        // Overlap groups dispatch together; start-turn restores the latest slide and skips earlier turns.
        var a = Guid.NewGuid().ToString(); var b = Guid.NewGuid().ToString();
        var turns = new RecallMeetingTurn[] {
            new(a, "v", "one", new("night-sky", 2)), new(a, "v", "two"),
            new(b, "v", "three", OverlapWithPrevious: true), new("local:0", "v", "four") };
        var fake = new FakeJobs();
        var completed = new List<int>();
        await RecallTurnRunner.RunAsync(turns, fake.Handle, _ => {}, CancellationToken.None, startAt: 1,
            completed: (index, job, skipped) => { if (!skipped && job["acceptedAtEpoch"] != null) completed.Add(index); });
        Check(fake.Events.SequenceEqual(["slide 2", "dispatch two", "dispatch three", "dispatch four"]), "start turn restores slide and dispatches overlap group");
        Check(completed.SequenceEqual([1, 2, 3]) && fake.Jobs.Count == 3, "start turn prepares only the selected suffix");
        Rejects(() => RecallTurnRunner.Validate([new(a, "v", "x", OverlapWithPrevious: true)]), "runner rejects a leading overlap");
        Rejects(() => RecallTurnRunner.Validate([new(a, "v", "x"), new(a, "v", "y", OverlapWithPrevious: true)]), "runner rejects same-speaker overlap");

        // The CLI run manager reports turn previews and history, and honors startTurn.
        var managerFake = new FakeJobs { Bots = [a, b] };
        var manager = new RecallRunManager(managerFake.Handle);
        var plan = new JsonArray(
            new JsonObject { ["botId"] = a, ["voice"] = "v", ["text"] = "first" },
            new JsonObject { ["botId"] = b, ["voice"] = "v", ["text"] = "second" },
            new JsonObject { ["botId"] = a, ["voice"] = "v", ["text"] = "third", ["overlapWithPrevious"] = true });
        var created = await manager.HandleAsync("meeting-create", new() { ["turns"] = plan });
        var meetingId = created["meeting"]!["id"]!.GetValue<string>();
        Check(created["meeting"]!["turns"]!.AsArray().Count == 3 && created["meeting"]!["turns"]![2]!["overlapWithPrevious"]!.GetValue<bool>(), "meeting-create returns the turn preview");
        try { await manager.HandleAsync("meeting-start", new() { ["id"] = meetingId, ["startTurn"] = 4 }); throw new Exception("Expected rejection"); }
        catch (AppException) { Console.WriteLine("PASS startTurn is bounded"); }
        await manager.HandleAsync("meeting-start", new() { ["id"] = meetingId, ["startTurn"] = 2 });
        JsonObject snapshot = new();
        for (int i = 0; i < 200; i++) {
            snapshot = (await manager.HandleAsync("meeting-status", new() { ["id"] = meetingId }))["meeting"]!.AsObject();
            if (snapshot["status"]!.GetValue<string>() is "finished" or "failed") break;
            await Task.Delay(20);
        }
        var statuses = snapshot["turns"]!.AsArray().Select(t => t!["status"]!.GetValue<string>()).ToArray();
        Check(snapshot["status"]!.GetValue<string>() == "finished" && statuses.SequenceEqual(["upcoming", "completed", "completed"]), "meeting-start --start-turn skips earlier turns");
        Check(snapshot["history"]!.AsArray().Select(h => h!["turn"]!.GetValue<int>()).SequenceEqual([2, 3]), "meeting history records completed turns");
        Check(managerFake.Events.SequenceEqual(["dispatch second", "dispatch third"]), "overlap group dispatched together from the CLI runner");
        var cli = BotSpeaker.Cli.RecallCommands.Build(["meeting-start", meetingId], new Dictionary<string, string?> { ["start-turn"] = "2" }, _ => "");
        Check(cli.Body["startTurn"]!.GetValue<int>() == 2, "CLI passes --start-turn");
        try { BotSpeaker.Cli.RecallCommands.Build(["meeting-status", meetingId], new Dictionary<string, string?> { ["start-turn"] = "2" }, _ => ""); throw new Exception("Expected rejection"); }
        catch (ArgumentException) { Console.WriteLine("PASS --start-turn is limited to meeting-start"); }

        // Ground truth uses seat keys and estimated timing.
        var root = Path.Combine(Path.GetTempPath(), "botspeaker-gt-" + Guid.NewGuid());
        try {
            var path = MeetingGroundTruth.Save("meeting", ["Ana", "Ana"], new HashSet<int> { 1 }, DateTimeOffset.UnixEpoch,
                [MeetingGroundTruth.Turn(1, "Ana", "Hello [laughs] there", 1.25, 2, local: true)], root,
                routing: new JsonObject { ["passed"] = true, ["micsReached"] = new JsonArray("CABLE Output") });
            var artifact = JsonNode.Parse(File.ReadAllText(path))!;
            Check(artifact["speakers"]![0]!["channel"]!.GetValue<string>() == "system" && artifact["speakers"]![1]!["channel"]!.GetValue<string>() == "mic"
                && artifact["routing"]!["passed"]!.GetValue<bool>(), "ground truth records each seat's recorder channel and the routing check");
            Check(artifact["schema"]!.GetValue<string>() == "gt_final_v1" && artifact["speakers"]![1]!["recorder"]!.GetValue<bool>()
                && artifact["turns"]![0]!["start_ms"]!.GetValue<int>() == 1250 && artifact["turns"]![0]!["text"]!.GetValue<string>() == "Hello  there",
                "ground truth artifact uses seat keys and estimated timing");
        } finally { if (Directory.Exists(root)) Directory.Delete(root, true); }

        // Removing a bot whose meeting ended succeeds; active-only listing hides departed bots.
        var ended = Guid.NewGuid().ToString(); var active = Guid.NewGuid().ToString();
        var http = new FakeHttp { Bots = new JsonArray(
            new JsonObject { ["id"] = ended, ["meeting_url"] = new JsonObject { ["meeting_id"] = "m" }, ["status_changes"] = new JsonArray(new JsonObject { ["code"] = "call_ended" }) },
            new JsonObject { ["id"] = active, ["meeting_url"] = new JsonObject { ["meeting_id"] = "m" }, ["status_changes"] = new JsonArray(new JsonObject { ["code"] = "in_waiting_room" }) }) };
        var controller = new RecallController(new AppModel(), new HttpClient(http));
        http.FailLeave = ended;
        await controller.HandleAsync("remove", new() { ["botId"] = ended });
        Console.WriteLine("PASS removing a bot that already left an ended meeting succeeds");
        http.FailLeave = active;
        try { await controller.HandleAsync("remove", new() { ["botId"] = active }); throw new Exception("Expected rejection"); }
        catch (AppException) { Console.WriteLine("PASS a bot still in its call keeps blocking removal"); }
        var listed = await controller.HandleAsync("list", new() { ["activeOnly"] = true });
        Check(listed["bots"]!.AsArray().Select(bot => bot!["id"]!.GetValue<string>()).SequenceEqual([active]), "active-only list hides departed bots");
    }
}
