using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using HelloCrab.Core.Controls;

namespace HelloCrab.Core.Views;

public partial class FloatingLogoWindow : Window
{
    private readonly Action _showMain;
    private readonly Action _showHistory;
    private readonly Action _toggleTheme;
    private readonly Action _stopCapture;

    public FloatingLogoWindow() : this(() => { }, () => { }, () => { }, () => { })
    {
    }

    public FloatingLogoWindow(Action showMain, Action showHistory, Action toggleTheme, Action stopCapture)
    {
        InitializeComponent();
        _showMain = showMain;
        _showHistory = showHistory;
        _toggleTheme = toggleTheme;
        _stopCapture = stopCapture;
    }

    private void Logo_PointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
            return;

        e.Handled = true;
        CrabLogo.Rest();
        if (e.ClickCount >= 2)
            _showMain();
        else
            BeginMoveDrag(e);
    }

    private void Logo_PointerEntered(object? sender, PointerEventArgs e)
    {
        if (CrabLogo.AutoAnimate)
            CrabLogo.Play(CrabMotion.Pinch);
    }

    private void Actions_Opened(object? sender, RoutedEventArgs e) => CrabLogo.Rest();
    private void Pinch_Click(object? sender, RoutedEventArgs e) => CrabLogo.Play(CrabMotion.Pinch);
    private void Spin_Click(object? sender, RoutedEventArgs e) => CrabLogo.Play(CrabMotion.Spin);
    private void Jump_Click(object? sender, RoutedEventArgs e) => CrabLogo.Play(CrabMotion.Jump);
    private void AutoAnimate_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is MenuItem item)
            CrabLogo.AutoAnimate = item.IsChecked;
    }

    private void ShowMain_Click(object? sender, RoutedEventArgs e) => _showMain();
    private void ShowHistory_Click(object? sender, RoutedEventArgs e) => _showHistory();
    private void Theme_Click(object? sender, RoutedEventArgs e) => _toggleTheme();
    private void Stop_Click(object? sender, RoutedEventArgs e) => _stopCapture();
    private void Hide_Click(object? sender, RoutedEventArgs e) => Close();
}
