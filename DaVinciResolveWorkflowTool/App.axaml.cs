using DaVinciResolveWorkflowTool.Infrastructure.DatabaseAdapter;
using DaVinciResolveWorkflowTool.Features.Settings.Services;
using System;
using System.Linq;
using Avalonia.Threading;
using Avalonia;
using Avalonia.Platform;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
namespace DaVinciResolveWorkflowTool;
public partial class App : Application
{
    public override void Initialize() => AvaloniaXamlLoader.Load(this);

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            var settings = new SettingsService(DatabaseAdapter.OpenLocal());
            using var iconStream = AssetLoader.Open(new Uri("avares://DaVinciResolveWorkflowTool/Assets/Icons/WorkflowTool.ico"));
            var shell = new ViewModels.ShellViewModel(settings);
            desktop.MainWindow = new Window
            {
                Title = "DaVinci Resolve Workflow Tool",
                Icon = new WindowIcon(iconStream),
                WindowDecorations = WindowDecorations.None,
                MinWidth = 850,
                MinHeight = 550,
                Width = 1112,
                Height = 690,
                Content = new Views.MainView { DataContext = shell }
            };
            var window = desktop.MainWindow;
            window.Opened += (_, _) => Program.SetActivationHandler(() => Dispatcher.UIThread.Post(() =>
            {
                if (!window.IsVisible) return;
                if (window.WindowState == WindowState.Minimized) window.WindowState = WindowState.Normal;
                var target = window.OwnedWindows.LastOrDefault(child => child.IsVisible) ?? window;
                if (target.WindowState == WindowState.Minimized) target.WindowState = WindowState.Normal;
                target.Activate();
            }));
            window.Closed += (_, _) => Program.SetActivationHandler(null);
            desktop.MainWindow.Closing += (_, e) => { if (shell.ProjectArchiver.ArchiveRunning || shell.ProjectArchiver.ArchiveExporting) e.Cancel = true; };
            desktop.MainWindow.Closed += (_, _) => shell.ProjectArchiver.Dispose();
        }
        base.OnFrameworkInitializationCompleted();
    }
}
