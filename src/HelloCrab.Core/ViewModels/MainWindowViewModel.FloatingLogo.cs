using Avalonia;

namespace HelloCrab.Core.ViewModels;

public partial class MainWindowViewModel
{
    public PixelPoint? FloatingLogoPosition { get; private set; }

    public void RememberFloatingLogoPosition(PixelPoint position)
    {
        if (FloatingLogoPosition == position)
            return;

        FloatingLogoPosition = position;
        QueueSettingsSave();
    }
}
