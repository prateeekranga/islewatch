using System.IO.Pipes;
using System.Text;

namespace Islewatch.Windows.Interop;

/// <summary>
/// Enforces single-instance execution (SHL-9): a second launch sends "OPEN_COMMAND" over a local named pipe
/// to the primary instance and exits cleanly.
/// </summary>
public sealed class SingleInstanceManager : IDisposable
{
    // These keep the app's former name on purpose, so an old and a new version can never run side by side.
    private const string MutexName = @"Local\IslandApp.SingleInstance.Mutex.v1";
    private const string PipeName = "IslandApp.SingleInstance.Pipe.v1";

    private readonly Mutex _mutex;
    private readonly CancellationTokenSource _cts = new();
    private int _disposed;
    private bool _listeningStarted;

    public bool IsPrimaryInstance { get; }
    public event Action? SecondInstanceActivated;

    public SingleInstanceManager()
    {
        _mutex = new Mutex(initiallyOwned: true, MutexName, out bool createdNew);
        IsPrimaryInstance = createdNew;
    }

    public static bool NotifyPrimaryInstance(int timeoutMs = 800)
    {
        try
        {
            using var client = new NamedPipeClientStream(".", PipeName, PipeDirection.Out);
            client.Connect(timeoutMs);
            var bytes = Encoding.UTF8.GetBytes("OPEN_COMMAND\n");
            client.Write(bytes, 0, bytes.Length);
            client.Flush();
            return true;
        }
        catch
        {
            return false;
        }
    }

    public void StartListening()
    {
        if (!IsPrimaryInstance) return;
        _listeningStarted = true;
        var ct = _cts.Token;

        _ = Task.Run(async () =>
        {
            try
            {
                while (!ct.IsCancellationRequested)
                {
                    try
                    {
                        await using var server = new NamedPipeServerStream(
                            PipeName,
                            PipeDirection.In,
                            maxNumberOfServerInstances: 1,
                            PipeTransmissionMode.Byte,
                            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);

                        await server.WaitForConnectionAsync(ct).ConfigureAwait(false);
                        using var reader = new StreamReader(server, Encoding.UTF8);
                        var msg = await reader.ReadLineAsync(ct).ConfigureAwait(false);
                        if (string.Equals(msg, "OPEN_COMMAND", StringComparison.Ordinal))
                        {
                            SecondInstanceActivated?.Invoke();
                        }
                    }
                    catch (OperationCanceledException)
                    {
                        break;
                    }
                    catch
                    {
                        try { await Task.Delay(250, ct).ConfigureAwait(false); }
                        catch (OperationCanceledException) { break; }
                    }
                }
            }
            finally
            {
                _cts.Dispose();
            }
        });
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        try { _cts.Cancel(); } catch (ObjectDisposedException) { }
        if (!_listeningStarted) _cts.Dispose();
        if (IsPrimaryInstance)
        {
            try { _mutex.ReleaseMutex(); } catch { /* ignore */ }
        }
        _mutex.Dispose();
    }
}
