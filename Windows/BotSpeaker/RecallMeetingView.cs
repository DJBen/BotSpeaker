using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;

namespace BotSpeaker;

/// <summary>Retained by the main window so navigation never loses an active run or bot mapping.
/// Any number of speakers can play on this PC; when every speaker is local, Recall is not used.</summary>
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

    private sealed class Speaker
    {
        public required OrchestratedSpeakerConfiguration Configuration;
        public string Name { get => Configuration.Name; set => Configuration.Name = value; }
        public string Voice { get => Configuration.VoiceId; set => Configuration.VoiceId = value; }
        public string Bot = "", Status = "Not added";
    }
    private sealed class Turn(int speaker, string text, MeetingSlide? slideCue = null, bool overlap = false)
    {
        public int SpeakerIndex = speaker;
        public string Text = text;
        public MeetingSlide? SlideCue = slideCue;
        public bool OverlapWithPrevious = overlap;
        public string Status = "Upcoming";
        public readonly List<string> History = [];
    }
    private sealed record TimelineRow(Border Card, TextBlock Status, TextBlock History);

    private readonly StackPanel root = new(), body = new(), timeline = new();
    private readonly WrapPanel footer = new() { Margin = new(22, 8, 22, 8) };
    private readonly TextBlock title = new() { FontSize = 22, FontWeight = FontWeights.Bold, TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock steps = new() { Foreground = Brushes.Gray, Margin = new(0, 6, 0, 4) };
    private readonly TextBlock message = new() { TextWrapping = TextWrapping.Wrap, Margin = new(0,8,0,8) };
    private readonly Button revealArtifact = new() { Content = "Reveal ground truth artifact", HorizontalAlignment = HorizontalAlignment.Left, Padding = new(12,5,12,5), Visibility = Visibility.Collapsed };
    private readonly TextBox meeting = new() { MinHeight = 60, Padding = new(5), AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
    private readonly PasswordBox passcode = new() { MinHeight = 28, Padding = new(5) };
    private readonly RecallScreenShareView screenshare;
    private readonly List<Speaker> speakers;
    private readonly List<Turn> turns;
    private readonly HashSet<int> localSpeakers;
    private readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromSeconds(10) };
    private readonly Dictionary<int, TextBlock> statuses = [];
    private readonly List<TimelineRow> timelineRows = [];
    private CancellationTokenSource? run;
    private int step;
    private bool busy, refreshing, preparing, skipRequested, exportGroundTruth, editingTurns;
    private string selectedMeeting = "";
    private string? artifactPath;
    private bool IsLocal(int index) => localSpeakers.Contains(index);
    private bool AllSpeakersLocal => speakers.Count > 0 && Enumerable.Range(0, speakers.Count).All(IsLocal);
    private string SpeakerName(int index) => speakers[index].Name;

    public RecallMeetingView(AppModel model, OrchestrationController source)
    {
        this.model = model; this.source = source; templateId = source.SelectedTemplate.Id;
        speakers = source.SpeakerConfigurations.Select(s => new Speaker {
            Configuration = new() { Slot = s.Slot, Role = s.Role, Name = s.CustomName,
                VoiceId = s.VoiceId, VoiceName = s.VoiceName } }).ToList();
        turns = source.SelectedTemplate.ParseTurns(source.MeetingScriptText)
            .Select(t => new Turn(t.SpeakerIndex, t.Text, t.SlideCue, t.OverlapWithPrevious)).ToList();
        localSpeakers = (model.Settings.RecallLocalSpeakers.GetValueOrDefault(templateId) ?? [])
            .Where(index => index >= 0 && index < speakers.Count).ToHashSet();
        meeting.Text = model.Settings.LastRecallMeeting;
        root.Margin = new(22);
        root.Children.Add(title); root.Children.Add(steps);
        revealArtifact.Click += (_, _) => {
            if (artifactPath != null) System.Diagnostics.Process.Start("explorer.exe", $"/select,\"{artifactPath}\"");
        };
        root.Children.Add(revealArtifact);
        root.Children.Add(message);
        screenshare = new RecallScreenShareView(model.Recall, () => speakers.Where(s => !string.IsNullOrEmpty(s.Bot)).Select(s => new RecallScreenShareView.Bot(s.Bot, s.Name, s.Status)).ToArray());
        root.Children.Add(screenshare); root.Children.Add(body); root.Children.Add(timeline);
        screenshare.Visibility = Visibility.Collapsed;
        var layout = new DockPanel();
        // Keep hosting actions visible while the setup content scrolls.
        var bar = new Border { BorderBrush = new SolidColorBrush(Color.FromArgb(0x30, 0x80, 0x80, 0x80)), BorderThickness = new(0, 1, 0, 0), Child = footer };
        DockPanel.SetDock(bar, Dock.Bottom);
        layout.Children.Add(bar);
        layout.Children.Add(new ScrollViewer { Content = root, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
        Content = layout;
        timer.Tick += async (_, _) => {
            screenshare.Visibility = step > 0 && !AllSpeakersLocal ? Visibility.Visible : Visibility.Collapsed;
            if (step > 0 && !AllSpeakersLocal && !busy) await SafeRefresh();
        };
        Loaded += async (_, _) => { timer.Start(); await model.LoadVoicesIfNeededAsync(); Render(); };
        Unloaded += (_, _) => timer.Stop();
        Render();
    }

    private Button Button(string label, Func<Task> action, bool primary = false)
    {
        var button = new Button { Content = label, HorizontalAlignment = HorizontalAlignment.Left, Padding = new(12,5,12,5), Margin = new(0,6,8,6), IsEnabled = !busy && run == null };
        if (primary) {
            button.Background = new SolidColorBrush(Color.FromRgb(46,107,214));
            button.Foreground = Brushes.White;
            button.BorderThickness = new(0); button.FontWeight = FontWeights.Bold;
        }
        button.Click += async (_, _) => {
            if (busy || run != null) return;
            busy = true; body.IsEnabled = false; footer.IsEnabled = false;
            try { message.Text = ""; await action(); }
            catch (Exception error) { message.Text = error.Message; }
            finally { busy = false; body.IsEnabled = true; footer.IsEnabled = true; Render(); }
        };
        return button;
    }

    private void SaveLocalSpeakers()
    {
        model.Settings.RecallLocalSpeakers[templateId] = [.. localSpeakers.Order()];
        model.Settings.Save();
    }

    private void Render()
    {
        var allLocal = AllSpeakersLocal;
        title.Text = (allLocal ? "Local playback · " : "Recall.ai · ") + source.SelectedTemplate.Title;
        steps.Text = allLocal ? "1  Setup   →   2  Speakers   →   3  Arrange turns" : "1  Meeting   →   2  Speaker bots   →   3  Arrange turns";
        revealArtifact.Visibility = artifactPath == null ? Visibility.Collapsed : Visibility.Visible;
        screenshare.Visibility = step > 0 && !allLocal ? Visibility.Visible : Visibility.Collapsed;
        footer.Children.Clear();
        if (run != null)
        {
            // Playback controls replace the setup actions; the timeline stays visible.
            var skip = new Button { Content = "Skip turn / overlap group", Padding = new(12,5,12,5), Margin = new(0,6,8,6), IsEnabled = !skipRequested && !preparing };
            skip.Click += (_, _) => { skipRequested = true; skip.IsEnabled = false; };
            var stop = new Button { Content = allLocal ? "Stop playback" : "Stop meeting", Padding = new(12,5,12,5), Margin = new(0,6,8,6) };
            stop.Click += (_, _) => { run?.Cancel(); stop.IsEnabled = false; skip.IsEnabled = false; };
            footer.Children.Add(skip); footer.Children.Add(stop);
            footer.Children.Add(new TextBlock { Text = "Skip advances past the current turn or simultaneous group. Audio already sent may finish playing over the next speaker.", TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center, FontSize = 11, Foreground = Brushes.Gray, MaxWidth = 420 });
            body.Children.Clear(); statuses.Clear();
            RenderTimeline();
            return;
        }
        body.Children.Clear(); statuses.Clear();
        if (step == 0) RenderSetup(allLocal);
        else if (step == 1) RenderSpeakers(allLocal);
        else RenderTurns(allLocal);
        if (step == 2) RenderTimeline(); else { timeline.Children.Clear(); timelineRows.Clear(); }
    }

    private void RenderSetup(bool allLocal)
    {
        if (!allLocal)
        {
            if (!model.Recall.Configured) body.Children.Add(new RecallView(model, settingsOnly: true));
            body.Children.Add(new TextBlock { Text = "Paste a meeting invitation, join link, or Teams meeting ID.", Margin = new(0,8,0,6) });
            body.Children.Add(meeting);
            body.Children.Add(new TextBlock { Text = "Teams passcode (for a meeting ID)", Margin = new(0,8,0,4) });
            body.Children.Add(passcode);
        }
        else body.Children.Add(new TextBlock { Text = "All speakers play on this PC. No meeting link or Recall configuration is needed.", TextWrapping = TextWrapping.Wrap, Margin = new(0,8,0,6) });
        var local = new StackPanel { Margin = new(4) };
        for (int i = 0; i < speakers.Count; i++)
        {
            int index = i;
            var toggle = new CheckBox { Content = $"Speaker {i + 1}: {SpeakerName(i)} · Play locally", IsChecked = IsLocal(i), Margin = new(0,2,0,2), IsEnabled = speakers[i].Bot.Length == 0 };
            toggle.Click += (_, _) => {
                if (toggle.IsChecked == true) localSpeakers.Add(index); else localSpeakers.Remove(index);
                SaveLocalSpeakers(); Render();
            };
            local.Children.Add(toggle);
        }
        local.Children.Add(new TextBlock { Text = $"Select any number of speakers to play through this PC. Each keeps their own name and voice. Invites {speakers.Count - localSpeakers.Count} bots.", FontSize = 11, TextWrapping = TextWrapping.Wrap, Margin = new(0,6,0,0) });
        if (localSpeakers.Count > 0)
            local.Children.Add(new TextBlock { Text = "Local speech uses the output selected in Settings. Select CABLE Input in BotSpeaker, CABLE Output as the meeting microphone, and unmute yourself.", FontSize = 11, TextWrapping = TextWrapping.Wrap, Margin = new(0,4,0,0) });
        var groundTruth = new CheckBox { Content = "Produce ground truth after the meeting", IsChecked = exportGroundTruth, Margin = new(0,8,0,0) };
        groundTruth.Click += (_, _) => { exportGroundTruth = groundTruth.IsChecked == true; Render(); };
        local.Children.Add(groundTruth);
        if (exportGroundTruth)
            local.Children.Add(new TextBlock { Text = "Saves gt_final.json with scripted text and estimated playback times relative to the first turn. Align this origin with your recording before scoring. Skipped turns are omitted.", FontSize = 11, TextWrapping = TextWrapping.Wrap, Margin = new(0,4,0,0) });
        body.Children.Add(new GroupBox { Header = "Local speakers and ground truth", Content = local, Padding = new(6), Margin = new(0,10,0,0) });

        footer.Children.Add(Button("Back to scripts", () => { ChooseScriptRequested?.Invoke(this, EventArgs.Empty); return Task.CompletedTask; }));
        footer.Children.Add(Button(allLocal ? "Continue to speakers" : "Continue to bots", async () => {
            if (AllSpeakersLocal) { passcode.Clear(); step = 1; return; }
            if (!model.Recall.Configured) throw new AppException("Configure Recall first.");
            var entered = meeting.Text.Trim();
            if (entered.Length == 0) throw new AppException("Enter a meeting invitation, URL, or ID.");
            selectedMeeting = await model.Recall.ResolveMeetingUrlAsync(entered, passcode.Password);
            passcode.Clear();
            meeting.Text = selectedMeeting;
            model.Settings.LastRecallMeeting = selectedMeeting; model.Settings.Save(); step = 1;
        }, primary: true));
    }

    private void RenderSpeakers(bool allLocal)
    {
        body.Children.Add(new TextBlock { Text = allLocal ? "Choose each local speaker’s name and voice, then arrange turns."
            : "Meeting " + RecallController.MeetingId(selectedMeeting) + "\nArrange turns adds any missing speaker bots to your meeting. Admit them from the lobby if needed.", TextWrapping = TextWrapping.Wrap });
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
            row.Children.Add(new TextBlock { Text = $"Speaker {i + 1}" + (IsLocal(i) ? " · This PC" : "") });
            row.Children.Add(name);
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
            var status = new TextBlock { Text = IsLocal(i) ? "Local playback · selected app output" : speaker.Status, VerticalAlignment = VerticalAlignment.Center, Foreground = Brushes.Gray }; statuses[index] = status;
            actions.Children.Add(status); row.Children.Add(actions); body.Children.Add(row);
        }
        if (speakers.All(s => s.Bot.Length == 0)) footer.Children.Add(Button(allLocal ? "Change setup" : "Change meeting", () => { step = 0; return Task.CompletedTask; }));
        if (!allLocal)
        {
            footer.Children.Add(Button("Refresh bots", Refresh));
            footer.Children.Add(RemoveAllBotsButton());
        }
        footer.Children.Add(Button("Arrange turns", async () => {
            if (speakers.Any(s => string.IsNullOrWhiteSpace(s.Name) || string.IsNullOrWhiteSpace(s.Voice))) throw new AppException("Enter a name and choose a voice for every speaker.");
            foreach (var (speaker, index) in speakers.Select((s, i) => (s, i)).Where(item => !IsLocal(item.i) && item.s.Bot.Length == 0)) {
                message.Text = "Adding " + speaker.Name + " to the meeting…";
                var result = await model.Recall.HandleAsync("add", new() { ["meetingUrl"] = selectedMeeting, ["name"] = speaker.Name.Trim() });
                speaker.Bot = result["bot"]!["id"]!.GetValue<string>();
                speaker.Status = result["bot"]?["status"]?.GetValue<string>() ?? "Joining";
            }
            step = 2;
            message.Text = AllSpeakersLocal ? "Ready for local playback." : "Speaker bots have been sent to the meeting. Admit them from the lobby if needed.";
            await SafeRefresh();
        }, primary: true));
    }

    private void RenderTurns(bool allLocal)
    {
        for (int i = 0; i < speakers.Count; i++) {
            var status = new TextBlock { Text = SpeakerName(i) + ": " + (IsLocal(i) ? "This PC" : speakers[i].Status), Margin = new(0,2,0,2), FontSize = 11 };
            statuses[i] = status; body.Children.Add(status);
        }
        body.Children.Add(new TextBlock { Text = allLocal ? "All audio is prepared before local playback begins."
            : "Turns play in order. All audio is prepared before playback. Timing uses clip duration; Recall does not confirm when playback ends.", TextWrapping = TextWrapping.Wrap, FontSize = 11, Margin = new(0,6,0,0) });
        footer.Children.Add(Button(allLocal ? "Back to speakers" : "Back to bots", () => { step = 1; return Task.CompletedTask; }));
        if (!allLocal) footer.Children.Add(RemoveAllBotsButton());
        footer.Children.Add(Button("Add turn", () => { turns.Add(new(0, "Enter speech here.")); editingTurns = true; return Task.CompletedTask; }));
        footer.Children.Add(Button(allLocal ? "Start playback" : "Start meeting", () => Start(0), primary: true));

        var editor = new StackPanel();
        for (int i = 0; i < turns.Count; i++)
        {
            int index = i; var turn = turns[i];
            var row = new StackPanel { Margin = new(0,10,0,8) };
            var actions = new WrapPanel();
            actions.Children.Add(new TextBlock { Text = $"{i + 1}. ", VerticalAlignment = VerticalAlignment.Center });
            var speaker = new ComboBox { ItemsSource = Enumerable.Range(0, speakers.Count).Select(SpeakerName).ToArray(), SelectedIndex = turn.SpeakerIndex, MinWidth = 180, Height = 28, VerticalAlignment = VerticalAlignment.Center };
            speaker.SelectionChanged += (_, _) => { if (speaker.SelectedIndex >= 0) turn.SpeakerIndex = speaker.SelectedIndex; };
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
            slides.SelectionChanged += (_, _) => turn.SlideCue = (slides.SelectedItem as ComboBoxItem)?.Tag as MeetingSlide;
            row.Children.Add(slides);
            var overlap = new CheckBox { Content = "Start together with previous turn (different speaker)", IsChecked = turn.OverlapWithPrevious, Margin = new(0,6,0,0), IsEnabled = i > 0 };
            overlap.Click += (_, _) => { turn.OverlapWithPrevious = overlap.IsChecked == true; RenderTimeline(); };
            row.Children.Add(overlap);
            var text = new TextBox { Text = Resolve(turn.Text), AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, MinHeight = 70, MaxHeight = 150, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Padding = new(5), Margin = new(0,6,0,0) };
            text.TextChanged += (_, _) => turn.Text = text.Text;
            text.LostFocus += (_, _) => RenderTimeline();
            row.Children.Add(text); editor.Children.Add(row);
        }
        var expander = new Expander { Header = "Edit turns", Content = editor, IsExpanded = editingTurns, Margin = new(0,10,0,0) };
        expander.Expanded += (_, _) => editingTurns = true;
        expander.Collapsed += (_, _) => editingTurns = false;
        body.Children.Add(expander);
    }

    private void RenderTimeline()
    {
        timeline.Children.Clear(); timelineRows.Clear();
        var list = new StackPanel { Margin = new(6) };
        for (int i = 0; i < turns.Count; i++)
        {
            int index = i; var turn = turns[i];
            var header = new DockPanel();
            var status = new TextBlock { VerticalAlignment = VerticalAlignment.Center, Margin = new(8,0,8,0) };
            var right = new StackPanel { Orientation = Orientation.Horizontal };
            right.Children.Add(status);
            if (run == null) right.Children.Add(Button("Start here", () => Start(index)));
            DockPanel.SetDock(right, Dock.Right);
            header.Children.Add(right);
            var label = new TextBlock { Text = $"{i + 1}. {(turn.SpeakerIndex < speakers.Count ? SpeakerName(turn.SpeakerIndex) : "?")}", FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center };
            if (turn.OverlapWithPrevious) label.Text += "   ⇉ Overlap";
            header.Children.Add(label);
            var content = new StackPanel();
            content.Children.Add(header);
            content.Children.Add(new TextBlock { Text = Resolve(turn.Text), TextWrapping = TextWrapping.Wrap, Margin = new(0,4,0,0) });
            var history = new TextBlock { FontSize = 11, Foreground = Brushes.Gray, TextWrapping = TextWrapping.Wrap, Margin = new(0,4,0,0) };
            content.Children.Add(history);
            var card = new Border { Child = content, Padding = new(10), Margin = new(0,0,0,8), CornerRadius = new(8) };
            list.Children.Add(card);
            timelineRows.Add(new(card, status, history));
            UpdateTimelineRow(i);
        }
        timeline.Children.Add(new GroupBox { Header = "Turn preview and history", Content = list, Margin = new(0,12,0,0) });
    }

    private void UpdateTimelineRow(int index)
    {
        if (index >= timelineRows.Count || index >= turns.Count) return;
        var row = timelineRows[index]; var turn = turns[index];
        bool playing = turn.Status == "Playing";
        row.Status.Text = turn.Status;
        row.Status.Foreground = playing ? new SolidColorBrush(Color.FromRgb(46,107,214)) : Brushes.Gray;
        row.Status.FontWeight = playing ? FontWeights.Bold : FontWeights.Normal;
        row.Card.Background = playing ? new SolidColorBrush(Color.FromArgb(0x1A, 46, 107, 214)) : new SolidColorBrush(Color.FromArgb(0x0A, 0x80, 0x80, 0x80));
        row.History.Text = string.Join(" · ", turn.History);
        row.History.Visibility = turn.History.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
    }

    private void SetStatus(int index, string status, bool record = false)
    {
        turns[index].Status = status;
        if (record) turns[index].History.Add($"{DateTime.Now:T} · {status}");
        UpdateTimelineRow(index);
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
        if (refreshing || AllSpeakersLocal) return;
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

    private async Task Start(int startAt)
    {
        if (startAt < 0 || startAt >= turns.Count) throw new AppException("Choose a turn in the plan.");
        if (turns.Count == 0 || turns.Any(t => string.IsNullOrWhiteSpace(t.Text))) throw new AppException("Add nonempty speech for each turn.");
        if (turns.Any(t => t.SpeakerIndex < 0 || t.SpeakerIndex >= speakers.Count)) throw new AppException("A turn has an invalid speaker.");
        var allLocal = AllSpeakersLocal;
        await Refresh();
        if (turns.Any(t => t.SlideCue != null))
        {
            var presenter = turns.FirstOrDefault(t => !IsLocal(t.SpeakerIndex));
            if (presenter == null || speakers[presenter.SpeakerIndex].Status != "in_call_recording")
                throw new AppException("Slide cues require a Recall speaker bot in the call to present.");
        }
        if (turns.Skip(startAt).Select(t => t.SpeakerIndex).Distinct().Any(i => !IsLocal(i) && speakers[i].Status != "in_call_recording"))
            throw new AppException("Wait until every speaker bot is in_call_recording. Admit bots from the lobby if needed.");
        var plan = turns.Select(t => new RecallMeetingTurn(IsLocal(t.SpeakerIndex) ? $"local:{t.SpeakerIndex}" : speakers[t.SpeakerIndex].Bot,
            speakers[t.SpeakerIndex].Voice, Resolve(t.Text), t.SlideCue, t.OverlapWithPrevious)).ToArray();
        RecallTurnRunner.Validate(plan);
        for (int i = startAt; i < turns.Count; i++) turns[i].Status = "Upcoming";
        run = new();
        // The Start button disabled the setup controls; playback controls must stay usable.
        body.IsEnabled = true; footer.IsEnabled = true;
        artifactPath = null;
        preparing = true; skipRequested = false;
        Render();
        DateTimeOffset? origin = null;
        var recorded = new List<JsonObject>();
        void ClearPreparing() { for (int i = 0; i < turns.Count; i++) if (turns[i].Status == "Preparing") SetStatus(i, "Upcoming"); }
        try {
            using var local = plan.Skip(startAt).Any(t => t.IsLocal) ? model.CreateLocalMeetingSpeech(model.Recall.HandleAsync, run.Token, usesRecall: !allLocal) : null;
            Func<string, JsonObject, Task<JsonObject>> request = local == null ? model.Recall.HandleAsync : local.HandleAsync;
            await RecallTurnRunner.RunAsync(plan, request, index => {
                origin ??= DateTimeOffset.UtcNow;
                ClearPreparing();
                preparing = false; skipRequested = false; Render();
                var end = RecallTurnRunner.GroupEnd(plan, index);
                for (int i = index; i < end; i++) SetStatus(i, "Playing");
                message.Text = string.Join("\n\nOverlapping with\n\n", Enumerable.Range(index, end - index)
                    .Select(i => $"Turn {i + 1} of {plan.Length} · {SpeakerName(turns[i].SpeakerIndex)}\n\n{plan[i].Text}"));
            }, run.Token, () => skipRequested, index => {
                ClearPreparing();
                SetStatus(index, "Preparing");
                message.Text = $"Preparing turn {index + 1} of {plan.Length} before playback…";
            }, startAt, (index, job, skipped) => {
                SetStatus(index, skipped ? "Skipped" : "Completed", record: true);
                if (skipped || origin is not DateTimeOffset start) return;
                if (job["acceptedAtEpoch"]?.GetValue<double>() is double accepted && job["durationSeconds"]?.GetValue<double>() is double duration)
                    recorded.Add(MeetingGroundTruth.Turn(turns[index].SpeakerIndex, SpeakerName(turns[index].SpeakerIndex), plan[index].Text,
                        accepted - start.ToUnixTimeMilliseconds() / 1000.0, duration, IsLocal(turns[index].SpeakerIndex)));
            });
            if (exportGroundTruth && origin is DateTimeOffset gtOrigin)
                artifactPath = MeetingGroundTruth.Save(allLocal ? "local-" + Guid.NewGuid() : RecallController.MeetingId(selectedMeeting),
                    speakers.Select((_, i) => SpeakerName(i)).ToArray(), localSpeakers, gtOrigin, recorded,
                    routing: (local as LocalMeetingSpeech)?.Routing?.ToJson());
            message.Text = allLocal ? "All local turns finished." : "All turns dispatched. Use Remove all bots to make the speaker bots leave.";
        }
        catch (Exception error) {
            bool cancelled = error is OperationCanceledException;
            for (int i = 0; i < turns.Count; i++)
                if (turns[i].Status is "Playing" or "Preparing") SetStatus(i, cancelled ? "Stopped" : "Failed", record: true);
            message.Text = cancelled
                ? (allLocal ? "Local playback stopped." : "Stopped. Audio already sent may finish playing. Use Remove all bots when finished.")
                : error.Message;
        }
        finally { run.Dispose(); run = null; preparing = false; skipRequested = false; }
    }
}
