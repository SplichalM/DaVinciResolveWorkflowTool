using System;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32.SafeHandles;

namespace DaVinciResolveWorkflowTool.Infrastructure;

// The lease is held for the complete application lifetime, before any database is opened.
// A second process can only signal activation; it never creates another application window.
internal sealed class SingleInstanceGate : IDisposable
{
    private readonly FileStream lease;
    private readonly CancellationTokenSource stop = new();
    private readonly Task listener;

    private SingleInstanceGate(FileStream lease, string pipe, Action activate)
    {
        this.lease = lease;
        listener = Task.Run(() => ListenAsync(pipe, activate, stop.Token));
    }

    internal static SingleInstanceGate? Enter(string dataRoot, Action activate)
    {
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(dataRoot));
        Directory.CreateDirectory(root);
        var key = OperatingSystem.IsWindows() ? root.ToUpperInvariant() : root;
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)))[..24];
        var pipe = "DRWT-" + hash;
        FileStream lease;
        try { lease = new FileStream(Path.Combine(root, "application.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
        catch (IOException)
        {
            NotifyExisting(pipe);
            return null;
        }
        return new SingleInstanceGate(lease, pipe, activate);
    }

    private static void NotifyExisting(string name)
    {
        try
        {
            using var client = new NamedPipeClientStream(".", name, PipeDirection.Out, PipeOptions.CurrentUserOnly);
            client.Connect(2500);
            // Permit the already running window to receive foreground focus on Windows when the OS allows it.
            if (OperatingSystem.IsWindows() && GetNamedPipeServerProcessId(client.SafePipeHandle, out uint pid))
                AllowSetForegroundWindow(pid);
            client.WriteByte(1);
            client.Flush();
        }
        catch (Exception ex) when (ex is IOException or TimeoutException or UnauthorizedAccessException)
        { System.Diagnostics.Debug.WriteLine("Existing application activation: " + ex.Message); }
    }

    private static async Task ListenAsync(string name, Action activate, CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            try
            {
                using var server = new NamedPipeServerStream(name, PipeDirection.In, 1, PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                await server.WaitForConnectionAsync(token);
                var buffer = new byte[1];
                using var read = CancellationTokenSource.CreateLinkedTokenSource(token);
                read.CancelAfter(TimeSpan.FromSeconds(2));
                if (await server.ReadAsync(buffer, read.Token) == 1 && buffer[0] == 1 && !token.IsCancellationRequested)
                    activate();
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { break; }
            catch (OperationCanceledException) { }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                System.Diagnostics.Debug.WriteLine("Application activation listener: " + ex.Message);
                try { await Task.Delay(100, token); } catch (OperationCanceledException) { break; }
            }
        }
    }

    public void Dispose()
    {
        stop.Cancel();
        try { listener.GetAwaiter().GetResult(); }
        finally { stop.Dispose(); lease.Dispose(); }
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetNamedPipeServerProcessId(SafePipeHandle pipe, out uint serverProcessId);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AllowSetForegroundWindow(uint processId);
}
