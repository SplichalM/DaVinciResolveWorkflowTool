using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Threading;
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
        var project = new ProjectArchiverDataModel("Example", "1", ["/tmp/example"], 0, 0, 1, null);
        typeof(ProjectArchiverViewModel).GetProperty(nameof(model.Projects))!.SetValue(model, new[] { project });
        var view = new ProjectArchiverView { DataContext = model };
        var window = new Window { Content = view, Width = 1100, Height = 700 };
        window.Show();
        view.FindControl<ListBox>("Cards")!.SelectedIndex = 0;
        Dispatcher.UIThread.RunJobs();
        Assert.IsTrue(view.FindControl<ScrollViewer>("ArchiveSettingsPanel")!.IsVisible);
        Assert.IsFalse(view.FindControl<Button>("ArchiveAction")!.IsEnabled);
        model.ChangeProjectName = true;
        Dispatcher.UIThread.RunJobs();
        Assert.IsTrue(view.FindControl<TextBox>("ArchiveName")!.IsVisible);
        Assert.AreEqual("example", view.FindControl<TextBox>("ArchiveName")!.PlaceholderText);
        model.ToggleDetails(project);
        Dispatcher.UIThread.RunJobs();
        Assert.IsFalse(view.FindControl<ScrollViewer>("ArchiveSettingsPanel")!.IsVisible);
        window.Close();
        model.Dispose();
    }
}
