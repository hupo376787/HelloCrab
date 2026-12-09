namespace HelloCrab.Core.ViewModels;

public partial class MainWindowViewModel
{
    public Task<long> GetImageCacheSizeAsync(CancellationToken cancellationToken = default)
        => _imageCache.GetDiskCacheSizeAsync(cancellationToken);
}
