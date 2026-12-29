using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;

namespace DaVinciResolveWorkflowTool.Views;

public partial class MainView : UserControl
{
    public MainView() { InitializeComponent(); }

    private Border? movingIndicator;

    private void NavigationTemplateApplied(object? sender, TemplateAppliedEventArgs e)
    {
        if (sender is not TabControl tabs)
            return;
        movingIndicator = e.NameScope.Find("MovingIndicator") as Border;
        UpdateNavigationIndicator(tabs);
    }

    private void NavigationSelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        // ComboBox selections also bubble; only workspace changes move the line.
        if (sender is TabControl tabs && object.ReferenceEquals(e.Source, tabs))
            UpdateNavigationIndicator(tabs);
    }

    private void UpdateNavigationIndicator(TabControl tabs)
    {
        if (movingIndicator is null || tabs.SelectedIndex < 0)
            return;

        // Every workspace header is 155 logical pixels wide with 3 px side margins.
        double tabWidth = 155;
        double leftMargin = 3;
        double rightMargin = 3;
        if (tabs.Items.Count > 0 && tabs.Items[0] is TabItem firstTab &&
            !double.IsNaN(firstTab.Width))
        {
            tabWidth = firstTab.Width;
            leftMargin = firstTab.Margin.Left;
            rightMargin = firstTab.Margin.Right;
        }
        movingIndicator.Width = tabWidth;
        movingIndicator.Margin = new Thickness(
            leftMargin + tabs.SelectedIndex * (tabWidth + leftMargin + rightMargin), 0, 0, 0);
    }

    private Window? HostWindow => TopLevel.GetTopLevel(this) as Window;

    private void TitleBarPressed(object? sender, PointerPressedEventArgs e)
    {
        if (HostWindow is not { } window || !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
            return;
        if (e.ClickCount == 2)
        {
            ToggleMaximized(window);
            e.Handled = true;
        }
        else
        {
            window.BeginMoveDrag(e);
        }
    }

    private void ResizeEdgePressed(object? sender, PointerPressedEventArgs e)
    {
        if (HostWindow is not { WindowState: WindowState.Normal } window ||
            sender is not Border { Tag: string edgeName } ||
            !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed ||
            !System.Enum.TryParse<WindowEdge>(edgeName, out var edge))
            return;

        window.BeginResizeDrag(edge, e);
        e.Handled = true;
    }

    private static void ToggleMaximized(Window window) =>
        window.WindowState = window.WindowState == WindowState.Maximized
            ? WindowState.Normal
            : WindowState.Maximized;

    private void MinimizeClicked(object? sender, RoutedEventArgs e)
    {
        if (HostWindow is { } window) window.WindowState = WindowState.Minimized;
    }

    private void MaximizeClicked(object? sender, RoutedEventArgs e)
    {
        if (HostWindow is { } window) ToggleMaximized(window);
    }

    private void CloseClicked(object? sender, RoutedEventArgs e) => HostWindow?.Close();
}
