using Avalonia.Controls;
using Avalonia.Interactivity;
using OscarWatch.ViewModels;

namespace OscarWatch.Views;

public partial class RfScopeWindow : Window
{
    private const int MinSavedWidth = 520;
    private const int MinSavedHeight = 320;

    public RfScopeWindow()
    {
        InitializeComponent();
        Opened += OnOpened;
        Closed += OnClosed;
        ScopeControl.FrequencyClicked += (_, hz) => (DataContext as RfScopeViewModel)?.HandleFrequencyClicked(hz);
        ScopeControl.FrequencyNudged += (_, deltaHz) => (DataContext as RfScopeViewModel)?.HandleFrequencyNudged(deltaHz);
    }

    private void OnOpened(object? sender, EventArgs e)
    {
        if (DataContext is not RfScopeViewModel vm)
            return;

        var s = vm.ScopeSettings;
        DetachedWindowBounds.Apply(
            this,
            s.WindowWidth,
            s.WindowHeight,
            s.WindowX,
            s.WindowY,
            MinSavedWidth,
            MinSavedHeight);
        vm.OnWindowOpened();
    }

    private void OnClosed(object? sender, EventArgs e)
    {
        if (DataContext is not RfScopeViewModel vm)
            return;

        DetachedWindowBounds.Capture(
            this,
            out var width,
            out var height,
            out var x,
            out var y,
            MinSavedWidth,
            MinSavedHeight);
        vm.PersistWindowBounds(width, height, x, y);
        vm.OnWindowClosed();
    }

    private void OnClearClick(object? sender, RoutedEventArgs e) =>
        ScopeControl.ClearHistory();
}
