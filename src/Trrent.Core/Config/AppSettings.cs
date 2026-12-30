using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Win32;

namespace Trrent.Core.Config;

public enum EncryptionMode
{
    Forced = 0,
    Preferred = 1,
    Plaintext = 2
}

public enum ScheduleSlotMode
{
    Normal = 0,
    Alt = 1,
    Paused = 2
}

public sealed class PerTorrentLimitConfig
{
    public int DownloadLimitKBps { get; set; }
    public int UploadLimitKBps { get; set; }
}

public sealed class DhtSettings
{
    public bool AggressiveLookups { get; set; } = true;
    public int BlockRatelimit { get; set; } = 5;
    public int BlockTimeout { get; set; } = 300;
    public bool EnforceNodeId { get; set; } = false;
    public bool ExtendedRoutingTable { get; set; } = true;
    public bool IgnoreDarkInternet { get; set; } = true;
    public int ItemLifetime { get; set; } = 0;
    public int MaxDhtItems { get; set; } = 700;
    public int MaxFailCount { get; set; } = 20;
    public int MaxPeers { get; set; } = 500;
    public int MaxPeersReply { get; set; } = 100;
    public int MaxTorrentSearchReply { get; set; } = 20;
    public int MaxTorrents { get; set; } = 2000;
    public bool PrivacyLookups { get; set; } = false;
    public bool ReadOnly { get; set; } = false;
    public bool RestrictRoutingIps { get; set; } = true;
    public bool RestrictSearchIps { get; set; } = true;
    public int SearchBranching { get; set; } = 5;

    public DhtSettings Clone() => (DhtSettings)MemberwiseClone();
}

public sealed class AppSettings
{
    // General
    public string SavePath { get; set; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
    public string IncompletePath { get; set; } = string.Empty;
    public bool AutoStartWithWindows { get; set; } = false;
    public bool ShowAddTorrentDialog { get; set; } = true;
    public bool MinimizeToTray { get; set; } = true;
    public int MaxActiveDownloads { get; set; } = 5;
    public int MaxActiveSeeding { get; set; } = 5;

    // Performance & Connection
    public int ListenPort { get; set; } = 51413;
    public int MaxGlobalConnections { get; set; } = 300;
    public int MaxConnectionsPerTorrent { get; set; } = 80;
    public int MaxUploadSlots { get; set; } = 16;
    public int RequestQueueDepth { get; set; } = 32;
    public int DiskCacheSizeMb { get; set; } = 64;
    public bool PreallocateFiles { get; set; } = false;
    public bool SequentialByDefault { get; set; } = false;
    public int AlertQueueSize { get; set; } = 100000;

    // Bandwidth & Scheduler
    public int GlobalDownloadLimitKBps { get; set; } = 0; // 0 = unlimited
    public int GlobalUploadLimitKBps { get; set; } = 0;   // 0 = unlimited
    public int AltDownloadLimitKBps { get; set; } = 500;
    public int AltUploadLimitKBps { get; set; } = 100;
    public bool UseAltSpeeds { get; set; } = false;
    public bool ScheduleEnabled { get; set; } = false;
    public int[][] ScheduleGrid { get; set; } = CreateDefaultScheduleGrid();
    public Dictionary<string, PerTorrentLimitConfig> PerTorrentLimits { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    // Security & Privacy
    public string BoundInterfaceId { get; set; } = string.Empty;
    public string BoundInterfaceName { get; set; } = string.Empty;
    public bool KillSwitchEnabled { get; set; } = false;
    public EncryptionMode EncryptionMode { get; set; } = EncryptionMode.Forced;
    public bool AnonymousMode { get; set; } = true;
    public string CustomPeerIdPrefix { get; set; } = "-TR0100-";
    public bool EnableDht { get; set; } = true;
    public bool EnablePex { get; set; } = true;

    // DHT Advanced (matches uTorrent Web / libtorrent 18 DHT parameters)
    public DhtSettings Dht { get; set; } = new();

    public List<string> DhtBootstrapNodes { get; set; } = new()
    {
        "router.bittorrent.com:6881",
        "dht.transmissionbt.com:6881",
        "router.utorrent.com:6881",
        "dht.aelitis.com:6881"
    };

    public static int[][] CreateDefaultScheduleGrid()
    {
        var grid = new int[7][];
        for (int d = 0; d < 7; d++)
            grid[d] = new int[24];
        return grid;
    }

    public ScheduleSlotMode GetScheduleMode(DateTime dt)
    {
        int day = (int)dt.DayOfWeek;
        int hour = dt.Hour;
        if (ScheduleGrid is null || ScheduleGrid.Length != 7 || ScheduleGrid[day] is null || ScheduleGrid[day].Length != 24)
            return ScheduleSlotMode.Normal;
        return (ScheduleSlotMode)Math.Clamp(ScheduleGrid[day][hour], 0, 2);
    }

    public AppSettings Clone()
    {
        var json = JsonSerializer.Serialize(this, SettingsStore.JsonOptions);
        return JsonSerializer.Deserialize<AppSettings>(json, SettingsStore.JsonOptions) ?? new AppSettings();
    }
}

public static class SettingsStore
{
    public static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };

    public static string DefaultConfigDir =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Trrent");

    public static string DefaultConfigPath => Path.Combine(DefaultConfigDir, "config.json");

    public static AppSettings Load(string? path = null)
    {
        var target = path ?? DefaultConfigPath;
        if (!File.Exists(target))
            return new AppSettings();

        try
        {
            var json = File.ReadAllText(target);
            var settings = JsonSerializer.Deserialize<AppSettings>(json, JsonOptions) ?? new AppSettings();
            if (settings.ScheduleGrid is null || settings.ScheduleGrid.Length != 7)
                settings.ScheduleGrid = AppSettings.CreateDefaultScheduleGrid();
            settings.Dht ??= new DhtSettings();
            settings.DhtBootstrapNodes ??= new List<string>();
            settings.PerTorrentLimits = settings.PerTorrentLimits is null
                ? new Dictionary<string, PerTorrentLimitConfig>(StringComparer.OrdinalIgnoreCase)
                : new Dictionary<string, PerTorrentLimitConfig>(settings.PerTorrentLimits, StringComparer.OrdinalIgnoreCase);
            return settings;
        }
        catch
        {
            return new AppSettings();
        }
    }

    public static void Save(AppSettings settings, string? path = null)
    {
        var target = path ?? DefaultConfigPath;
        var dir = Path.GetDirectoryName(target);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);

        var tempPath = target + ".tmp";
        var json = JsonSerializer.Serialize(settings, JsonOptions);
        File.WriteAllText(tempPath, json);
        File.Move(tempPath, target, overwrite: true);
    }

    public static void ApplyWindowsAutoStart(bool enabled, string? executablePath = null)
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(
                @"Software\Microsoft\Windows\CurrentVersion\Run", writable: true);
            if (key is null) return;

            const string appName = "Trrent";
            if (enabled)
            {
                var exe = executablePath ?? Environment.ProcessPath;
                if (!string.IsNullOrWhiteSpace(exe))
                    key.SetValue(appName, $"\"{exe}\" --minimized");
            }
            else
            {
                key.DeleteValue(appName, throwOnMissingValue: false);
            }
        }
        catch
        {
            // Ignore registry errors in restricted environments
        }
    }
}
