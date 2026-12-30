using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Avalonia.Media;
using Avalonia.Input;
using DaVinciResolveWorkflowTool.Features.ProjectArchiver.Models;
using DaVinciResolveWorkflowTool.ViewModels;
using DaVinciResolveWorkflowTool.Views;

namespace DaVinciResolveWorkflowTool.Tests;

[TestClass]
[DoNotParallelize]
public class ArchiveSettingsUiTests
{
    [TestMethod]
    public void SelectedCardDisplaysSettingsAndDisabledArchiveAction()
    {
        AppBuilder.Configure<DaVinciResolveWorkflowTool.App>()
            .UseHeadless(new AvaloniaHeadlessPlatformOptions()).SetupWithoutStarting();
        var model = new ProjectArchiverViewModel();
        var project = new ProjectArchiverDataModel("Example", "1", ["/tmp/example"], 0, 0, 1, null) { Shared = true };
        var archived = project with { IsArchived = true, Shared = false, ArchivedResolveName = "Archived Resolve name" };
        typeof(ProjectArchiverViewModel).GetProperty(nameof(model.Projects))!.SetValue(model, new[] { project, archived });
        var view = new ProjectArchiverView { DataContext = model };
        var window = new Window { Content = view, Width = 1100, Height = 700 };
        window.Show();
        Dispatcher.UIThread.RunJobs();
        var shared = view.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Text == "Shared");
        Color SharedColor() => ((ISolidColorBrush)shared.Foreground!).Color;
        Assert.AreEqual(Color.Parse("#A7A7AB"), SharedColor());
        var location = shared.TranslatePoint(new Point(2, 2), window)!.Value;
        window.MouseMove(location, RawInputModifiers.None);
        Dispatcher.UIThread.RunJobs();
        Assert.AreEqual(Color.Parse("#DF5140"), SharedColor());
        window.MouseMove(new Point(0, 0), RawInputModifiers.None);
        Dispatcher.UIThread.RunJobs();
        Assert.AreEqual(Color.Parse("#A7A7AB"), SharedColor());
        view.FindControl<ListBox>("Cards")!.SelectedIndex = 0;
        Dispatcher.UIThread.RunJobs();
        Assert.AreEqual(Color.Parse("#DF5140"), SharedColor());
        Assert.IsTrue(view.FindControl<ScrollViewer>("ArchiveSettingsPanel")!.IsVisible);
        Assert.IsFalse(view.FindControl<Button>("ArchiveAction")!.IsEnabled);
        Assert.IsTrue(view.FindControl<Border>("ArchiveDestinationPanel")!.IsEffectivelyVisible);
        view.FindControl<Button>("ChangeNameToggle")!.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        Dispatcher.UIThread.RunJobs();
        Assert.IsTrue(view.FindControl<TextBox>("ArchiveName")!.IsVisible);
        Assert.AreEqual("example", view.FindControl<TextBox>("ArchiveName")!.PlaceholderText);
        var planned = view.FindControl<TextBlock>("PlannedArchiveName")!;
        Assert.AreEqual("example", planned.Text);
        view.FindControl<TextBox>("ArchiveName")!.Text = "New project";
        Dispatcher.UIThread.RunJobs();
        Assert.AreEqual("New project", planned.Text);
        Assert.AreEqual(Avalonia.Media.TextWrapping.Wrap, planned.TextWrapping);
        Assert.AreEqual(Avalonia.Media.TextTrimming.None, planned.TextTrimming);
        var totalSize = view.FindControl<TextBlock>("ArchiveTotalSize")!;
        Assert.AreEqual(26d, totalSize.FontSize);
        Assert.AreSame(planned.Parent, totalSize.Parent!.Parent!.Parent);
        var mode = view.FindControl<Button>("ArchiveModeToggle")!;
        Assert.IsTrue(mode.IsEffectivelyVisible);
        Assert.AreEqual("Copy", mode.Content);
        mode.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        Dispatcher.UIThread.RunJobs();
        Assert.IsTrue(model.MoveArchive);
        Assert.AreEqual("Move", mode.Content);
        Assert.AreEqual(60d, mode.Width);
        mode.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        Dispatcher.UIThread.RunJobs();
        Assert.IsFalse(model.MoveArchive);
        Assert.AreEqual("Copy", mode.Content);
        view.FindControl<TextBox>("ArchiveName")!.Text = "A long project name that needs the full width of the panel";
        Dispatcher.UIThread.RunJobs();
        Assert.AreEqual("A long project name that needs the full width of the panel", planned.Text);
        var proxy = view.FindControl<Button>("ProxyToggle")!;
        proxy.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        Dispatcher.UIThread.RunJobs();
        Assert.IsTrue(model.IncludeProxy);
        Assert.IsTrue(proxy.Classes.Contains("active"));
        var info = view.FindControl<Button>("ProxyInfoButton")!;
        info.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        Dispatcher.UIThread.RunJobs();
        Assert.IsTrue(view.FindControl<TextBlock>("ProxyInfoText")!.IsVisible);
        Assert.IsTrue(info.Classes.Contains("active"));
        info.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        Dispatcher.UIThread.RunJobs();
        Assert.IsFalse(view.FindControl<TextBlock>("ProxyInfoText")!.IsVisible);
        model.ToggleDetails(project);
        Dispatcher.UIThread.RunJobs();
        Assert.IsFalse(view.FindControl<ScrollViewer>("ArchiveSettingsPanel")!.IsVisible);
        Assert.IsFalse(view.FindControl<Border>("ArchiveDestinationPanel")!.IsEffectivelyVisible);
        view.FindControl<ListBox>("Cards")!.SelectedIndex = 1;
        Dispatcher.UIThread.RunJobs();
        Assert.IsTrue(view.FindControl<ScrollViewer>("ArchiveSettingsPanel")!.IsEffectivelyVisible);
        Assert.IsFalse(view.FindControl<StackPanel>("OptionalMediaSettings")!.IsEffectivelyVisible);
        Assert.IsTrue(view.FindControl<Border>("ArchiveDestinationPanel")!.IsEffectivelyVisible);
        Assert.IsFalse(mode.IsEffectivelyVisible);
        Assert.AreEqual("Restore Project", view.FindControl<Button>("ArchiveAction")!.Content);
        Assert.IsFalse(view.FindControl<Button>("ArchiveAction")!.IsEnabled);
        window.Close();
        model.Dispose();
    }
}
