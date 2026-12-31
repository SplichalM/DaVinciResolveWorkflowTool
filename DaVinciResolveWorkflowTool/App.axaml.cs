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
            DatabaseAdapter database;
            try { database = DatabaseAdapter.OpenLocal(); }
            catch (Exception ex)
            {
                var close = new Button { Content = "Close", HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Right };
                var error = new Window { Title = "Settings database unavailable", Width = 620, MinHeight = 210, SizeToContent = SizeToContent.Height,
                    Content = new StackPanel { Margin = new Thickness(18), Spacing = 16, Children = {
                        new TextBlock { Text = "Settings could not be verified. No archive can start. Original database files were retained.\n\n" + ex.Message,
                            TextWrapping = Avalonia.Media.TextWrapping.Wrap }, close } } };
                close.Click += (_, _) => error.Close();
                desktop.MainWindow = error;
                base.OnFrameworkInitializationCompleted();
                return;
            }
            var settings = new SettingsService(database);
            using var iconStream = AssetLoader.Open(new Uri("avares://DaVinciResolveWorkflowTool/Assets/Icons/WorkflowTool.ico"));
            var shell = new ViewModels.ShellViewModel(settings);
            shell.ProjectArchiver.BeginStartupCheck();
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
            if (database.RecoveryNotice != null || database.BackupWarning != null)
                window.Opened += async (_, _) =>
                {
                    var close = new Button { Content = "Close", HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Right };
                    var notice = new Window { Title = "Settings database", Width = 600, SizeToContent = SizeToContent.Height,
                        WindowStartupLocation = WindowStartupLocation.CenterOwner,
                        Content = new StackPanel { Margin = new Thickness(18), Spacing = 12, Children = {
                            new TextBlock { Text = string.Join("\n", new[] { database.RecoveryNotice, database.BackupWarning }.Where(message => message != null)),
                                TextWrapping = Avalonia.Media.TextWrapping.Wrap }, close } } };
                    close.Click += (_, _) => notice.Close();
                    await notice.ShowDialog(window);
                };
            desktop.MainWindow.Closing += (_, e) => { if (shell.ProjectArchiver.ArchiveRunning || shell.ProjectArchiver.ArchiveExporting) e.Cancel = true; };
            desktop.MainWindow.Closed += (_, _) => shell.ProjectArchiver.Dispose();
        }
        base.OnFrameworkInitializationCompleted();
    }
}
