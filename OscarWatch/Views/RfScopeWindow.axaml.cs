using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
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
        Deactivated += (_, _) => (DataContext as RfScopeViewModel)?.StopMomentaryPtt();
        AddHandler(KeyDownEvent, OnWindowKeyDown, RoutingStrategies.Tunnel);
        AddHandler(KeyUpEvent, OnWindowKeyUp, RoutingStrategies.Tunnel);
        ScopeControl.FrequencyClicked += (_, hz) => (DataContext as RfScopeViewModel)?.HandleFrequencyClicked(hz);
        ScopeControl.FrequencyNudged += (_, deltaHz) => (DataContext as RfScopeViewModel)?.HandleFrequencyNudged(deltaHz);
    }

    private void OnWindowKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Space || e.KeyModifiers != KeyModifiers.None)
            return;

        if (DataContext is not RfScopeViewModel vm || !vm.IsTxPttAvailable)
            return;

        if (IsSpacebarOwnedByFocusedControl(e.Source ?? FocusManager?.GetFocusedElement()))
            return;

        vm.StartMomentaryPtt();
        e.Handled = true;
    }

    private void OnWindowKeyUp(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Space)
            return;

        if (DataContext is RfScopeViewModel vm)
            vm.StopMomentaryPtt();
    }

    private bool IsSpacebarOwnedByFocusedControl(object? source)
    {
        if (source is null || ReferenceEquals(source, PttButton))
            return false;

        return source is TextBox
            or ComboBox
            or ComboBoxItem
            or CheckBox
            or ToggleButton
            or NumericUpDown
            or Button;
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
