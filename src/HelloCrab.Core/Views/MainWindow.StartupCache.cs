using Avalonia.Interactivity;
using HelloCrab.Core.Services.Localization;
using HelloCrab.Core.ViewModels;

namespace HelloCrab.Core.Views;

public partial class MainWindow
{
    private const long StartupCacheWarningBytes = 5L * 1024 * 1024 * 1024;
    private bool _startupCacheChecked;
    private CancellationTokenSource? _startupCacheCheckCts;

    public async Task CheckImageCacheAtStartupAsync()
    {
        if (_startupCacheChecked || DataContext is not MainWindowViewModel viewModel)
            return;

        _startupCacheChecked = true;
        using var cancellation = new CancellationTokenSource();
        _startupCacheCheckCts = cancellation;
        try
        {
            var bytes = await viewModel.GetImageCacheSizeAsync(cancellation.Token);
            cancellation.Token.ThrowIfCancellationRequested();
            if (bytes <= StartupCacheWarningBytes)
                return;

            StartupCacheSizeText.Text = RuntimeLocalization.Format(
                "Dialog.Cache.Size",
                "图片缓存已占用 {0:0.00} GB，超过 5 GB，是否现在清理？",
                bytes / (1024d * 1024 * 1024));
            StartupCacheOverlay.IsVisible = true;
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        catch (Exception ex)
        {
            viewModel.AddRemoteLocalizedLog("Log.Cache.SizeCheckFailed", ex.Message);
        }
        finally
        {
            _startupCacheCheckCts = null;
        }
    }

    private void StartupCacheDismiss_Click(object? sender, RoutedEventArgs e)
        => StartupCacheOverlay.IsVisible = false;
}
