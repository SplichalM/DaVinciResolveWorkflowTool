using System;
using Avalonia;
using Avalonia.Media;
namespace DaVinciResolveWorkflowTool;
internal static class Program
{
    [STAThread]
    public static void Main(string[] args)
        => AppBuilder.Configure<App>()
            .UsePlatformDetect()
            .With(new FontManagerOptions { DefaultFamilyName = "avares://DaVinciResolveWorkflowTool/Assets/Fonts#Saira SemiCondensed" })
            .StartWithClassicDesktopLifetime(args);
}
