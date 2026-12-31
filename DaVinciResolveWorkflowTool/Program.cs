using System;
using System.IO;
using Avalonia;
using Avalonia.Media;
using DaVinciResolveWorkflowTool.Infrastructure;
namespace DaVinciResolveWorkflowTool;
internal static class Program
{
    private static readonly object activationSync = new();
    private static Action? activateWindow;
    private static bool activationPending;

    [STAThread]
    public static void Main(string[] args)
    {
        var root = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (string.IsNullOrEmpty(root)) throw new DirectoryNotFoundException("Local application data unavailable.");
        using var instance = SingleInstanceGate.Enter(Path.Combine(root, "DaVinciResolveWorkflowTool"), RequestActivation);
        if (instance == null) return;
        AppBuilder.Configure<App>()
            .UsePlatformDetect()
            .With(new FontManagerOptions { DefaultFamilyName = "avares://DaVinciResolveWorkflowTool/Assets/Fonts#Saira SemiCondensed" })
            .StartWithClassicDesktopLifetime(args);
    }

    private static void RequestActivation()
    {
        Action? activate;
        lock (activationSync)
        {
            activate = activateWindow;
            if (activate == null) activationPending = true;
        }
        activate?.Invoke();
    }

    internal static void SetActivationHandler(Action? handler)
    {
        bool pending;
        lock (activationSync)
        {
            activateWindow = handler;
            pending = activationPending && handler != null;
            if (pending) activationPending = false;
        }
        if (pending) handler?.Invoke();
    }
}
