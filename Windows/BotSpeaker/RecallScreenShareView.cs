using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;

namespace BotSpeaker;

/// <summary>Always usable during meeting speech; UI and CLI share the same controller state.</summary>
public sealed class RecallScreenShareView : GroupBox
{
    public sealed record Bot(string Id, string Name, string Status);
    private readonly RecallController controller;
    private readonly Func<Bot[]> source;
    private readonly ComboBox selection = new() { DisplayMemberPath = "Name", SelectedValuePath = "Id", MinWidth = 200 };
    private readonly ComboBox presets = new() { DisplayMemberPath = "Name", ItemsSource = RecallController.SlideDecks };
    private readonly ComboBox slides = new();
    private readonly Image preview = new() { Width = 80, Height = 45, Margin = new(8,0,8,0) };
    private readonly TextBlock filename = new() { MaxWidth = 250, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
    private readonly Button usePreset = new() { Content = "Use preset", Margin = new(8,0,0,0) };
    private SlideImage? customImage;
    private readonly Button start = new() { Content = "Share slide", Padding = new(12,5,12,5), Margin = new(0,8,8,8) };
    private readonly Button stop = new() { Content = "Stop sharing", Padding = new(12,5,12,5), Margin = new(0,8,8,8) };
    private readonly TextBlock status = new() { TextWrapping = TextWrapping.Wrap };
    private readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromSeconds(1) };
    private Bot[] bots = [];
    private bool busy;

    public RecallScreenShareView(RecallController controller, Func<Bot[]> source)
    {
        this.controller = controller; this.source = source;
        Header = "Screen share"; Margin = new(0,8,0,8);
        var panel = new StackPanel { Margin = new(8) }; Content = panel;
        panel.Children.Add(new TextBlock { Text = "Presenting bot", Margin = new(0,0,0,4) });
        System.Windows.Automation.AutomationProperties.SetName(selection, "Presenting bot");
        panel.Children.Add(selection);
        var imageRow = new StackPanel { Orientation = Orientation.Horizontal, Margin = new(0,8,0,0) };
        var chooseImage = new Button { Content = "Choose image…", Padding = new(8,3,8,3) };
        chooseImage.Click += (_, _) => ChooseImage();
        usePreset.Click += (_, _) => SelectImage(null);
        imageRow.Children.Add(chooseImage);
        imageRow.Children.Add(preview);
        imageRow.Children.Add(filename);
        imageRow.Children.Add(usePreset);
        panel.Children.Add(imageRow);
        slides.SelectionChanged += (_, _) => SelectImage(null);
        SelectImage(null);
        panel.Children.Add(new TextBlock { Text = "Slide preset", Margin = new(0,8,0,4) });
        System.Windows.Automation.AutomationProperties.SetName(presets, "Slide preset");
        panel.Children.Add(presets);
        presets.SelectionChanged += (_, _) => {
            if (presets.SelectedItem is RecallController.SlideDeck deck) {
                slides.ItemsSource = deck.Titles.Select((title, i) => $"{i + 1}. {title}").ToArray();
                slides.SelectedIndex = 0;
            }
        };
        presets.SelectedIndex = 0;
        panel.Children.Add(new TextBlock { Text = "Slide", Margin = new(0,8,0,4) });
        System.Windows.Automation.AutomationProperties.SetName(slides, "Slide");
        panel.Children.Add(slides);
        var actions = new StackPanel { Orientation = Orientation.Horizontal };
        actions.Children.Add(start); actions.Children.Add(stop); panel.Children.Add(actions); panel.Children.Add(status);
        panel.Children.Add(new TextBlock { Text = "Sharing works independently of speech. Check the meeting to confirm it is visible; the host must allow this bot to present.", TextWrapping = TextWrapping.Wrap, Margin = new(0,6,0,0) });
        selection.SelectionChanged += (_, _) => RefreshButtons();
        start.Click += async (_, _) => await Request(customImage == null ? "screenshare-start" : "screenshare-image");
        stop.Click += async (_, _) => await Request("screenshare-stop");
        timer.Tick += (_, _) => Refresh();
        Loaded += (_, _) => { Refresh(); timer.Start(); };
        Unloaded += (_, _) => timer.Stop();
    }
    private void ChooseImage()
    {
        var dialog = new Microsoft.Win32.OpenFileDialog { Title = "Choose a presentation image", Filter = "Images (*.png;*.jpg;*.jpeg)|*.png;*.jpg;*.jpeg" };
        if (dialog.ShowDialog(Window.GetWindow(this)) != true) return;
        try { SelectImage(SlideImage.Read(dialog.FileName)); }
        catch (Exception error) { MessageBox.Show(Window.GetWindow(this), error.Message, "Cannot use this image", MessageBoxButton.OK, MessageBoxImage.Warning); }
    }

    private void SelectImage(SlideImage? image)
    {
        customImage = image;
        preview.Source = image?.Preview;
        filename.Text = image?.Name ?? "";
        preview.Visibility = filename.Visibility = usePreset.Visibility = image == null ? Visibility.Collapsed : Visibility.Visible;
        start.Content = image == null ? "Share slide" : "Share image";
    }

    private void Refresh()
    {
        var current = source();
        if (!current.SequenceEqual(bots)) {
            var selected = selection.SelectedValue?.ToString();
            bots = current; selection.ItemsSource = bots; selection.SelectedValue = selected;
            if (selection.SelectedIndex < 0 && bots.Length > 0) selection.SelectedIndex = 0;
        }
        RefreshButtons();
    }
    private void RefreshButtons()
    {
        var bot = selection.SelectedItem as Bot;
        var share = bot == null ? null : controller.ScreenShare(bot.Id);
        var state = share?["state"]?.GetValue<string>() ?? "";
        var pending = busy || state is "starting" or "stopping";
        start.IsEnabled = !pending && (bot?.Status is "in_call_recording" or "in_call_not_recording");
        stop.IsEnabled = !pending && bot != null;
        status.Text = share?["error"]?.GetValue<string>() ?? state switch {
            "start_accepted" => $"Recall accepted the share request for {bot!.Name}. " + (share?["hint"]?.GetValue<string>() ?? "Check the meeting to confirm the slide is visible."),
            "stop_accepted" => "Stop request accepted.",
            _ => state.Replace('_', ' ')
        };
    }
    private async Task Request(string action)
    {
        if (busy || selection.SelectedItem is not Bot bot) return;
        busy = true; RefreshButtons();
        try {
            var body = new System.Text.Json.Nodes.JsonObject { ["botId"] = bot.Id };
            if (action == "screenshare-image" && customImage != null) body["jpeg"] = customImage.Jpeg;
            else if (action == "screenshare-start" && presets.SelectedItem is RecallController.SlideDeck deck) {
                body["preset"] = deck.Id;
                body["slide"] = slides.SelectedIndex + 1;
            }
            await controller.HandleAsync(action, body);
        }
        catch (Exception error) { status.Text = error.Message; }
        finally { busy = false; RefreshButtons(); }
    }
}
