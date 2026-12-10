using System.Net;
using System.Net.Http;
using System.Text.Json.Nodes;
using System.Windows.Threading;
using BotSpeaker;

internal static class Program
{
    [STAThread]
    static int Main()
    {
        var dispatcher = Dispatcher.CurrentDispatcher;
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(dispatcher));
        int exit = 0;
        dispatcher.InvokeAsync(async () => { try { await Run(); Console.WriteLine("All Recall tests passed."); } catch (Exception e) { Console.Error.WriteLine(e); exit = 1; } finally { dispatcher.BeginInvokeShutdown(DispatcherPriority.Normal); } });
        Dispatcher.Run(); return exit;
    }
    static void Check(bool condition, string label) { if (!condition) throw new Exception(label); Console.WriteLine("PASS " + label); }
    static async Task Reject(Func<Task> action, string label) { try { await action(); } catch (AppException) { Console.WriteLine("PASS " + label); return; } throw new Exception("Expected rejection: " + label); }
    static async Task Until(Func<bool> predicate) { for (int i = 0; i < 150 && !predicate(); i++) await Task.Delay(50); if (!predicate()) throw new Exception("Timed out"); }
    static async Task ListFilterCoverage()
    {
        var teams = new JsonObject { ["platform"] = "microsoft_teams", ["business_meeting_id"] = "9337497820900", ["business_meeting_password"] = "yB6iM2" };
        var http = new FakeHttp { Bots = new JsonArray(
            new JsonObject { ["id"] = Guid.NewGuid().ToString(), ["meeting_url"] = teams.DeepClone(), ["status_changes"] = new JsonArray(new JsonObject { ["code"] = "in_call_recording" }) },
            new JsonObject { ["id"] = Guid.NewGuid().ToString(), ["meeting_url"] = new JsonObject { ["meeting_id"] = "other" }, ["status_changes"] = new JsonArray(new JsonObject { ["code"] = "done" }) }) };
        var delays = new List<TimeSpan>();
        var controller = new RecallController(new AppModel(), new HttpClient(http)) { rateLimitDelay = (wait, _) => { delays.Add(wait); return Task.CompletedTask; } };
        await controller.HandleAsync("configure", new() { ["apiKey"] = "test-secret", ["region"] = "us-east-1" });
        http.Queries.Clear();
        var everything = await controller.HandleAsync("list", new() { ["all"] = true });
        Check(!http.Queries[^1].Contains("status=") && !http.Queries[^1].Contains("meeting_url=") && everything["bots"]!.AsArray().Count == 2, "an all-history list sends no server filters");
        var running = await controller.HandleAsync("list", new());
        Check(running["bots"]!.AsArray().Count == 1, "lists leave out bots that left their call by default");
        Check(RecallController.ActiveStatuses.All(status => http.Queries[^1].Contains("&status=" + status))
            && !RecallController.DepartedStatuses.Any(status => http.Queries[^1].Contains("status=" + status + "&") || http.Queries[^1].EndsWith("status=" + status)), "default lists filter by current status on the server");
        var scoped = await controller.HandleAsync("list", new() { ["meetingId"] = "9337497820900" });
        Check(http.Queries[^1].Contains("&meeting_url=https://teams.microsoft.com/meet/9337497820900?p=yB6iM2") && scoped["bots"]!.AsArray().Count == 1, "a meeting with a known join URL is filtered on the server");
        await controller.HandleAsync("list", new() { ["meetingId"] = "5550001112223" });
        Check(!http.Queries[^1].Contains("meeting_url="), "a meeting without a known join URL falls back to a full scan");
        http.ThrottleGets = 1;
        var retried = await controller.HandleAsync("list", new());
        Check(retried["ok"]!.GetValue<bool>() && delays.Count == 1 && delays[0] == TimeSpan.FromSeconds(3), "a throttled read waits for Retry-After and retries");
        http.ThrottleGets = 10;
        try { await controller.HandleAsync("list", new()); throw new Exception("Expected a rate-limit error"); }
        catch (AppException error) { Check(error.Message.Contains("rate-limited") && http.ThrottleGets == 7, "throttling gives up after two retries with a clear message"); }
        http.ThrottleGets = 0;
    }
    static async Task Run()
    {
        await PresentationCoverage.Run();
        await ParityCoverage.Run();
        await RecallCoverage.Run();
        var bulkHttp = new FakeHttp { Bots = new JsonArray() };
        var bulkController = new RecallController(new AppModel(), new HttpClient(bulkHttp));
        var bulkIds = Enumerable.Range(0, 4).Select(_ => Guid.NewGuid().ToString()).ToArray();
        for (var i = 0; i < bulkIds.Length; i++) bulkHttp.Bots.Add(new JsonObject {
            ["id"] = bulkIds[i], ["meeting_url"] = new JsonObject { ["meeting_id"] = i == 2 ? "other" : "target" },
            ["status_changes"] = new JsonArray(new JsonObject { ["code"] = i == 3 ? "done" : "in_call_recording" }) });
        bulkHttp.FailLeave = bulkIds[0];
        var bulk = await bulkController.HandleAsync("remove-all", new() { ["meetingId"] = "target" });
        Check(bulk["ok"]!.GetValue<bool>() == false && bulk["failures"]!.AsArray().Count == 1 && bulk["removed"]!.AsArray().Count == 1,
            "bulk removal reports partial failure and continues removing remaining bots");
        Check(bulkHttp.Leaves.SequenceEqual(bulkIds.Take(2)), "bulk removal excludes other meetings and finished bots");
        await Reject(() => bulkController.HandleAsync("remove-all", new()), "bulk removal requires a meeting scope");
        var handler = new FakeHttp();
        var controller = new RecallController(new AppModel(), new HttpClient(handler));
        string bot = Guid.NewGuid().ToString();
        JsonObject Speech(string text, string at = "now") => new() { ["botId"] = bot, ["text"] = text, ["at"] = at };
        JsonObject Job(string id) => controller.Status()["jobs"]!.AsArray().Select(x => x!.AsObject()).Single(x => x["id"]!.GetValue<string>() == id);
        string Id(JsonObject response) => response["job"]!["id"]!.GetValue<string>();
        Check(!controller.Status().ToJsonString().Contains("test-secret"), "status does not disclose credentials");
        var screen = await controller.HandleAsync("screenshare-start", new() { ["botId"] = bot.ToUpperInvariant() });
        Check(screen["screenshare"]?["state"]?.GetValue<string>() == "start_accepted", "screen share request accepted");
        var jpeg = Convert.FromBase64String(handler.Screens.Last().Body!["b64_data"]!.GetValue<string>());
        Check(handler.Screens.Last().Method == "POST" && jpeg.Length > 0 && jpeg[0] == 255 && jpeg[1] == 216, "screen share sends a bundled JPEG");
        var path = System.IO.Path.GetTempFileName();
        try {
            System.IO.File.WriteAllBytes(path, jpeg);
            var custom = SlideImage.Read(path);
            await controller.HandleAsync("screenshare-image", new() { ["botId"] = bot, ["jpeg"] = custom.Jpeg });
            Check(handler.Screens.Last().Body!["b64_data"]!.GetValue<string>() == custom.Jpeg, "chosen image goes to the presenting bot");
        } finally { System.IO.File.Delete(path); }
        await Reject(() => controller.HandleAsync("screenshare-image", new() { ["botId"] = bot, ["jpeg"] = "invalid" }), "invalid custom image rejected");
        var slideImages = new HashSet<string>();
        foreach (var deck in RecallController.SlideDecks) {
            for (int slide = 1; slide <= 8; slide++) {
                await controller.HandleAsync("screenshare-start", new() { ["botId"] = bot, ["preset"] = deck.Id, ["slide"] = slide });
                Check(slideImages.Add(handler.Screens.Last().Body!["b64_data"]!.GetValue<string>()), "each preset sends a distinct bundled slide");
            }
        }
        Check(slideImages.Count == 32, "four eight-slide presets are available");
        await Reject(() => controller.HandleAsync("screenshare-start", new() { ["botId"] = bot, ["preset"] = "missing" }), "invalid preset rejected");
        await Reject(() => controller.HandleAsync("screenshare-start", new() { ["botId"] = bot, ["slide"] = 9 }), "invalid slide rejected");
        await controller.HandleAsync("screenshare-stop", new() { ["botId"] = bot });
        Check(handler.Screens.Last().Method == "DELETE" && handler.Screens.Last().Body == null, "stop accepts empty 204 response");
        var screenCount = handler.Screens.Count;
        await Reject(() => controller.HandleAsync("screenshare-start", new() { ["botId"] = "bad" }), "screen share validates bot UUID");
        Check(handler.Screens.Count == screenCount, "invalid bot never reaches HTTP");
        handler.FailScreen = true;
        await Reject(() => controller.HandleAsync("screenshare-start", new() { ["botId"] = bot }), "rejected screen share propagates failure");
        Check(controller.ScreenShare(bot)?["state"]?.GetValue<string>() == "failed", "screen share failure remains visible");
        handler.FailScreen = false;
        handler.ScreenGate = new();
        var pendingScreen = controller.HandleAsync("screenshare-start", new() { ["botId"] = bot });
        await Until(() => controller.ScreenShare(bot)?["state"]?.GetValue<string>() == "starting");
        await Reject(() => controller.HandleAsync("screenshare-stop", new() { ["botId"] = bot }), "overlapping screen controls rejected");
        await Reject(() => controller.HandleAsync("remove", new() { ["botId"] = bot }), "removal waits for pending screen share");
        await Reject(() => controller.HandleAsync("configure", new()), "configuration cannot change mid-request");
        handler.ScreenGate.SetResult(); await pendingScreen; handler.ScreenGate = null;
        Check(!controller.HasPendingJobs, "screen request releases its lock");
        foreach (var action in new[] { "screenshare-start", "screenshare-stop" }) {
            var command = BotSpeaker.Cli.RecallCommands.Build([action, bot], new Dictionary<string, string?>(), _ => throw new Exception("Unexpected file read"));
            Check(command.Action == action && command.Body["botId"]?.GetValue<string>() == bot, "CLI screen-share request body");
        }
        await Reject(() => controller.HandleAsync("speak", Speech("bad", "2020-01-01T00:00:00Z")), "past timestamp rejected");
        await Reject(() => controller.HandleAsync("speak", Speech("bad", "2028-01-01T12:00:00")), "timezone required");
        var invalid = Speech("bad"); invalid["loop"] = true; invalid["repeat"] = 2;
        await Reject(() => controller.HandleAsync("speak", invalid), "loop and repeat conflict rejected");
        Check((RecallController.ParseTime("+5") - DateTimeOffset.UtcNow).TotalSeconds is > 4 and <= 5, "relative dispatch timestamp");
        var list = await controller.HandleAsync("list", new());
        Check(list["bots"]!.AsArray().Count == 2, "pagination includes both pages");
        Check(RecallController.MeetingId("https://teams.live.com/meet/123456?p=secret") == "123456", "Teams meeting URL normalized without password");
        Check(RecallController.MeetingId("https://teams.microsoft.com/l/meetup-join/19%3ameeting_abc%40thread.v2/0") == "19:meeting_abc@thread.v2", "Teams thread meeting ID decoded");
        Check(RecallController.MeetingId("938 075 776 919 2") == "9380757769192", "spaced meeting ID normalized");
        Check(RecallController.MeetingId("938\u00a0075\t776\n919 2") == "9380757769192", "pasted Unicode whitespace normalized");
        var scoped = await controller.HandleAsync("list", new() { ["meetingId"] = "https://teams.live.com/meet/meeting-one?p=secret" });
        Check(scoped["bots"]!.AsArray().Count == 1 && scoped["bots"]![0]!["meeting_id"]!.GetValue<string>() == "meeting-one", "meeting-scoped listing excludes other meetings");
        handler.HostileNext = true;
        await Reject(() => controller.HandleAsync("list", new()), "foreign pagination host rejected before credentials leave Recall");
        handler.HostileNext = false;
        await ListFilterCoverage();
        var invite = "https://teams.microsoft.com/meet/9396832529251?p=test%20pass%26code";
        Check(await controller.ResolveMeetingUrlAsync("  " + invite + "  ") == invite, "setup preserves the full Teams invite and encoded passcode");
        await Reject(() => controller.ResolveMeetingUrlAsync("939 683 252 925 1"), "setup rejects the reported unknown Teams ID before showing bot controls");
        await Reject(() => controller.ResolveMeetingUrlAsync(" "), "setup rejects an empty meeting");
        await Reject(() => controller.ResolveMeetingUrlAsync("http://teams.microsoft.com/meet/9396832529251"), "setup rejects insecure invite URLs");
        Check(handler.Created == null, "checking join details does not create a bot");
        const string pastedInvitation = """

                Microsoft Teams meeting

                  Join on your computer, mobile app or room device
                Click here to join the meeting

                    Meeting ID: 123 456 789 012 3

                    Passcode:   Ab73XY

                Download Teams | Join on the web

                Learn More  | Meeting options

            """;
        var parsedInvitation = RecallController.ParseMeetingInput(pastedInvitation);
        Check(parsedInvitation == ("1234567890123", "Ab73XY"), "clipboard invitation extracts ID and case-sensitive passcode without surrounding text");
        Check(await controller.ResolveMeetingUrlAsync(pastedInvitation) == "https://teams.microsoft.com/meet/1234567890123?p=Ab73XY", "full pasted invitation resolves without saved meeting history");
        Check(await controller.ResolveMeetingUrlAsync("123\u00a0456 789 012 3 &#x20;", "  aB&+?  ") == "https://teams.microsoft.com/meet/1234567890123?p=aB%26%2B%3F", "separate passcode is trimmed and URL encoded with Unicode and HTML whitespace in ID");
        Check(await controller.ResolveMeetingUrlAsync(pastedInvitation, "Replacement") == "https://teams.microsoft.com/meet/1234567890123?p=Replacement", "explicit passcode overrides invitation passcode");
        Check(RecallController.ParseMeetingInput("Microsoft Teams meeting\r\nMeeting ID:\t123 456\r\nPasscode:\tABC\r\nDownload Teams") == ("123456", "ABC"), "Windows line endings and tabs are accepted");
        Check(RecallController.ParseMeetingInput("Meeting ID: 123 456\nPasscode: ABC\nJoin " + invite).Meeting == invite, "embedded Teams join link takes precedence over numeric details");
        await Reject(() => controller.ResolveMeetingUrlAsync("Microsoft Teams meeting\nMeeting ID: 123 456"), "invitation without passcode requires saved join details");
        await Reject(() => controller.ResolveMeetingUrlAsync("not-a-meeting-id", "ABC"), "passcode cannot turn arbitrary text into a Teams URL");
        Check(handler.Created == null, "parsing invitations never creates a bot");
        await controller.HandleAsync("add", new() { ["meetingUrl"] = pastedInvitation });
        Check(handler.Created?["meeting_url"]?.GetValue<string>() == "https://teams.microsoft.com/meet/1234567890123?p=Ab73XY", "bot creation sends the resolved invitation URL");
        await controller.HandleAsync("add", new() { ["meetingUrl"] = "https://teams.example.test/meeting", ["name"] = "Test" });
        Check(handler.Created?["automatic_audio_output"]?["in_call_recording"]?["data"]?["kind"]?.GetValue<string>() == "mp3", "new bots enable audio output");
        handler.MeetingData = new JsonObject { ["platform"] = "microsoft_teams_live", ["meeting_id"] = "93274648695510", ["meeting_password"] = "test pass&code" };
        Check(await controller.ResolveMeetingUrlAsync("932 746 486 955 10") == "https://teams.live.com/meet/93274648695510?p=test%20pass%26code", "setup resolves a known ID with its saved passcode");
        await controller.HandleAsync("add", new() { ["meetingUrl"] = "932 746 486 955 10", ["name"] = "Resolved" });
        Check(handler.Created?["meeting_url"]?.GetValue<string>() == "https://teams.live.com/meet/93274648695510?p=test%20pass%26code", "add resolves spaced known ID and preserves encoded passcode");
        Check(!controller.Status().ToJsonString().Contains("test pass"), "join passcode not exposed in status");
        await Reject(() => controller.HandleAsync("add", new() { ["meetingUrl"] = "1111111111" }), "unknown ID requires invite rather than guessing");
        handler.MeetingData = null;
        var cancelled = Id(await controller.HandleAsync("speak", Speech("cancel-me", "+60")));
        await controller.HandleAsync("cancel", new() { ["id"] = cancelled });
        await Until(() => Job(cancelled)["status"]!.GetValue<string>() == "cancelled");
        Check(handler.Sent.Count == 0, "cancelled scheduled job never sent");
        var first = Id(await controller.HandleAsync("speak", Speech("slow-first")));
        var second = Id(await controller.HandleAsync("speak", Speech("fast-second")));
        await Until(() => handler.Sent.Count >= 2);
        Check(handler.Sent.SequenceEqual(new[] { "slow-first", "fast-second" }), "generation completion does not reorder due speech");
        await Until(() => Job(second)["status"]!.GetValue<string>() == "finished_dispatching");
        var repeating = Speech("repeat"); repeating["repeat"] = 2;
        var repeatId = Id(await controller.HandleAsync("speak", repeating));
        await Until(() => Job(repeatId)["status"]!.GetValue<string>() == "finished_dispatching");
        Check(handler.Sent.Count(x => x == "repeat") == 2, "finite repeats send exactly N clips");
        var looping = Speech("loop"); looping["loop"] = true;
        var loopId = Id(await controller.HandleAsync("speak", looping));
        await Until(() => handler.Sent.Contains("loop"));
        await controller.HandleAsync("cancel", new() { ["id"] = loopId });
        await Until(() => Job(loopId)["status"]!.GetValue<string>() == "cancelled");
        Check(handler.Sent.Count(x => x == "loop") == 1, "loop cancellation stops future sends");
        handler.FailAudio = true;
        var failed = Id(await controller.HandleAsync("speak", Speech("failure")));
        await Until(() => Job(failed)["status"]!.GetValue<string>() == "failed");
        Check(!Job(failed).ToJsonString().Contains("test-secret"), "API failures are reported without secret response bodies");
        var removed = Id(await controller.HandleAsync("speak", Speech("remove-me", "+60")));
        await controller.HandleAsync("remove", new() { ["botId"] = bot });
        await Until(() => Job(removed)["status"]!.GetValue<string>() == "cancelled");
        Check(handler.Left, "remove leaves call and cancels pending jobs");
        var speaker = new OrchestratedSpeakerConfiguration { Slot = 1, Role = "Product Manager", VoiceName = "Adam - Dominant, Firm" };
        Check(speaker.Name == "Adam" && speaker.CustomName == "", "unnamed speaker uses voice name without saving a custom override");
        speaker.VoiceName = "Alice — Clear and Engaging";
        Check(speaker.Name == "Alice", "default speaker name follows voice changes");
        speaker.Name = "  Taylor  "; speaker.VoiceName = "Brian - Warm";
        Check(speaker.Name == "Taylor" && speaker.CustomName == "Taylor", "user name survives voice changes and is available for per-template persistence");
        var restoredSpeaker = new OrchestratedSpeakerConfiguration { Slot = 1, Role = speaker.Role, VoiceName = speaker.VoiceName, Name = speaker.CustomName };
        Check(restoredSpeaker.Name == "Taylor", "saved custom name restores independently of voice name");
        speaker.Name = " ";
        Check(speaker.Name == "Brian" && speaker.CustomName == "", "clearing custom name restores the selected voice default");

        var preparedHttp = new FakeHttp();
        var preparedController = new RecallController(new AppModel(), new HttpClient(preparedHttp));
        JsonObject PreparedJob(string id) => preparedController.Status()["jobs"]!.AsArray().Single(j => j!["id"]!.GetValue<string>() == id)!.AsObject();
        await Reject(() => preparedController.HandleAsync("prepare", Speech("ambiguous timing", "+60")), "held preparation rejects a misleading playback timestamp");
        var readyId = Id(await preparedController.HandleAsync("prepare", new() { ["botId"] = bot, ["text"] = "slow-preloaded" }));
        await Until(() => PreparedJob(readyId)["status"]!.GetValue<string>() == "prepared");
        Check(preparedHttp.Sent.Count == 0, "preparing audio never starts remote playback");
        var heldId = Id(await preparedController.HandleAsync("prepare", new() { ["botId"] = bot, ["text"] = "held" }));
        await Until(() => PreparedJob(heldId)["status"]!.GetValue<string>() == "prepared");
        var dispatchClock = System.Diagnostics.Stopwatch.StartNew();
        await preparedController.HandleAsync("dispatch", new() { ["id"] = readyId });
        await Until(() => PreparedJob(readyId)["status"]!.GetValue<string>() == "finished_dispatching");
        Check(dispatchClock.Elapsed < TimeSpan.FromSeconds(1), "prepared zero-duration test clip has no two-second guard");
        Check(preparedHttp.Sent.SequenceEqual(new[] { "slow-preloaded" }), "only explicitly dispatched prepared clip plays");
        Check(PreparedJob(readyId)["acceptedAt"] != null && PreparedJob(readyId)["estimatedEndAt"] != null,
            "dispatch timing is reported as acceptance and estimated end");
        await preparedController.HandleAsync("cancel", new() { ["id"] = heldId });
        await Until(() => PreparedJob(heldId)["status"]!.GetValue<string>() == "cancelled");
        await Reject(() => preparedController.HandleAsync("dispatch", new() { ["id"] = heldId }), "cancelled prepared clip cannot dispatch");

        var sentTurns = new List<string>();
        var polls = 0;
        var currentJob = "";
        var fail = false;
        var cancellationSent = false;
        using var stopRun = new CancellationTokenSource();
        var cancelOnPoll = false;
        var preparedTurns = new Dictionary<string, JsonObject>();
        Task<JsonObject> MeetingRequest(string action, JsonObject body) {
            if (action == "prepare") {
                var preparedId = Guid.NewGuid().ToString(); preparedTurns[preparedId] = body;
                return Task.FromResult(new JsonObject { ["job"] = new JsonObject { ["id"] = preparedId } });
            }
            if (action == "dispatch") {
                Check(preparedTurns.Count >= 2, "all turns prepared before dispatch");
                Check(currentJob.Length == 0, "next speaker waits for prior clip completion");
                currentJob = body["id"]!.GetValue<string>(); polls = 0;
                sentTurns.Add(preparedTurns[currentJob]["botId"]!.GetValue<string>());
                return Task.FromResult(new JsonObject { ["job"] = new JsonObject { ["id"] = currentJob } });
            }
            if (action == "cancel") { currentJob = ""; cancellationSent = true; return Task.FromResult(new JsonObject()); }
            if (currentJob.Length == 0) return Task.FromResult(new JsonObject { ["jobs"] = new JsonArray(preparedTurns.Keys.Select(id => (JsonNode)new JsonObject { ["id"] = id, ["status"] = "prepared" }).ToArray()) });
            var id = currentJob;
            var state = fail ? "failed" : ++polls >= 3 ? "finished_dispatching" : "dispatched";
            if (state == "finished_dispatching") currentJob = "";
            if (cancelOnPoll) stopRun.Cancel();
            return Task.FromResult(new JsonObject { ["jobs"] = new JsonArray(new JsonObject { ["id"] = id, ["status"] = state }) });
        }
        RecallMeetingTurn[] plan = [new("speaker-one", "voice-one", "First"), new("speaker-two", "voice-two", "Second")];
        await RecallTurnRunner.RunAsync(plan, MeetingRequest, _ => {}, default);
        Check(sentTurns.SequenceEqual(new[] { "speaker-one", "speaker-two" }), "meeting dispatches speakers in turn order");
        sentTurns.Clear(); cancellationSent = false;
        bool skipTurn = false;
        await RecallTurnRunner.RunAsync(plan, MeetingRequest, index => skipTurn = index == 0, default, () => skipTurn && currentJob.Length > 0);
        Check(cancellationSent && sentTurns.SequenceEqual(new[] { "speaker-one", "speaker-two" }), "skip cancels only current turn and continues with next speaker");
        sentTurns.Clear(); cancellationSent = false;
        await RecallTurnRunner.RunAsync(plan, MeetingRequest, index => skipTurn = index == 1, default, () => skipTurn);
        Check(cancellationSent && sentTurns.SequenceEqual(new[] { "speaker-one" }), "skipping final turn before dispatch finishes without sending it");

        sentTurns.Clear(); fail = true;
        try { await RecallTurnRunner.RunAsync(plan, MeetingRequest, _ => {}, default); throw new Exception("Expected speech failure"); }
        catch (InvalidOperationException) { Check(sentTurns.Count == 1, "speech failure prevents later turns"); }
        currentJob = ""; sentTurns.Clear(); fail = false; cancelOnPoll = true;
        try { await RecallTurnRunner.RunAsync(plan, MeetingRequest, _ => {}, stopRun.Token); throw new Exception("Expected cancellation"); }
        catch (OperationCanceledException) { Check(cancellationSent && sentTurns.Count == 1, "stopping cancels active speech and prevents later turns"); }

        var shutdownHttp = new FakeHttp();
        var shutdownController = new RecallController(new AppModel(), new HttpClient(shutdownHttp));
        await shutdownController.HandleAsync("speak", new() { ["botId"] = bot, ["text"] = "shutdown scheduled", ["at"] = "+60" });
        await shutdownController.HandleAsync("prepare", new() { ["botId"] = bot, ["text"] = "shutdown held" });
        Check(shutdownController.HasPendingJobs, "pending Recall work requires quit confirmation");
        await shutdownController.CancelPendingJobsAsync();
        Check(!shutdownController.HasPendingJobs, "quit awaits every cancelled Recall job");
        Check(shutdownController.Status()["jobs"]!.AsArray().All(job => job!["status"]!.GetValue<string>() == "cancelled"), "quit cancels both scheduled and held speech");
        Check(shutdownHttp.Sent.Count == 0, "quit does not dispatch pending speech");
        await shutdownController.CancelPendingJobsAsync();
        Check(!shutdownController.HasPendingJobs, "repeated cleanup is safe");

        var preparingIds = new List<string>();
        var cleanedIds = new List<string>();
        var preparationDispatches = 0;
        Task<JsonObject> FailedPreparation(string action, JsonObject body) {
            if (action == "prepare") {
                var id = Guid.NewGuid().ToString(); preparingIds.Add(id);
                return Task.FromResult(new JsonObject { ["job"] = new JsonObject { ["id"] = id } });
            }
            if (action == "cancel") { cleanedIds.Add(body["id"]!.GetValue<string>()); return Task.FromResult(new JsonObject()); }
            if (action == "dispatch") preparationDispatches++;
            return Task.FromResult(new JsonObject { ["jobs"] = new JsonArray(preparingIds.Select((id, index) => (JsonNode)new JsonObject {
                ["id"] = id, ["status"] = index == 0 ? "prepared" : "failed", ["error"] = "Synthesis failed"
            }).ToArray()) });
        }
        try { await RecallTurnRunner.RunAsync(plan, FailedPreparation, _ => {}, default); throw new Exception("Expected preparation failure"); }
        catch (InvalidOperationException) {
            Check(preparationDispatches == 0 && cleanedIds.SequenceEqual(preparingIds), "preparation failure cancels every held job without partial playback");
        }

    }
}

