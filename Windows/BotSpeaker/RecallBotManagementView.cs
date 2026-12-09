using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;

namespace BotSpeaker;

/// <summary>Account-wide cleanup, independent of the selected meeting or script.</summary>
public sealed class RecallBotManagementView : UserControl
{
    public sealed record BotRow(string Id, string Name, string Status, string Meeting, bool LeaveRequested)
    {
        public string ShortId => Id[..Math.Min(8, Id.Length)];
        public string StatusText => Status.Replace('_', ' ') + (LeaveRequested ? " · leave requested" : "");
    }

    private readonly AppModel model;
    private readonly DataGrid grid = new() { AutoGenerateColumns = false, IsReadOnly = true, CanUserAddRows = false, SelectionMode = DataGridSelectionMode.Extended, SelectionUnit = DataGridSelectionUnit.FullRow, HeadersVisibility = DataGridHeadersVisibility.Column, MinHeight = 220, Margin = new(0, 8, 0, 8) };
    private readonly TextBlock error = new() { Foreground = Brushes.Firebrick, TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock summary = new() { Foreground = Brushes.Gray, VerticalAlignment = VerticalAlignment.Center, Margin = new(12, 0, 0, 0) };
    private readonly TextBlock empty = new() { Foreground = Brushes.Gray, Margin = new(0, 4, 0, 4), Visibility = Visibility.Collapsed };
    private readonly TextBlock intro = new() { Foreground = Brushes.Gray, TextWrapping = TextWrapping.Wrap, Margin = new(0, 4, 0, 10) };
    private readonly Button refresh = new() { Content = "⟳ Refresh", Padding = new(10, 4, 10, 4) };
    private readonly Button removeSelected = new() { Content = "Remove selected (0)", Padding = new(10, 4, 10, 4) };
    private readonly ContentControl configuration = new();
    private readonly StackPanel content = new();
    private readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromSeconds(10) };
    private readonly HashSet<string> leaveRequested = [];
    private List<BotRow> bots = [];
    private string? loadedRegion;
    private DateTime? refreshedAt;
    private bool refreshing, removing;
    private string? refreshError, removalError;

    public RecallBotManagementView(AppModel model)
    {
        this.model = model;
        var root = new StackPanel { Margin = new(22) };
        var header = new DockPanel();
        DockPanel.SetDock(refresh, Dock.Right);
        header.Children.Add(refresh);
        header.Children.Add(new TextBlock { Text = "Manage Bots", FontSize = 22, FontWeight = FontWeights.Bold });
        root.Children.Add(header);
        root.Children.Add(intro);
        root.Children.Add(configuration);
        content.Children.Add(error);
        grid.Columns.Add(new DataGridTextColumn { Header = "Bot", Binding = new System.Windows.Data.Binding(nameof(BotRow.Name)), Width = new DataGridLength(1.2, DataGridLengthUnitType.Star) });
        grid.Columns.Add(new DataGridTextColumn { Header = "ID", Binding = new System.Windows.Data.Binding(nameof(BotRow.ShortId)), Width = 80 });
        grid.Columns.Add(new DataGridTextColumn { Header = "Status", Binding = new System.Windows.Data.Binding(nameof(BotRow.StatusText)), Width = new DataGridLength(1.2, DataGridLengthUnitType.Star) });
        grid.Columns.Add(new DataGridTextColumn { Header = "Meeting", Binding = new System.Windows.Data.Binding(nameof(BotRow.Meeting)), Width = new DataGridLength(1, DataGridLengthUnitType.Star) });
        var actionColumn = new DataGridTemplateColumn { Header = "Actions", Width = 120 };
        var factory = new FrameworkElementFactory(typeof(Button));
        factory.SetValue(Button.PaddingProperty, new Thickness(6, 1, 6, 1));
        factory.SetBinding(Button.ContentProperty, new System.Windows.Data.Binding(nameof(BotRow.LeaveRequested)) { Converter = new RemoveLabel() });
        factory.AddHandler(Button.ClickEvent, new RoutedEventHandler((sender, args) => {
            if ((sender as FrameworkElement)?.DataContext is BotRow row) _ = RemoveAsync([row]);
        }));
        actionColumn.CellTemplate = new DataTemplate { VisualTree = factory };
        grid.Columns.Add(actionColumn);
        content.Children.Add(grid);
        content.Children.Add(empty);
        var footer = new StackPanel { Orientation = Orientation.Horizontal };
        footer.Children.Add(removeSelected); footer.Children.Add(summary);
        content.Children.Add(footer);
        content.Children.Add(new TextBlock { Text = "Removing a bot makes it leave its meeting and cancels its queued speech. Bots remain visible until Recall reports that they have left.", Foreground = Brushes.Gray, FontSize = 11, TextWrapping = TextWrapping.Wrap, Margin = new(0, 8, 0, 0) });
        root.Children.Add(content);
        Content = new ScrollViewer { Content = root, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };

        refresh.Click += async (_, _) => await RefreshAsync();
        removeSelected.Click += async (_, _) => await RemoveAsync(grid.SelectedItems.OfType<BotRow>().ToList());
        grid.SelectionChanged += (_, _) => Render();
        timer.Tick += async (_, _) => { if (IsVisible && !removing) await RefreshAsync(); };
        Loaded += async (_, _) => { timer.Start(); await RefreshAsync(); };
        Unloaded += (_, _) => timer.Stop();
        Render();
    }

