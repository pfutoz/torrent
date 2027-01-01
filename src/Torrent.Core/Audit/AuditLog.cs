namespace Torrent.Core.Audit;

/// <summary>
/// セキュリティ・通信監査ログのカテゴリ分類。
/// </summary>
public enum AuditCategory
{
    Engine,
    Security,
    KillSwitch,
    Encryption,
    Network,
    Dht,
    Tracker,
    Storage,
    Migration
}

public enum AuditSeverity
{
    Info,
    Warning,
    Error,
    Blocked
}

public sealed record AuditEntry(
    DateTime Timestamp,
    AuditCategory Category,
    AuditSeverity Severity,
    string Message)
{
    public string TimeText => Timestamp.ToString("HH:mm:ss.fff");
}

public sealed class AuditLog
{
    private readonly object _sync = new();
    private readonly LinkedList<AuditEntry> _entries = new();
    private readonly int _capacity;

    public event Action<AuditEntry>? EntryAdded;

    public AuditLog(int capacity = 2000)
    {
        _capacity = Math.Max(100, capacity);
    }

    public void Log(AuditCategory category, AuditSeverity severity, string message)
    {
        var entry = new AuditEntry(DateTime.Now, category, severity, message);
        lock (_sync)
        {
            _entries.AddLast(entry);
            while (_entries.Count > _capacity)
                _entries.RemoveFirst();
        }
        EntryAdded?.Invoke(entry);
    }

    public void Info(AuditCategory category, string message) => Log(category, AuditSeverity.Info, message);
    public void Warn(AuditCategory category, string message) => Log(category, AuditSeverity.Warning, message);
    public void Error(AuditCategory category, string message) => Log(category, AuditSeverity.Error, message);
    public void Blocked(AuditCategory category, string message) => Log(category, AuditSeverity.Blocked, message);

    public IReadOnlyList<AuditEntry> Snapshot()
    {
        lock (_sync)
        {
            return _entries.ToList();
        }
    }

    public void Clear()
    {
        lock (_sync)
        {
            _entries.Clear();
        }
    }
}
