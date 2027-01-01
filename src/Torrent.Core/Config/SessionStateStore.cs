using System.Text.Json;
using System.Text.Json.Serialization;
using Torrent.Core.Protocol;

namespace Torrent.Core.Config;

/// <summary>
/// アプリ終了・再起動をまたいで復元するための個別トレントセッション永続化モデル。
/// </summary>
public sealed class PersistedTorrentSession
{
    public string InfoHashHex { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string SavePath { get; set; } = string.Empty;
    public string? SourceTorrentFilePath { get; set; }
    public int QueueOrder { get; set; } = 1;
    public bool SequentialDownload { get; set; }
    public int DownloadLimitKBps { get; set; }
    public int UploadLimitKBps { get; set; }
    public long TotalDownloaded { get; set; }
    public long TotalUploaded { get; set; }
    public bool IsUserPaused { get; set; }
    public bool AutoResume { get; set; }
    public List<string> Trackers { get; set; } = new();
    public List<FilePriority>? FilePriorities { get; set; }
    public string? RawInfoBytesBase64 { get; set; }
}

/// <summary>
/// sessions.json のルートコンテナ。
/// </summary>
public sealed class PersistedSessionState
{
    public int Version { get; set; } = 1;
    public DateTime SavedAtUtc { get; set; } = DateTime.UtcNow;
    public List<PersistedTorrentSession> Sessions { get; set; } = new();
}

/// <summary>
/// 通信中および登録済みトレントセッションの原子的（アトミック）な永続化を行うストア。
/// %APPDATA%\Torrent\sessions.json に UTF-8 JSON として保存される。
/// </summary>
public static class SessionStateStore
{
    private static readonly object _ioLock = new();

    public static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };

    public static string DefaultStatePath => Path.Combine(SettingsStore.DefaultConfigDir, "sessions.json");

    /// <summary>保存済みセッション一覧を読み込む。ファイル不在または破損時は空の状態を返す。</summary>
    public static PersistedSessionState Load(string? path = null)
    {
        var target = path ?? DefaultStatePath;
        lock (_ioLock)
        {
            if (!File.Exists(target))
                return new PersistedSessionState();

            try
            {
                var json = File.ReadAllText(target);
                var state = JsonSerializer.Deserialize<PersistedSessionState>(json, JsonOptions);
                if (state is null)
                    return new PersistedSessionState();
                state.Sessions ??= new List<PersistedTorrentSession>();
                return state;
            }
            catch
            {
                return new PersistedSessionState();
            }
        }
    }

    /// <summary>一時ファイルへ書き出した後、リネーム置換で安全にセッション状態を保存する。</summary>
    public static void Save(PersistedSessionState state, string? path = null)
    {
        var target = path ?? DefaultStatePath;
        lock (_ioLock)
        {
            var dir = Path.GetDirectoryName(target);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);

            state.SavedAtUtc = DateTime.UtcNow;
            var tempPath = target + ".tmp";
            var json = JsonSerializer.Serialize(state, JsonOptions);
            File.WriteAllText(tempPath, json);
            File.Move(tempPath, target, overwrite: true);
        }
    }
}
