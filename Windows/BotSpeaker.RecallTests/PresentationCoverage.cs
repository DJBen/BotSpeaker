using System.Text.Json.Nodes;
using BotSpeaker;

internal static class PresentationCoverage
{
    internal static async Task Run()
    {
        var library = OrchestratedMeetingTemplate.All.Single(plan => plan.Id == "library-open-house");
        var turnsBySeat = library.ParseTurns(library.Text).ToLookup(turn => turn.SpeakerIndex);
        if (library.SpeakerCount != 15 || library.DefaultSpeakerNames.Distinct().Count() != 15 ||
            Enumerable.Range(0, 15).Any(seat => turnsBySeat[seat].Count() != 2))
            throw new Exception("Expected two turns for each of fifteen library speakers.");

        foreach (var deck in RecallController.SlideDecks) {
            var template = OrchestratedMeetingTemplate.All.Single(plan => plan.Id == "present-" + deck.Id);
            var turns = template.ParseTurns(template.Text);
            var slides = turns.Where(turn => turn.SlideCue != null).Select(turn => turn.SlideCue);
            var expected = Enumerable.Range(1, deck.Titles.Length).Select(n => new MeetingSlide(deck.Id, n));
            if (!slides.SequenceEqual(expected)) throw new Exception($"Incorrect slide sequence for {deck.Name}.");
        }
        var events = new List<string>();
        var jobs = new Dictionary<string, string>();
        var presenter = Guid.NewGuid().ToString();
        var turnsToRun = new RecallMeetingTurn[] {
            new("local", "voice", "Opening", new("juniper-coffee", 1)),
            new(presenter, "voice", "Reply"),
            new("local", "voice", "Result", new("juniper-coffee", 5))
        };
        await RecallTurnRunner.RunAsync(turnsToRun, (action, body) => {
            JsonObject response = new();
            switch (action) {
                case "prepare":
                    string id = jobs.Count.ToString();
                    jobs[id] = "prepared";
                    response["job"] = new JsonObject { ["id"] = id };
                    break;
                case "screenshare-start":
                    if ((string?)body["botId"] != presenter || (string?)body["preset"] != "juniper-coffee")
                        throw new Exception("Slide sent to wrong presenter or deck.");
                    events.Add("slide " + body["slide"]);
                    break;
                case "dispatch":
                    var job = (string)body["id"]!;
                    events.Add("speak " + job);
                    jobs[job] = "finished_dispatching";
                    break;
                case "status":
                    response["jobs"] = new JsonArray(jobs.Select(pair =>
                        (JsonNode)new JsonObject { ["id"] = pair.Key, ["status"] = pair.Value }).ToArray());
                    break;
            }
            return Task.FromResult(response);
        }, _ => {}, CancellationToken.None);
        if (!events.SequenceEqual(["slide 1", "speak 0", "speak 1", "slide 5", "speak 2"]))
            throw new Exception("Slide cue and speech dispatch order changed.");
        Console.WriteLine("PASS four presentation plans and mixed local/remote slide dispatch");
    }
}
