using System.IO;
using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;

namespace Kitecue.App;

/// <summary>
/// Single-instance mutex plus same-user restricted named pipe with per-launch nonce
/// so secondary Explorer launches activate the running tray app cleanly without listening on any socket.
/// </summary>
public sealed class SingleInstanceGuard : IDisposable
{
    private const string MutexName = @"Local\Kitecue.SingleInstance.v1";
    private const string PipeName = "Kitecue.Activate.v1";

    private readonly Mutex _mutex;
    private readonly CancellationTokenSource _cts = new();
    private readonly string _nonceFile;
    private readonly string _nonce;
    private bool _disposed;

    public bool IsPrimaryInstance { get; }

    public event Action? ActivationRequested;

    public SingleInstanceGuard()
    {
        var dataDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Kitecue");
        Directory.CreateDirectory(dataDir);
        _nonceFile = Path.Combine(dataDir, "instance.nonce");

        _mutex = new Mutex(initiallyOwned: true, MutexName, out bool createdNew);
        IsPrimaryInstance = createdNew;
        _nonce = Convert.ToHexString(RandomNumberGenerator.GetBytes(16));

        if (IsPrimaryInstance)
        {
            File.WriteAllText(_nonceFile, _nonce);
            _ = Task.Run(() => PipeListenLoopAsync(_cts.Token));
        }
    }

    public bool SignalPrimaryToActivate()
    {
        try
        {
            if (!File.Exists(_nonceFile)) return false;
            string nonce = File.ReadAllText(_nonceFile).Trim();
            using var client = new NamedPipeClientStream(".", PipeName, PipeDirection.Out);
            client.Connect(1500);
            byte[] payload = Encoding.UTF8.GetBytes($"ACTIVATE:{nonce}\n");
            client.Write(payload, 0, payload.Length);
            client.Flush();
            return true;
        }
        catch
        {
            return false;
        }
    }

    private async Task PipeListenLoopAsync(CancellationToken ct)
    {
        var userSid = WindowsIdentity.GetCurrent().User;
        var pipeSecurity = new PipeSecurity();
        if (userSid is not null)
        {
            pipeSecurity.AddAccessRule(new PipeAccessRule(
                userSid,
                PipeAccessRights.ReadWrite | PipeAccessRights.CreateNewInstance,
                AccessControlType.Allow));
        }

        while (!ct.IsCancellationRequested)
        {
            try
            {
                using var server = NamedPipeServerStreamAcl.Create(
                    PipeName,
                    PipeDirection.In,
                    maxNumberOfServerInstances: 1,
                    PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous,
                    inBufferSize: 512,
                    outBufferSize: 0,
                    pipeSecurity);

                await server.WaitForConnectionAsync(ct).ConfigureAwait(false);
                using var reader = new StreamReader(server, Encoding.UTF8, leaveOpen: true);
                string? line = await reader.ReadLineAsync(ct).ConfigureAwait(false);
                if (string.Equals(line, $"ACTIVATE:{_nonce}", StringComparison.Ordinal))
                {
                    ActivationRequested?.Invoke();
                }
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch
            {
                await Task.Delay(200, ct).ConfigureAwait(false);
            }
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _cts.Cancel();
        if (IsPrimaryInstance)
        {
            try { if (File.Exists(_nonceFile)) File.Delete(_nonceFile); } catch { }
            try { _mutex.ReleaseMutex(); } catch { }
        }
        _mutex.Dispose();
        _cts.Dispose();
    }
}
