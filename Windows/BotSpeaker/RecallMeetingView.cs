using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;

namespace BotSpeaker;

/// <summary>Retained by the main window so navigation never loses an active run or bot mapping.</summary>
public sealed class RecallMeetingView : UserControl
{
    public event EventHandler? ChooseScriptRequested;
    private readonly AppModel model;
    private readonly OrchestrationController source;
    private readonly string templateId;
    public string TemplateId => templateId;
    public bool HasPendingWork => busy || run != null || speakers.Any(speaker => speaker.Bot.Length > 0);
    public async Task PrepareForExitAsync()
    {
        while (busy || run != null)
        {
            run?.Cancel();
            await Task.Delay(100);
        }
        foreach (var speaker in speakers.Where(speaker => speaker.Bot.Length > 0))
        {
            await model.Recall.HandleAsync("remove", new() { ["botId"] = speaker.Bot });
            speaker.Bot = "";
            speaker.Status = "Not added";
        }
        step = Math.Min(step, 1);
        Render();
    }
    private readonly StackPanel root = new(), body = new();
    private readonly TextBlock message = new() { TextWrapping = TextWrapping.Wrap, Margin = new(0,8,0,8) };
    private readonly TextBox meeting = new() { MinHeight = 28, Padding = new(5) };
    private readonly List<Speaker> speakers;
    private readonly List<OrchestratedScriptTurn> turns;
    private readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromSeconds(10) };
    private readonly Dictionary<int, TextBlock> statuses = [];
    private CancellationTokenSource? run;
    private int step;
    private bool busy, refreshing;
    private string selectedMeeting = "";
    private readonly CheckBox includeHost = new() { Content = "Include this computer as speaker 1", IsChecked = false, Margin = new(0,8,0,6) };
    private readonly TextBox hostName = new() { MinHeight = 28, Padding = new(5) };
    private bool IsHost(int index) => includeHost.IsChecked == true && index == 0;
    private string SpeakerName(int index) => IsHost(index) ? hostName.Text.Trim() : speakers[index].Name;
    private sealed class Speaker
    {
        public required OrchestratedSpeakerConfiguration Configuration;
        public string Name { get => Configuration.Name; set => Configuration.Name = value; }
        public string Voice { get => Configuration.VoiceId; set => Configuration.VoiceId = value; }
        public string Bot = "", Status = "Not added";
    }
    public RecallMeetingView(AppModel model, OrchestrationController source)
    {
        this.model = model; this.source = source; templateId = source.SelectedTemplate.Id;
        speakers = source.SpeakerConfigurations.Select(s => new Speaker {
            Configuration = new() { Slot = s.Slot, Role = s.Role, Name = s.CustomName,
                VoiceId = s.VoiceId, VoiceName = s.VoiceName } }).ToList();
        turns = source.SelectedTemplate.ParseTurns(source.MeetingScriptText);
        meeting.Text = model.Settings.LastRecallMeeting;
        root.Margin = new(22);
        root.Children.Add(new TextBlock { Text = "Recall.ai · " + source.SelectedTemplate.Title, FontSize = 22, FontWeight = FontWeights.Bold, TextWrapping = TextWrapping.Wrap });
        root.Children.Add(message);
        var screenshare = new RecallScreenShareView(model.Recall, () => speakers.Where(s => !string.IsNullOrEmpty(s.Bot)).Select(s => new RecallScreenShareView.Bot(s.Bot, s.Name, s.Status)).ToArray());
        root.Children.Add(screenshare); root.Children.Add(body);
        screenshare.Visibility = Visibility.Collapsed;
        timer.Tick += (_, _) => screenshare.Visibility = step > 0 ? Visibility.Visible : Visibility.Collapsed;
        Content = new ScrollViewer { Content = root, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        timer.Tick += async (_, _) => { if (step > 0 && !busy) await SafeRefresh(); };
        Loaded += async (_, _) => { timer.Start(); await model.LoadVoicesIfNeededAsync(); Render(); };
        Unloaded += (_, _) => timer.Stop();
        Render();
    }
    private Button Button(string title, Func<Task> action)
    {
        var button = new Button { Content = title, HorizontalAlignment = HorizontalAlignment.Left, Padding = new(12,5,12,5), Margin = new(0,6,8,6), IsEnabled = !busy && run == null };
        if (title is "Continue to bots" or "Arrange turns" or "Start meeting") {
            button.Background = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(46,107,214));
            button.Foreground = System.Windows.Media.Brushes.White;
            button.BorderThickness = new(0); button.FontWeight = FontWeights.Bold;
        }
        button.Click += async (_, _) => {
            if (busy || run != null) return;
            busy = true; body.IsEnabled = false;
            try { message.Text = ""; await action(); }
            catch (Exception error) { message.Text = error.Message; }
            finally { busy = false; body.IsEnabled = true; Render(); }
        };
        return button;
    }
    private void Render()
    {
        if (run != null) return;
        body.Children.Clear(); statuses.Clear();
        body.Children.Add(new TextBlock { Text = "1  Meeting   →   2  Speaker bots   →   3  Arrange turns", Margin = new(0,8,0,16) });
        if (step == 0)
        {
            body.Children.Add(Button("Back to scripts", () => { ChooseScriptRequested?.Invoke(this, EventArgs.Empty); return Task.CompletedTask; }));
            if (!model.Recall.Configured) body.Children.Add(new RecallView(model, settingsOnly: true));
            body.Children.Add(new TextBlock { Text = "Meeting URL or ID", Margin = new(0,8,0,6) });
            body.Children.Add(meeting);
            body.Children.Add(includeHost);
            body.Children.Add(new TextBlock { Text = "Host name shown in the meeting" });
            body.Children.Add(hostName);
            body.Children.Add(new TextBlock { Text = "Host mode invites one fewer bot. Select CABLE Input in BotSpeaker, CABLE Output as the meeting microphone, and unmute yourself.", TextWrapping = TextWrapping.Wrap });
            body.Children.Add(new TextBlock { Text = "For a new meeting, paste its full invite link, including any passcode.", Margin = new(0,6,0,6) });
            body.Children.Add(Button("Continue to bots", () => {
                if (!model.Recall.Configured) throw new AppException("Configure Recall first.");
                if (includeHost.IsChecked == true && string.IsNullOrWhiteSpace(hostName.Text)) throw new AppException("Enter the host name shown in the meeting.");
                selectedMeeting = meeting.Text.Trim();
                if (selectedMeeting.Length == 0) throw new AppException("Enter a meeting URL or ID.");
                if (selectedMeeting.Contains("://") && (!Uri.TryCreate(selectedMeeting, UriKind.Absolute, out var uri) || uri.Scheme != "https")) throw new AppException("Use an HTTPS meeting URL.");
                model.Settings.LastRecallMeeting = selectedMeeting; model.Settings.Save(); step = 1;
                return Task.CompletedTask;
            }));
            return;
        }
        body.Children.Add(new TextBlock { Text = "Meeting " + RecallController.MeetingId(selectedMeeting), Margin = new(0,0,0,10) });
        if (step == 1)
        {
            body.Children.Add(new TextBlock { Text = "Arrange turns adds any missing speaker bots to your meeting. Admit them from the lobby if needed.", TextWrapping = TextWrapping.Wrap });
            for (int i = 0; i < speakers.Count; i++)
            {
                int index = i; var speaker = speakers[i];
                var row = new StackPanel { Margin = new(0,10,0,8) };
                var name = new TextBox { Text = speaker.Name, Padding = new(5), MinHeight = 28, IsEnabled = speaker.Bot.Length == 0 };
                bool updatingName = false;
                name.TextChanged += (_, _) => {
                    if (updatingName) return;
                    speaker.Name = name.Text;
                    source.SaveRecallSpeakerConfiguration(templateId, speaker.Configuration);
                };
                name.LostFocus += (_, _) => { updatingName = true; name.Text = speaker.Name; updatingName = false; };
                row.Children.Add(new TextBlock { Text = IsHost(i) ? $"Speaker 1 · This PC · {SpeakerName(i)}" : $"Speaker {i + 1}" });
                if (!IsHost(i)) row.Children.Add(name);
                var voice = new ComboBox { ItemsSource = model.Voices, DisplayMemberPath = "DisplayName", SelectedValuePath = "Id", SelectedValue = speaker.Voice, Height = 24, Padding = new(6,1,6,1), Margin = new(0,6,0,0) };
                voice.SelectionChanged += (_, _) => {
                    if (voice.SelectedValue is not string value) return;
                    if (speaker.Bot.Length > 0 && speaker.Configuration.CustomName.Length == 0) speaker.Name = speaker.Name;
                    speaker.Voice = value;
                    // Never blank the stored name: an unnamed speaker is named after its voice,
                    // and an empty name falls back to the {{speaker_n}} placeholder.
                    speaker.Configuration.VoiceName = model.Voices.FirstOrDefault(v => v.Id == value)?.Name
                        ?? $"Voice ID {value[..Math.Min(8, value.Length)]}…";
                    source.SaveRecallSpeakerConfiguration(templateId, speaker.Configuration);
                    updatingName = true; name.Text = speaker.Name; updatingName = false;
                };
                row.Children.Add(voice);
                var actions = new StackPanel { Orientation = Orientation.Horizontal };
                if (speaker.Bot.Length > 0) actions.Children.Add(Button("Remove bot", async () => {
                    await model.Recall.HandleAsync("remove", new() { ["botId"] = speaker.Bot });
                    speaker.Bot = ""; speaker.Status = "Not added";
                }));
                var status = new TextBlock { Text = IsHost(i) ? "This PC · selected app output" : speaker.Status, VerticalAlignment = VerticalAlignment.Center }; statuses[index] = status;
                actions.Children.Add(status); row.Children.Add(actions); body.Children.Add(row);
            }
            var footer = new WrapPanel();
            if (speakers.All(s => s.Bot.Length == 0)) footer.Children.Add(Button("Change meeting", () => { step = 0; return Task.CompletedTask; }));
            footer.Children.Add(Button("Refresh bots", Refresh));
            footer.Children.Add(RemoveAllBotsButton());

            footer.Children.Add(Button("Arrange turns", async () => {
                if (speakers.Any(s => string.IsNullOrWhiteSpace(s.Name) || string.IsNullOrWhiteSpace(s.Voice))) throw new AppException("Enter a name and choose a voice for every speaker.");
                foreach (var speaker in speakers.Where((s, index) => !IsHost(index) && s.Bot.Length == 0)) {
                    message.Text = "Adding " + speaker.Name + " to the meeting…";
                    var result = await model.Recall.HandleAsync("add", new() { ["meetingUrl"] = selectedMeeting, ["name"] = speaker.Name.Trim() });
                    speaker.Bot = result["bot"]!["id"]!.GetValue<string>();
                    speaker.Status = result["bot"]?["status"]?.GetValue<string>() ?? "Joining";
                }
                step = 2;
                message.Text = "Speaker bots have been sent to the meeting. Admit them from the lobby if needed.";
                await SafeRefresh();
            })); body.Children.Add(footer);
            return;
        }
        body.Children.Add(new TextBlock { Text = "All speech is prepared before playback. Turns then run with no added pause. Separate bots may still have small gaps or overlap because Recall does not confirm playback timing.", TextWrapping = TextWrapping.Wrap });
        for (int i = 0; i < speakers.Count; i++) {
            var status = new TextBlock { Text = SpeakerName(i) + ": " + (IsHost(i) ? "This PC" : speakers[i].Status), Margin = new(0,2,0,2) };
            statuses[i] = status; body.Children.Add(status);
        }
        var buttons = new WrapPanel();
        buttons.Children.Add(Button("Back to bots", () => { step = 1; return Task.CompletedTask; }));
        buttons.Children.Add(RemoveAllBotsButton());
        buttons.Children.Add(Button("Add turn", () => { turns.Add(new(0,"Enter speech here.")); return Task.CompletedTask; }));
        buttons.Children.Add(Button("Start meeting", Start)); body.Children.Add(buttons);
        for (int i = 0; i < turns.Count; i++)
        {
            int index = i; var turn = turns[i];
            var row = new StackPanel { Margin = new(0,10,0,8) };
            var actions = new WrapPanel();
            actions.Children.Add(new TextBlock { Text = $"{i + 1}. ", VerticalAlignment = VerticalAlignment.Center });
            var speaker = new ComboBox { ItemsSource = Enumerable.Range(0, speakers.Count).Select(SpeakerName).ToArray(), SelectedIndex = turn.SpeakerIndex, MinWidth = 180, Height = 28, VerticalAlignment = VerticalAlignment.Center };
            speaker.SelectionChanged += (_, _) => { if (speaker.SelectedIndex >= 0) turns[index] = turns[index] with { SpeakerIndex = speaker.SelectedIndex }; };
            actions.Children.Add(speaker);
            if (i > 0) actions.Children.Add(Button("↑", () => { (turns[index-1],turns[index]) = (turns[index],turns[index-1]); return Task.CompletedTask; }));
            if (i < turns.Count-1) actions.Children.Add(Button("↓", () => { (turns[index+1],turns[index]) = (turns[index],turns[index+1]); return Task.CompletedTask; }));
            actions.Children.Add(Button("Remove turn", () => { turns.RemoveAt(index); return Task.CompletedTask; }));
            row.Children.Add(actions);
            var slides = new ComboBox { MinWidth = 220, HorizontalAlignment = HorizontalAlignment.Left };
            slides.Items.Add(new ComboBoxItem { Content = "Keep current slide" });
            slides.SelectedIndex = 0;
            foreach (var deck in RecallController.SlideDecks) {
                for (int n = 0; n < deck.Titles.Length; n++) {
                    var cue = new MeetingSlide(deck.Id, n + 1);
                    var option = new ComboBoxItem { Content = $"{deck.Name} · {n + 1}. {deck.Titles[n]}", Tag = cue };
                    slides.Items.Add(option);
                    if (turn.SlideCue == cue) slides.SelectedItem = option;
                }
            }
            slides.SelectionChanged += (_, _) => turns[index] = turns[index] with { SlideCue = (slides.SelectedItem as ComboBoxItem)?.Tag as MeetingSlide };
            row.Children.Add(slides);
            var text = new TextBox { Text = Resolve(turn.Text), AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, MinHeight = 70, MaxHeight = 150, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Padding = new(5) };
            text.TextChanged += (_, _) => turns[index] = turns[index] with { Text = text.Text };
            row.Children.Add(text); body.Children.Add(row);
        }

    }
    private Button RemoveAllBotsButton()
    {
        var button = Button("Remove all bots", async () => {
            var failures = new List<string>();
            foreach (var speaker in speakers.Where(s => s.Bot.Length > 0)) {
                try {
                    await model.Recall.HandleAsync("remove", new() { ["botId"] = speaker.Bot });
                    speaker.Bot = ""; speaker.Status = "Not added";
                } catch (Exception error) { failures.Add(speaker.Name + ": " + error.Message); }
            }
            // Return to bot setup so a new run recreates removed speakers.
            step = 1;
            message.Text = failures.Count == 0 ? "All speaker bots removed." : "Some bots could not be removed. Retry Remove all bots.\n" + string.Join("\n", failures);
        });
        button.IsEnabled = !busy && run == null && speakers.Any(s => s.Bot.Length > 0);
        return button;
    }

    private string Resolve(string text) { for (int i=0; i<speakers.Count; i++) text = text.Replace($"{{{{speaker_{i+1}}}}}", SpeakerName(i)); return text; }
    private async Task Refresh()
    {
        if (refreshing) return;
        refreshing = true;
        try {
            var result = await model.Recall.HandleAsync("list", new() { ["meetingId"] = selectedMeeting });
            foreach (var (speaker,index) in speakers.Select((s,i)=>(s,i))) {
                if (speaker.Bot.Length == 0) continue;
                var bot = result["bots"]!.AsArray().FirstOrDefault(b => b?["id"]?.GetValue<string>() == speaker.Bot);
                speaker.Status = bot?["status"]?.GetValue<string>() ?? "Unavailable";
                if (statuses.TryGetValue(index, out var label)) label.Text = step == 2 ? speaker.Name + ": " + speaker.Status : speaker.Status;
            }
        } finally { refreshing = false; }
    }
    private async Task SafeRefresh() { try { await Refresh(); } catch (Exception error) { message.Text = error.Message; } }
    private async Task Start()
    {
        if (turns.Count == 0 || turns.Any(t => string.IsNullOrWhiteSpace(t.Text))) throw new AppException("Add nonempty speech for each turn.");
        await Refresh();
        if (speakers.Where((_, index) => !IsHost(index)).Any(s => s.Status != "in_call_recording")) throw new AppException("Wait until every speaker bot is in_call_recording. Admit bots from the lobby if needed.");
        run = new();
        body.Children.Clear(); body.IsEnabled = true;
        var stop = new Button { Content = "Stop meeting", Padding = new(12,5,12,5), HorizontalAlignment = HorizontalAlignment.Left };
        bool skipRequested = false;
        var skip = new Button { Content = "Skip turn", Padding = new(12,5,12,5), Margin = new(0,0,8,0) };
        skip.IsEnabled = false;
        skip.Click += (_, _) => { skipRequested = true; skip.IsEnabled = false; };
        stop.Click += (_, _) => { run?.Cancel(); stop.IsEnabled = false; skip.IsEnabled = false; };
        var actions = new StackPanel { Orientation = Orientation.Horizontal };
        actions.Children.Add(skip); actions.Children.Add(stop); body.Children.Add(actions);
        body.Children.Add(new TextBlock { Text = "Skip advances to the next turn. Audio already sent may finish playing over the next speaker.", TextWrapping = TextWrapping.Wrap, Margin = new(0,8,0,0) });
        try {
            using var host = includeHost.IsChecked == true ? model.CreateLocalMeetingSpeech(model.Recall.HandleAsync, run.Token) : null;
            var plan = turns.Select(t => new RecallMeetingTurn(IsHost(t.SpeakerIndex) ? "local" : speakers[t.SpeakerIndex].Bot, speakers[t.SpeakerIndex].Voice, Resolve(t.Text), t.SlideCue)).ToArray();
            Func<string, JsonObject, Task<JsonObject>> request = host == null ? model.Recall.HandleAsync : host.HandleAsync;
            await RecallTurnRunner.RunAsync(plan, request, index => {
                skipRequested = false; skip.IsEnabled = true;
                message.Text = $"Turn {index+1} of {plan.Length} · {SpeakerName(turns[index].SpeakerIndex)}\n\n{plan[index].Text}";
            }, run.Token, () => skipRequested, index => {
                message.Text = $"Preparing speech {index+1} of {plan.Length} before playback…";
            });
            message.Text = "All turns dispatched. Use Remove all bots to disconnect the speaker bots from the meeting.";
        }
        catch (OperationCanceledException) { message.Text = "Stopped. Audio already sent may finish playing. Use Remove all bots to disconnect the speaker bots from the meeting."; }
        finally { run.Dispose(); run = null; }
    }
}
