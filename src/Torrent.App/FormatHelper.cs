using Torrent.Core.Config;
using Torrent.Core.Engine;

namespace Torrent.App;

/// <summary>
/// バイトサイズ・通信速度・残り時間・トレント状態などを日本語 UI 向けに整形するヘルパー。
/// </summary>
public static class FormatHelper
{
    public static string FormatBytes(long bytes)
    {
        if (bytes < 0) bytes = 0;
        string[] units = { "B", "KB", "MB", "GB", "TB" };
        double val = bytes;
        int idx = 0;
        while (val >= 1024 && idx < units.Length - 1)
        {
            val /= 1024;
            idx++;
        }
        return idx == 0 ? $"{val:0} {units[idx]}" : $"{val:0.00} {units[idx]}";
    }

    public static string FormatSpeed(double bytesPerSec)
    {
        if (bytesPerSec <= 0.1) return "0 B/s";
        return FormatBytes((long)bytesPerSec) + "/s";
    }

    public static string FormatEta(TimeSpan? eta)
    {
        if (eta is null) return "∞";
        if (eta.Value.TotalDays >= 1)
            return $"{(int)eta.Value.TotalDays}日 {eta.Value.Hours:D2}:{eta.Value.Minutes:D2}";
        return $"{(int)eta.Value.TotalHours:D2}:{eta.Value.Minutes:D2}:{eta.Value.Seconds:D2}";
    }

    public static string FormatState(TorrentState state) => state switch
    {
        TorrentState.FetchingMetadata => "メタデータ取得中",
        TorrentState.Checking => "ハッシュ検証中",
        TorrentState.Queued => "順番待ち",
        TorrentState.Downloading => "ダウンロード中",
        TorrentState.Seeding => "シード中",
        TorrentState.Paused => "一時停止",
        TorrentState.StoppedByKillSwitch => "Kill-Switch 停止",
        TorrentState.Error => "エラー",
        _ => state.ToString()
    };

    public static string FormatEncryption(EncryptionMode mode) => mode switch
    {
        EncryptionMode.Forced => "MSE 強制",
        EncryptionMode.Preferred => "MSE 優先",
        EncryptionMode.Plaintext => "平文許可",
        _ => mode.ToString()
    };
}
