using Torrent.Core.Config;

namespace Torrent.Core.Engine;

public sealed class TokenBucket
{
    private readonly object _sync = new();
    private double _tokens;
    private long _lastTickMs;

    public TokenBucket()
    {
        _lastTickMs = Environment.TickCount64;
    }

    public async ValueTask ConsumeAsync(int bytes, int limitKBps, CancellationToken ct)
    {
        if (limitKBps <= 0 || bytes <= 0)
            return;

        double rateBytesPerSec = limitKBps * 1024.0;
        double maxBurst = Math.Max(rateBytesPerSec * 0.5, 32768);

        while (!ct.IsCancellationRequested)
        {
            int delayMs = 0;
            lock (_sync)
            {
                long now = Environment.TickCount64;
                double elapsedSec = Math.Max(0, (now - _lastTickMs) / 1000.0);
                _lastTickMs = now;
                _tokens = Math.Min(maxBurst, _tokens + elapsedSec * rateBytesPerSec);

                if (_tokens >= bytes)
                {
                    _tokens -= bytes;
                    return;
                }

                double deficit = bytes - _tokens;
                delayMs = (int)Math.Ceiling((deficit / rateBytesPerSec) * 1000.0);
                delayMs = Math.Clamp(delayMs, 5, 250);
            }

            await Task.Delay(delayMs, ct).ConfigureAwait(false);
        }
    }
}

/// <summary>
/// グローバル（トータル）・トレント個別・7曜日×24時間スケジューラを統合したトークンバケット方式の帯域制御クラス。
/// </summary>
public sealed class BandwidthController
{
    private readonly TokenBucket _globalDownload = new();
    private readonly TokenBucket _globalUpload = new();
    private AppSettings _settings;

    public BandwidthController(AppSettings settings)
    {
        _settings = settings;
    }

    public void UpdateSettings(AppSettings settings) => _settings = settings;

    public ScheduleSlotMode GetEffectiveMode(DateTime? now = null)
    {
        if (_settings.ScheduleEnabled)
            return _settings.GetScheduleMode(now ?? DateTime.Now);

        return _settings.UseAltSpeeds ? ScheduleSlotMode.Alt : ScheduleSlotMode.Normal;
    }

    public bool IsPausedBySchedule(DateTime? now = null) =>
        GetEffectiveMode(now) == ScheduleSlotMode.Paused;

    public int GetEffectiveGlobalDownloadLimitKBps(DateTime? now = null) =>
        GetEffectiveMode(now) switch
        {
            ScheduleSlotMode.Alt => _settings.AltDownloadLimitKBps,
            ScheduleSlotMode.Paused => 1, // Paused torrents won't transfer; guard fallback
            _ => _settings.GlobalDownloadLimitKBps
        };

    public int GetEffectiveGlobalUploadLimitKBps(DateTime? now = null) =>
        GetEffectiveMode(now) switch
        {
            ScheduleSlotMode.Alt => _settings.AltUploadLimitKBps,
            ScheduleSlotMode.Paused => 1,
            _ => _settings.GlobalUploadLimitKBps
        };

    public async ValueTask ConsumeDownloadAsync(int bytes, TokenBucket? torrentBucket, int torrentLimitKBps, CancellationToken ct)
    {
        int globalLimit = GetEffectiveGlobalDownloadLimitKBps();
        if (globalLimit > 0)
            await _globalDownload.ConsumeAsync(bytes, globalLimit, ct).ConfigureAwait(false);
        if (torrentBucket is not null && torrentLimitKBps > 0)
            await torrentBucket.ConsumeAsync(bytes, torrentLimitKBps, ct).ConfigureAwait(false);
    }

    public async ValueTask ConsumeUploadAsync(int bytes, TokenBucket? torrentBucket, int torrentLimitKBps, CancellationToken ct)
    {
        int globalLimit = GetEffectiveGlobalUploadLimitKBps();
        if (globalLimit > 0)
            await _globalUpload.ConsumeAsync(bytes, globalLimit, ct).ConfigureAwait(false);
        if (torrentBucket is not null && torrentLimitKBps > 0)
            await torrentBucket.ConsumeAsync(bytes, torrentLimitKBps, ct).ConfigureAwait(false);
    }
}
