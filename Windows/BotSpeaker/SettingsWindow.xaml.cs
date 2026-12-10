using System.ComponentModel;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Navigation;

namespace BotSpeaker;

public partial class SettingsWindow : Window
{
    private readonly AppModel _model;
    private bool _suppressUiEvents;

    public SettingsWindow(AppModel model)
    {
        _model = model;
        InitializeComponent();
        RecallSettingsHost.Content = new RecallView(model, settingsOnly: true);
        _model.PropertyChanged += OnModelChanged;
        Loaded += async (_, _) =>
        {
            UpdateAll();
            await _model.LoadVoicesIfNeededAsync();
        };
        Closing += (_, e) =>
        {
            e.Cancel = true;
            Hide();
        };
    }

    private void OnModelChanged(object? sender, PropertyChangedEventArgs e) =>
        Dispatcher.BeginInvoke(UpdateAll);

    private void UpdateAll()
    {
        _suppressUiEvents = true;
        try
        {
            ModelCombo.SelectedIndex = Array.IndexOf(AppModel.ModelIds, _model.ModelId);
            KeyStatusLabel.Text = _model.HasApiKey
                ? "🛡 API key saved (DPAPI encrypted)"
                : "🔑 API key not configured";
            EditKeyButton.Content = _model.HasApiKey ? "Replace API Key…" : "Add API Key…";
            KeyPopupHeading.Text = _model.HasApiKey ? "Replace ElevenLabs API Key" : "Add ElevenLabs API Key";
            RemoveKeyButton.Visibility = _model.HasApiKey ? Visibility.Visible : Visibility.Collapsed;

            var outputs = _model.Devices.OutputDevices;
            OutputCombo.ItemsSource = new[] { "Choose an output…" }
                .Concat(outputs.Select(d => d.IsVirtualCable ? $"{d.Name} — recommended" : d.Name))
                .ToList();
            OutputCombo.SelectedIndex = outputs.FindIndex(d => d.Id == _model.SelectedDeviceId) + 1;
            ExclusiveCheck.IsChecked = _model.ExclusiveMicFeed;
            PreflightCheck.IsChecked = _model.Settings.CheckRoutingBeforeMeetings;
            FeedStatus.Text = _model.MicFeedDescription;
            ShowRouting(_model.LastRoutingCheck);
        }
        finally
        {
            _suppressUiEvents = false;
        }
    }

    private void OnModelSelected(object sender, SelectionChangedEventArgs e)
    {
        if (!_suppressUiEvents && ModelCombo.SelectedIndex >= 0)
            _model.ModelId = AppModel.ModelIds[ModelCombo.SelectedIndex];
    }

    private void OnEditKeyClick(object sender, RoutedEventArgs e)
    {
        KeyBox.Clear();
        SetKeyPopupError(null);
        KeyPopup.IsOpen = true;
    }

    private void OnKeyPopupOpened(object sender, EventArgs e) => KeyBox.Focus();

    private void OnKeyPopupCancel(object sender, RoutedEventArgs e)
    {
        KeyBox.Clear();
        KeyPopup.IsOpen = false;
    }

    private async void OnSaveKeyClick(object sender, RoutedEventArgs e)
    {
        SaveKeyButton.IsEnabled = false;
        SaveKeyButton.Content = "Validating…";
        SetKeyPopupError(null);
        try
        {
            await _model.ValidateAndSaveApiKeyAsync(KeyBox.Password);
            KeyBox.Clear();
            KeyPopup.IsOpen = false;
            ShowFeedback("API key validated and saved.");
        }
        catch (Exception error)
        {
            SetKeyPopupError(error.Message);
        }
        finally
        {
            SaveKeyButton.IsEnabled = true;
            SaveKeyButton.Content = "Save Key";
        }
    }

    private void OnRemoveKeyClick(object sender, RoutedEventArgs e)
    {
        _model.RemoveApiKey();
        KeyBox.Clear();
        KeyPopup.IsOpen = false;
        ShowFeedback("API key removed.");
    }

    private void SetKeyPopupError(string? message)
    {
        KeyPopupError.Text = message ?? "";
        KeyPopupError.Visibility = message is null ? Visibility.Collapsed : Visibility.Visible;
    }

    private void OnOutputSelected(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressUiEvents) return;
        var outputs = _model.Devices.OutputDevices;
        int index = OutputCombo.SelectedIndex - 1;
        if (index >= 0 && index < outputs.Count && outputs[index].Id != _model.SelectedDeviceId)
        {
            _model.SelectedDeviceId = outputs[index].Id;
        }
    }

    private void OnExclusiveChanged(object sender, RoutedEventArgs e)
    {
        if (_suppressUiEvents) return;
        _model.ExclusiveMicFeed = ExclusiveCheck.IsChecked == true;
    }

    private void OnPreflightChanged(object sender, RoutedEventArgs e)
    {
        if (_suppressUiEvents) return;
        _model.Settings.CheckRoutingBeforeMeetings = PreflightCheck.IsChecked == true;
        _model.Settings.Save();
    }

    private async void OnCheckRoutingClick(object sender, RoutedEventArgs e)
    {
        CheckRoutingButton.IsEnabled = false;
        CheckRoutingButton.Content = "Checking…";
        try
        {
            ShowRouting(await _model.CheckRoutingAsync());
        }
        catch (Exception error)
        {
            RoutingResult.Text = error.Message;
            RoutingResult.Foreground = Brushes.Red;
            RoutingResult.Visibility = Visibility.Visible;
        }
        finally
        {
            CheckRoutingButton.IsEnabled = true;
            CheckRoutingButton.Content = "Check Routing";
        }
    }

    private async void OnMakeDefaultMicClick(object sender, RoutedEventArgs e)
    {
        if (_model.LastRoutingCheck?.MicsReached.FirstOrDefault() is not string mic) return;
        try
        {
            var name = DefaultMicrophone.Set(mic);
            ShowFeedback($"{name} is now the Windows default microphone.");
            ShowRouting(await _model.CheckRoutingAsync());
        }
        catch (Exception error)
        {
            ShowFeedback(error.Message);
        }
    }

    private void ShowRouting(RoutingCheckResult? result)
    {
        if (result is null) { RoutingResult.Visibility = Visibility.Collapsed; MakeDefaultMicButton.Visibility = Visibility.Collapsed; return; }
        RoutingResult.Text = (result.Passed ? "✓ Routing passed. " : "✗ Routing failed. ") + result.Summary;
        RoutingResult.Foreground = result.Passed ? (result.DefaultMicReached ? Brushes.Green : Brushes.DarkOrange) : Brushes.Red;
        RoutingResult.Visibility = Visibility.Visible;
        var mic = result.MicsReached.FirstOrDefault();
        MakeDefaultMicButton.Content = $"Make {mic} the Default Microphone";
        MakeDefaultMicButton.Visibility = mic is not null && !result.DefaultMicReached ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OnRefreshDevicesClick(object sender, RoutedEventArgs e)
    {
        _model.Devices.Refresh();
        UpdateAll();
    }

    private void ShowFeedback(string? message)
    {
        Feedback.Text = message ?? "";
        Feedback.Visibility = message is null ? Visibility.Collapsed : Visibility.Visible;
    }

    private void OnLinkNavigate(object sender, RequestNavigateEventArgs e)
    {
        Process.Start(new ProcessStartInfo(e.Uri.AbsoluteUri) { UseShellExecute = true });
        e.Handled = true;
    }
}
