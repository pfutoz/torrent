using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;

namespace Torrent.App;

/// <summary>
/// Enforces single-instance execution via a named Mutex and forwards command-line
/// arguments (.torrent files / magnet: URIs) from secondary instances via a Named Pipe.
/// </summary>
public sealed class SingleInstanceManager : IDisposable
{
    public const string DefaultMutexName = @"Local\Torrent_SingleInstance_Mutex";
    public const string DefaultPipeName = "Torrent_SingleInstance_Pipe";
    public const string ActivateCommand = "__ACTIVATE__";

    private readonly string _mutexName;
    private readonly string _pipeName;
    private Mutex? _mutex;
    private CancellationTokenSource? _cts;
    private bool _disposed;

    public bool IsPrimary { get; private set; }
    public event Action<string[]>? ArgumentsReceived;

    public SingleInstanceManager(string mutexName = DefaultMutexName, string pipeName = DefaultPipeName)
    {
        _mutexName = mutexName;
        _pipeName = pipeName;
    }

    public bool TryAcquirePrimary()
    {
        _mutex = new Mutex(initiallyOwned: true, name: _mutexName, createdNew: out bool createdNew);
        IsPrimary = createdNew;
        if (createdNew)
        {
            _cts = new CancellationTokenSource();
            _ = Task.Run(() => ListenLoopAsync(_cts.Token));
        }
        return createdNew;
    }

    public bool SendArgsToPrimary(string[] args, int timeoutMs = 2500)
    {
        var payloadArgs = args.Length > 0 ? args : new[] { ActivateCommand };
        var json = JsonSerializer.Serialize(payloadArgs);

        try
        {
            using var client = new NamedPipeClientStream(".", _pipeName, PipeDirection.Out);
            client.Connect(timeoutMs);
            using var writer = new StreamWriter(client, new UTF8Encoding(false)) { AutoFlush = true };
            writer.WriteLine(json);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private async Task ListenLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await using var server = new NamedPipeServerStream(
                    _pipeName,
                    PipeDirection.In,
                    NamedPipeServerStream.MaxAllowedServerInstances,
                    PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous);

                await server.WaitForConnectionAsync(ct).ConfigureAwait(false);
                using var reader = new StreamReader(server, Encoding.UTF8);
                var line = await reader.ReadLineAsync(ct).ConfigureAwait(false);
                if (!string.IsNullOrWhiteSpace(line))
                {
                    var args = JsonSerializer.Deserialize<string[]>(line);
                    if (args is { Length: > 0 })
                        ArgumentsReceived?.Invoke(args);
                }
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch
            {
                await Task.Delay(100, ct).ConfigureAwait(false);
            }
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { _cts?.Cancel(); } catch { }
        _cts?.Dispose();
        if (IsPrimary && _mutex is not null)
        {
            try { _mutex.ReleaseMutex(); } catch { }
        }
        _mutex?.Dispose();
    }
}