sealed class FakeHttp : HttpMessageHandler
{
    public List<(string Method, JsonObject? Body)> Screens = [];
    public bool FailScreen;
    public TaskCompletionSource? ScreenGate;
    public JsonArray? Bots;
    public string? FailLeave;
    public List<string> Leaves = [];
    public bool HostileNext, FailAudio, Left;
    public JsonObject? Created;
    public JsonObject? MeetingData;
    public List<string> Sent = [];
    public List<string> Queries = [];
    public int ThrottleGets;
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
    {
        if (request.Headers.Authorization?.Parameter != "test-secret") throw new Exception("Missing auth");
        if (request.Method == HttpMethod.Get) Queries.Add(Uri.UnescapeDataString(request.RequestUri!.Query));
        if (request.Method == HttpMethod.Get && ThrottleGets > 0)
        {
            ThrottleGets--;
            var throttled = new HttpResponseMessage(HttpStatusCode.TooManyRequests) { Content = new StringContent("slow down") };
            throttled.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.FromSeconds(3));
            return throttled;
        }
        var path = request.RequestUri!.AbsolutePath;
        if (path.EndsWith("output_screenshare/")) {
            var screenBody = request.Content == null ? null : JsonNode.Parse(await request.Content.ReadAsStringAsync(token))!.AsObject();
            Screens.Add((request.Method.Method, screenBody));
            if (ScreenGate != null) await ScreenGate.Task;
            if (FailScreen) return new(HttpStatusCode.Forbidden) { Content = new StringContent("denied") };
            return request.Method == HttpMethod.Delete ? new(HttpStatusCode.NoContent) { Content = new StringContent("") } : Ok(new());
        }
        if (request.Method == HttpMethod.Get)
        {
            if (Bots != null && Bots.FirstOrDefault(b => path.EndsWith($"/bot/{b?["id"]}/")) is JsonNode single) return Ok(single.DeepClone().AsObject());
            if (Bots != null) return Ok(new() { ["results"] = Bots.DeepClone() });
            var next = request.RequestUri.Query.Contains("cursor") ? null : HostileNext ? "https://evil.example/api/v1/bot/" : request.RequestUri.GetLeftPart(UriPartial.Authority) + "/api/v1/bot/?cursor=2";
            return Ok(new JsonObject { ["results"] = new JsonArray(new JsonObject { ["id"] = Guid.NewGuid().ToString(), ["meeting_url"] = MeetingData?.DeepClone() ?? new JsonObject { ["meeting_id"] = request.RequestUri.Query.Contains("cursor") ? "meeting-two" : "meeting-one" } }), ["next"] = next });
        }
        var body = JsonNode.Parse(await request.Content!.ReadAsStringAsync(token))!.AsObject();
        if (path.EndsWith("output_audio/"))
        {
            if (FailAudio) return new(HttpStatusCode.TooManyRequests) { Content = new StringContent("test-secret") };
            Sent.Add(System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(body["b64_data"]!.GetValue<string>())));
        }
        else if (path.EndsWith("leave_call/")) {
            Left = true;
            var id = path.Split('/')[4]; Leaves.Add(id);
            if (id == FailLeave) return new(HttpStatusCode.ServiceUnavailable) { Content = new StringContent("temporary failure") };
        }
        else Created = body;
        return Ok(new() { ["id"] = Guid.NewGuid().ToString() });
    }
    static HttpResponseMessage Ok(JsonObject body) => new(HttpStatusCode.OK) { Content = new StringContent(body.ToJsonString()) };
}