    private sealed class RemoveLabel : System.Windows.Data.IValueConverter
    {
        public object Convert(object value, Type targetType, object parameter, System.Globalization.CultureInfo culture) => value is true ? "Retry removal" : "Remove bot";
        public object ConvertBack(object value, Type targetType, object parameter, System.Globalization.CultureInfo culture) => throw new NotSupportedException();
    }

    private void Render()
    {
        var recall = model.Recall;
        intro.Text = $"Unfinished bots across all meetings in your Recall workspace ({recall.Region}). Joining and waiting-room bots are included; bots that have left their calls are hidden.";
        if (!recall.Configured)
        {
            if (configuration.Content is not RecallView) configuration.Content = new RecallView(model, settingsOnly: true);
            content.Visibility = Visibility.Collapsed;
        }
        else
        {
            configuration.Content = null;
            content.Visibility = Visibility.Visible;
        }
        var message = removalError ?? refreshError;
        error.Text = message ?? "";
        error.Visibility = message == null ? Visibility.Collapsed : Visibility.Visible;
        var regionMatches = loadedRegion == recall.Region;
        refresh.IsEnabled = recall.Configured && !refreshing && !removing;
        removeSelected.Content = $"Remove selected ({grid.SelectedItems.Count})";
        removeSelected.IsEnabled = grid.SelectedItems.Count > 0 && !removing && !refreshing && regionMatches;
        grid.IsEnabled = !removing;
        summary.Text = refreshedAt is DateTime at ? $"{bots.Count} unfinished · Updated {at:T}" : refreshing ? "Loading bots…" : "";
        empty.Text = "No unfinished bots. There are no active bots in this Recall workspace.";
        empty.Visibility = bots.Count == 0 && refreshedAt != null && refreshError == null ? Visibility.Visible : Visibility.Collapsed;
    }

    private async Task RefreshAsync()
    {
        if (refreshing) return;
        if (!model.Recall.Configured) { bots = []; grid.ItemsSource = bots; loadedRegion = null; refreshedAt = null; Render(); return; }
        if (loadedRegion != null && loadedRegion != model.Recall.Region) { bots = []; leaveRequested.Clear(); grid.ItemsSource = bots; refreshedAt = null; }
        refreshing = true; Render();
        var region = model.Recall.Region;
        try
        {
            var response = await model.Recall.HandleAsync("list", new() { ["activeOnly"] = true });
            if (region != model.Recall.Region) return;
            var ids = new HashSet<string>();
            bots = (response["bots"]?.AsArray() ?? []).Select(item => {
                var id = item?["id"]?.GetValue<string>();
                if (id == null) return null;
                ids.Add(id);
                return new BotRow(id, item!["bot_name"]?.GetValue<string>() ?? "BotSpeaker", item["status"]?.GetValue<string>() ?? "unknown",
                    item["meeting_id"]?.GetValue<string>() ?? "Unknown meeting", leaveRequested.Contains(id));
            }).OfType<BotRow>().OrderBy(b => b.Meeting).ThenBy(b => b.Name).ThenBy(b => b.Id).ToList();
            leaveRequested.IntersectWith(ids);
            var selected = grid.SelectedItems.OfType<BotRow>().Select(b => b.Id).ToHashSet();
            grid.ItemsSource = bots;
            foreach (var row in bots.Where(b => selected.Contains(b.Id))) grid.SelectedItems.Add(row);
            loadedRegion = region; refreshedAt = DateTime.Now; refreshError = null;
        }
        catch (Exception failure) { refreshError = "Could not refresh bots: " + failure.Message; }
        finally { refreshing = false; Render(); }
    }

    private async Task RemoveAsync(IReadOnlyList<BotRow> targets)
    {
        if (removing || refreshing || loadedRegion != model.Recall.Region || targets.Count == 0) return;
        var region = model.Recall.Region;
        removing = true; removalError = null; Render();
        var failures = new List<string>();
        try
        {
            foreach (var bot in targets)
            {
                if (model.Recall.Region != region) { failures.Add("Recall region changed. Refresh before removing more bots."); break; }
                try { await model.Recall.HandleAsync("remove", new() { ["botId"] = bot.Id }); leaveRequested.Add(bot.Id); }
                catch (Exception failure) { failures.Add($"{bot.Name} ({bot.ShortId}): {failure.Message}"); }
            }
            removalError = failures.Count == 0 ? null : string.Join("\n", failures);
        }
        finally { removing = false; }
        await RefreshAsync();
    }
}
