using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using HelloCrab.Core.ViewModels;

namespace HelloCrab.Core.Views;

public partial class MainWindow
{
    private FloatingLogoWindow? _floatingLogoWindow;
    private PixelPoint? _floatingLogoPosition;

    private void FloatingLogoButton_Click(object? sender, RoutedEventArgs e)
    {
        if (_floatingLogoWindow is { } existing)
        {
            existing.Close();
            return;
        }

        var floating = new FloatingLogoWindow(
            ShowMainFromFloatingLogo,
            () =>
            {
                ShowMainFromFloatingLogo();
                if (DataContext is MainWindowViewModel { IsHistoryVisible: false } vm)
                    vm.ToggleHistoryCommand.Execute(null);
            },
            () => (DataContext as MainWindowViewModel)?.ToggleThemeCommand.Execute(null),
            () =>
            {
                ShowMainFromFloatingLogo();
                StopCaptureButton_Click(null, new RoutedEventArgs());
            })
        {
            DataContext = DataContext
        };
        _floatingLogoWindow = floating;
        // Closed 时原生窗口已释放，Position 会回到 (0, 0)。必须在 Closing 中读取。
        floating.Closing += (_, _) =>
        {
            _floatingLogoPosition = floating.Position;
            (DataContext as MainWindowViewModel)?.RememberFloatingLogoPosition(floating.Position);
        };
        floating.Closed += (_, _) =>
        {
            _floatingLogoWindow = null;
        };
        floating.Opened += (_, _) =>
        {
            var savedPosition = _floatingLogoPosition
                ?? (DataContext as MainWindowViewModel)?.FloatingLogoPosition;
            var savedScreen = savedPosition is { } saved
                ? Screens.All.FirstOrDefault(candidate => candidate.WorkingArea.Contains(saved))
                : null;
            var screen = savedScreen ?? Screens.ScreenFromWindow(this) ?? Screens.Primary;
            if (screen is null)
                return;
            var area = screen.WorkingArea;
            var size = (int)Math.Ceiling(100 * screen.Scaling);
            var rightMargin = (int)Math.Round(50 * screen.Scaling);
            var bottomMargin = (int)Math.Round(100 * screen.Scaling);
            var desired = savedPosition ?? new PixelPoint(
                area.Right - size - rightMargin,
                area.Bottom - size - bottomMargin);
            floating.Position = new PixelPoint(
                Math.Clamp(desired.X, area.X, Math.Max(area.X, area.Right - size)),
                Math.Clamp(desired.Y, area.Y, Math.Max(area.Y, area.Bottom - size)));
        };
        // 独立显示，主窗口最小化或隐藏到托盘时仍保持在桌面上。
        floating.Show();
    }

    private void ShowMainFromFloatingLogo()
    {
        ShowInTaskbar = true;
        if (!IsVisible)
            Show();
        if (WindowState == WindowState.Minimized)
            WindowState = WindowState.Normal;
        Activate();
    }
}
