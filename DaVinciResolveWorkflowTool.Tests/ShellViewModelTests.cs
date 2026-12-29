using DaVinciResolveWorkflowTool.ViewModels;

namespace DaVinciResolveWorkflowTool.Tests;

[TestClass]
public sealed class ShellViewModelTests
{
    [TestMethod]
    public void StartsOnProjectStarter()
    {
        var shell = new ShellViewModel();
        Assert.AreEqual(0, shell.SelectedIndex);
    }

    [TestMethod]
    public void SelectingPageNotifiesOnce()
    {
        var shell = new ShellViewModel();
        var notifications = new List<string?>();
        shell.PropertyChanged += (_, e) => notifications.Add(e.PropertyName);
        shell.SelectedIndex = 1;
        shell.SelectedIndex = 1;
        Assert.AreEqual(1, shell.SelectedIndex);
        CollectionAssert.AreEqual(new[] { nameof(ShellViewModel.SelectedIndex) }, notifications);
    }

    [TestMethod]
    public void RejectsInvalidPageIndex()
    {
        var shell = new ShellViewModel { SelectedIndex = 2 };
        shell.SelectedIndex = -1;
        shell.SelectedIndex = 3;
        Assert.AreEqual(2, shell.SelectedIndex);
    }
}
