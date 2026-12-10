using System.IO;
using System.Text.Json;

namespace BotSpeaker;

/// <summary>JSON-file settings — the Windows counterpart of the macOS UserDefaults keys.</summary>
public sealed class AppSettings
{
    public string ModelId { get; set; } = "eleven_flash_v2";
    public string LastRecallMeeting { get; set; } = "";
    public string VoiceId { get; set; } = "JBFqnCBsd6RMkjVDRZzb";
    public string OutputDeviceId { get; set; } = "";
    public bool LoopEnabled { get; set; }
    public double OutputVolume { get; set; } = 1;
    /// <summary>Play local speech on a virtual cable in WASAPI exclusive mode, so it reaches the cable's
    /// capture side (the meeting microphone) but never a loopback of the cable's render side.</summary>
    public bool ExclusiveMicFeed { get; set; } = true;
    /// <summary>Run the routing check before the first local turn of a hosted meeting.</summary>
    public bool CheckRoutingBeforeMeetings { get; set; } = true;
    public string SelectedScriptId { get; set; } = "";
    public string OrchestrationSpeakerName { get; set; } = "";
    public string OrchestrationSessionRoomId { get; set; } = "";
    public string OrchestrationSessionPairingCode { get; set; } = "";
    public string OrchestrationSessionMode { get; set; } = "";
    public Dictionary<string, List<OrchestratedSpeakerPreference>> OrchestratedMeetingSpeakers { get; set; } = [];
    /// <summary>Zero-based speaker seats that play on this PC in Host in Recall.ai, per meeting template.</summary>
    public Dictionary<string, List<int>> RecallLocalSpeakers { get; set; } = [];
    public string LastPlayableScriptId { get; set; } = "";
    /// <summary>Preferred loopback port for the control API; 0 means the default (47311).</summary>
    public int ControlPort { get; set; }
    public List<CustomSpeechScript> CustomScripts { get; set; } = [];

    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    private static string FilePath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "BotSpeaker", "settings.json");

    public static AppSettings Load()
    {
        try
        {
            if (File.Exists(FilePath))
            {
                return JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(FilePath)) ?? new AppSettings();
            }
        }
        catch (JsonException)
        {
        }
        return new AppSettings();
    }

    public void Save()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
        File.WriteAllText(FilePath, JsonSerializer.Serialize(this, JsonOptions));
    }
}

public sealed class OrchestratedSpeakerPreference
{
    public int Slot { get; set; }
    public string Name { get; set; } = "";
    public string VoiceId { get; set; } = "";
    public string VoiceName { get; set; } = "";
}
