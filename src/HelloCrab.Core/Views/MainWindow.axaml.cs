using System.Collections.ObjectModel;
using System.Collections.Specialized;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Avalonia.VisualTree;
using HelloCrab.Core.Models;
using HelloCrab.Core.Services.Localization;
using HelloCrab.Core.ViewModels;

namespace HelloCrab.Core.Views;

public partial class MainWindow : Window
{
    private const double SettingsSidebarBreakpoint = 500;

    private DownloadHistoryItem? _draggedHistoryItem;
    private DownloadHistoryItem? _pendingHistoryDeleteItem;
    private DownloadHistoryItem? _pendingHistoryRenameItem;
    private bool _isRenamingHistoryAuthor;
    private Point _dragStartPoint;
    private bool _isHistoryDragging;
    private Border? _dragGhost;
    private IPointer? _historyDragPointer;
    private ObservableCollection<string>? _subscribedLogs;
    private bool _allowClose;

    public event EventHandler? MinimizeToTrayRequested;

    public MainWindow()
    {
        InitializeComponent();
        Closing += MainWindow_Closing;
        Closed += OnClosed;
        Opened += (_, _) =>
        {
            UpdateWindowFrame();
            UpdateSettingsSidebarVisibility(Bounds.Width);
        };
        SizeChanged += MainWindow_SizeChanged;
        PropertyChanged += MainWindow_PropertyChanged;
        DataContextChanged += MainWindow_DataContextChanged;
        InitializeHistoryGrid();
        Deactivated += (_, _) => EndHistoryDrag(saveOrder: true);

        // 标题栏中的图标、文字和空白处都应能拖动；右侧按钮保留自身点击行为。
        TitleBar.AddHandler(
            PointerPressedEvent,
            TitleBar_PointerPressed,
            RoutingStrategies.Tunnel,
            handledEventsToo: true);

        // ListBox/ScrollViewer 可能把 PointerMoved 标记为已处理，使用 handledEventsToo
        // 确保历史拖动在整个窗口范围内都能持续收到移动和释放事件。
        AddHandler(
            PointerMovedEvent,
            Window_PointerMoved,
            RoutingStrategies.Tunnel,
            handledEventsToo: true);
        AddHandler(
            PointerReleasedEvent,
            Window_PointerReleased,
            RoutingStrategies.Tunnel,
            handledEventsToo: true);
    }


    private void MainWindow_DataContextChanged(object? sender, EventArgs e)
    {
        BindDiskSpacePrompt();
        if (_subscribedLogs is not null)
            _subscribedLogs.CollectionChanged -= Logs_CollectionChanged;

        _subscribedLogs = (DataContext as MainWindowViewModel)?.Logs;
        if (_subscribedLogs is not null)
        {
            _subscribedLogs.CollectionChanged += Logs_CollectionChanged;
            ScrollLogToTop();
        }
    }

    private void Logs_CollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (e.Action is not (NotifyCollectionChangedAction.Add or NotifyCollectionChangedAction.Reset))
            return;

        // 新项目插入集合头部后，ScrollViewer 默认会尝试保留原锚点，
        // 因而 Offset 会随着日志累积逐渐向下。这里在布局前后各归零一次。
        Dispatcher.UIThread.Post(ScrollLogToTop, DispatcherPriority.Render);
        Dispatcher.UIThread.Post(ScrollLogToTop, DispatcherPriority.Background);
    }

    private void ScrollLogToTop()
    {
        if (_subscribedLogs is null || _subscribedLogs.Count == 0)
            return;

        var offset = LogScrollViewer.Offset;
        if (offset.Y != 0)
            LogScrollViewer.Offset = new Vector(offset.X, 0);
    }


    private void MainWindow_PropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property == WindowStateProperty)
            UpdateWindowFrame();
    }

    private void UpdateWindowFrame()
    {
        var isMaximized = WindowState == WindowState.Maximized;
        WindowFrame.Margin = isMaximized ? new Thickness(0) : new Thickness(1);
        WindowFrame.CornerRadius = isMaximized ? new CornerRadius(0) : new CornerRadius(8);
        WindowFrame.BorderThickness = isMaximized ? new Thickness(0) : new Thickness(1);
        ResizeHandles.IsVisible = !isMaximized && CanResize;
    }

    private void MainWindow_SizeChanged(object? sender, SizeChangedEventArgs e)
        => UpdateSettingsSidebarVisibility(e.NewSize.Width);

    private void UpdateSettingsSidebarVisibility(double windowWidth)
    {
        if (windowWidth <= 0)
            return;

        var showSidebar = windowWidth >= SettingsSidebarBreakpoint;
        SettingsSidebar.IsVisible = showSidebar;
        MainWorkspace.ColumnDefinitions[0].Width = new GridLength(showSidebar ? 430 : 0);
        MainWorkspace.ColumnSpacing = showSidebar ? 16 : 0;
    }

    private void ResizeHandle_PointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (WindowState != WindowState.Normal
            || !CanResize
            || sender is not Control { Tag: string edgeName })
        {
            return;
        }

        var point = e.GetCurrentPoint(this);
        if (!point.Properties.IsLeftButtonPressed)
            return;

        var edge = edgeName switch
        {
            "NorthWest" => WindowEdge.NorthWest,
            "North" => WindowEdge.North,
            "NorthEast" => WindowEdge.NorthEast,
            "West" => WindowEdge.West,
            "East" => WindowEdge.East,
            "SouthWest" => WindowEdge.SouthWest,
            "South" => WindowEdge.South,
            "SouthEast" => WindowEdge.SouthEast,
            _ => (WindowEdge?)null
        };

        if (edge.HasValue)
        {
            BeginResizeDrag(edge.Value, e);
            e.Handled = true;
        }
    }

    private async void SelectFolder_Click(object? sender, RoutedEventArgs e)
    {
        var folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = LocalizationService.Current?.Get("Download.SelectFolderDialog", "选择下载目录") ?? "选择下载目录",
            AllowMultiple = false
        });

        if (folders.Count > 0 && DataContext is MainWindowViewModel viewModel)
            viewModel.DownloadRoot = folders[0].Path.LocalPath;
    }

    private void TitleBar_PointerPressed(object? sender, PointerPressedEventArgs e)
    {
        for (var visual = e.Source as Visual;
             visual is not null && !ReferenceEquals(visual, TitleBar);
             visual = visual.GetVisualParent())
        {
            if (visual is Button)
                return;
        }

        var point = e.GetCurrentPoint(this);
        if (!point.Properties.IsLeftButtonPressed)
            return;

        // BeginMoveDrag 之前先处理双击，否则第二次按下会继续进入拖动，
        // 自定义标题栏就无法像系统标题栏一样最大化/还原。
        if (e.ClickCount >= 2)
        {
            ToggleMaximizeRestore();
            e.Handled = true;
            return;
        }

        BeginMoveDrag(e);
        e.Handled = true;
    }

    private void MinimizeButton_Click(object? sender, RoutedEventArgs e)
        => WindowState = WindowState.Minimized;

    private void MaximizeButton_Click(object? sender, RoutedEventArgs e)
        => ToggleMaximizeRestore();

    private void ToggleMaximizeRestore()
    {
        WindowState = WindowState == WindowState.Maximized
            ? WindowState.Normal
            : WindowState.Maximized;
        UpdateWindowFrame();
    }

    private void CloseButton_Click(object? sender, RoutedEventArgs e)
        => ShowCloseConfirmation();

    private void MainWindow_Closing(object? sender, WindowClosingEventArgs e)
    {
        if (_allowClose)
            return;

        e.Cancel = true;
        ShowCloseConfirmation();
    }

    private void ShowCloseConfirmation()
    {
        StopCaptureConfirmOverlay.IsVisible = false;
        CloseConfirmOverlay.IsVisible = true;
    }

    /// <summary>
    /// 供桌面托盘“退出程序”复用主窗口原有的退出确认逻辑。
    /// </summary>
    public void RequestCloseConfirmation()
        => ShowCloseConfirmation();

    private void StopCaptureButton_Click(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not MainWindowViewModel viewModel
            || !viewModel.StopCaptureCommand.CanExecute(null))
        {
            return;
        }

        CloseConfirmOverlay.IsVisible = false;
        StopCaptureConfirmOverlay.IsVisible = true;
    }

    private void StopCaptureCancelButton_Click(object? sender, RoutedEventArgs e)
    {
        StopCaptureConfirmOverlay.IsVisible = false;
    }

    private void StopCaptureConfirmButton_Click(object? sender, RoutedEventArgs e)
    {
        StopCaptureConfirmOverlay.IsVisible = false;

        if (DataContext is MainWindowViewModel viewModel
            && viewModel.StopCaptureCommand.CanExecute(null))
        {
            viewModel.StopCaptureCommand.Execute(null);
        }
    }

    private void CloseCancelButton_Click(object? sender, RoutedEventArgs e)
    {
        CloseConfirmOverlay.IsVisible = false;
    }

    private void CloseMinimizeToTrayButton_Click(object? sender, RoutedEventArgs e)
    {
        CloseConfirmOverlay.IsVisible = false;

        if (MinimizeToTrayRequested is { } handler)
        {
            handler(this, EventArgs.Empty);
            return;
        }

        // 非桌面宿主或托盘功能不可用时，避免窗口直接消失，退化为普通最小化。
        WindowState = WindowState.Minimized;
    }

    private void CloseConfirmButton_Click(object? sender, RoutedEventArgs e)
    {
        _allowClose = true;
        CloseConfirmOverlay.IsVisible = false;
        Close();
    }

    private void HistoryItem_PointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (sender is not Control { DataContext: DownloadHistoryItem item })
            return;

        var point = e.GetCurrentPoint(this);
        if (!point.Properties.IsLeftButtonPressed)
            return;

        _draggedHistoryItem = item;
        _dragStartPoint = e.GetPosition(this);
        _isHistoryDragging = false;
        _historyDragPointer = e.Pointer;

        // 捕获到窗口后，即使指针离开原列表项，仍能持续拖动和在释放时保存顺序。
        e.Pointer.Capture(this);
        e.Handled = true;
    }

    private void MoveDraggedHistoryItem(Point pointerInHistoryList)
    {
        if (_draggedHistoryItem is null
            || DataContext is not MainWindowViewModel viewModel
            || viewModel.FilteredDownloadHistory.Count < 2)
        {
            return;
        }

        var targetIndex = -1;
        var realizedContainers = HistoryList.GetRealizedContainers();
        if (_isHistoryGridExpanded)
        {
            var nearestDistance = double.MaxValue;
            foreach (var container in realizedContainers)
            {
                var topLeft = container.TranslatePoint(default, HistoryList);
                if (topLeft is null)
                    continue;

                var deltaX = pointerInHistoryList.X - topLeft.Value.X - container.Bounds.Width / 2d;
                var deltaY = pointerInHistoryList.Y - topLeft.Value.Y - container.Bounds.Height / 2d;
                var distance = deltaX * deltaX + deltaY * deltaY;
                if (distance >= nearestDistance)
                    continue;

                nearestDistance = distance;
                targetIndex = HistoryList.IndexFromContainer(container);
            }

            if (targetIndex >= 0)
                viewModel.MoveHistoryItemPreview(_draggedHistoryItem, targetIndex);
            return;
        }

        foreach (var container in realizedContainers)
        {
            var topLeft = container.TranslatePoint(default, HistoryList);
            if (topLeft is null)
                continue;

            var centerY = topLeft.Value.Y + container.Bounds.Height / 2d;
            if (pointerInHistoryList.Y <= centerY)
            {
                targetIndex = HistoryList.IndexFromContainer(container);
                break;
            }
        }

        // 指针位于最后一个已实现项目下方时，移动到列表末尾。
        if (targetIndex < 0)
            targetIndex = viewModel.FilteredDownloadHistory.Count - 1;

        viewModel.MoveHistoryItemPreview(_draggedHistoryItem, targetIndex);
    }

    private void Window_PointerMoved(object? sender, PointerEventArgs e)
    {
        if (_draggedHistoryItem is null)
            return;

        var currentPoint = e.GetCurrentPoint(this);
        if (!currentPoint.Properties.IsLeftButtonPressed)
        {
            EndHistoryDrag(saveOrder: _isHistoryDragging);
            return;
        }

        var position = e.GetPosition(this);
        if (!_isHistoryDragging)
        {
            var delta = position - _dragStartPoint;
            if (Math.Abs(delta.X) < 8 && Math.Abs(delta.Y) < 8)
                return;

            _isHistoryDragging = true;
            _dragGhost = CreateDragGhost(_draggedHistoryItem);
            DragOverlay.Children.Add(_dragGhost);
        }

        if (_dragGhost is not null)
        {
            var overlayPosition = e.GetPosition(DragOverlay);
            Canvas.SetLeft(_dragGhost, overlayPosition.X + 18);
            Canvas.SetTop(_dragGhost, overlayPosition.Y + 18);
        }

        MoveDraggedHistoryItem(e.GetPosition(HistoryList));
        e.Handled = true;
    }

    private void Window_PointerReleased(object? sender, PointerReleasedEventArgs e)
        => EndHistoryDrag(saveOrder: _isHistoryDragging);

    private void EndHistoryDrag(bool saveOrder)
    {
        var wasDragging = _isHistoryDragging;

        if (_dragGhost is not null)
            DragOverlay.Children.Remove(_dragGhost);

        _historyDragPointer?.Capture(null);

        _dragGhost = null;
        _draggedHistoryItem = null;
        _historyDragPointer = null;
        _isHistoryDragging = false;

        // 普通失焦不再保存历史顺序；只有真实发生过拖动才持久化。
        if (saveOrder && wasDragging && DataContext is MainWindowViewModel viewModel)
            _ = viewModel.PersistHistoryOrderAsync();
    }

    private static Border CreateDragGhost(DownloadHistoryItem item)
    {
        var avatarFallback = new TextBlock
        {
            Text = LocalizationService.Current?.Get("History.AvatarFallback", "人") ?? "人",
            FontSize = 18,
            FontWeight = FontWeight.Bold,
            Foreground = new SolidColorBrush(Color.Parse("#7C3AED")),
            HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Center,
            VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center
        };

        var avatar = new Image
        {
            Source = item.AvatarImage,
            Width = 46,
            Height = 46,
            Stretch = Stretch.UniformToFill
        };

        var avatarGrid = new Grid();
        avatarGrid.Children.Add(avatarFallback);
        avatarGrid.Children.Add(avatar);

        var avatarBorder = new Border
        {
            Width = 48,
            Height = 48,
            CornerRadius = new CornerRadius(16),
            ClipToBounds = true,
            Background = new SolidColorBrush(Color.Parse("#22FFFFFF")),
            Child = avatarGrid
        };

        var texts = new StackPanel
        {
            Spacing = 2,
            VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center,
            Children =
            {
                new TextBlock
                {
                    Text = item.UserName,
                    FontSize = 14,
                    FontWeight = FontWeight.SemiBold,
                    Foreground = Brushes.White,
                    MaxWidth = 220,
                    TextTrimming = TextTrimming.CharacterEllipsis
                },
                new TextBlock
                {
                    Text = item.UidText,
                    FontSize = 11,
                    Foreground = new SolidColorBrush(Color.Parse("#DFFFFFFF")),
                    MaxWidth = 220,
                    TextTrimming = TextTrimming.CharacterEllipsis
                }
            }
        };

        var content = new Grid
        {
            ColumnSpacing = 10
        };
        content.ColumnDefinitions.Add(new ColumnDefinition
        {
            Width = new GridLength(48)
        });
        content.ColumnDefinitions.Add(new ColumnDefinition
        {
            Width = new GridLength(1, GridUnitType.Star)
        });
        content.Children.Add(avatarBorder);
        Grid.SetColumn(texts, 1);
        content.Children.Add(texts);

        return new Border
        {
            Width = 310,
            Padding = new Thickness(11),
            CornerRadius = new CornerRadius(9),
            Background = new SolidColorBrush(Color.Parse("#E6242A40")),
            BorderBrush = new SolidColorBrush(Color.Parse("#66FFFFFF")),
            BorderThickness = new Thickness(1),
            Opacity = 0.94,
            Child = content
        };
    }

    private async void HistoryOpenHome_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is MenuItem { Tag: DownloadHistoryItem item }
            && DataContext is MainWindowViewModel viewModel)
        {
            await viewModel.OpenHistoryHomeAsync(item);
        }
    }

    private async void HistoryCopyAuthorUrl_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is not MenuItem { Tag: DownloadHistoryItem item }
            || DataContext is not MainWindowViewModel viewModel)
        {
            return;
        }

        var authorUrl = item.OriginalUrl?.Trim();
        if (string.IsNullOrWhiteSpace(authorUrl))
        {
            viewModel.AddRemoteLocalizedLog("Log.History.CopyUrlMissing", item.UserName);
            return;
        }

        try
        {
            var clipboard = TopLevel.GetTopLevel(this)?.Clipboard
                            ?? throw new InvalidOperationException(
                                LocalizationService.Current?.Get(
                                    "Error.ClipboardUnavailable",
                                    "系统剪贴板不可用。")
                                ?? "系统剪贴板不可用。");
            await clipboard.SetTextAsync(authorUrl);
            viewModel.AddRemoteLocalizedLog("Log.History.UrlCopied", item.UserName);
        }
        catch (Exception ex)
        {
            viewModel.AddRemoteLocalizedLog("Log.History.CopyUrlFailed", ex.Message);
        }
    }

    private void HistoryOpenFolder_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is MenuItem { Tag: DownloadHistoryItem item }
            && DataContext is MainWindowViewModel viewModel)
        {
            viewModel.OpenHistoryFolder(item);
        }
    }

    private void HistoryRename_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is not MenuItem { Tag: DownloadHistoryItem item })
            return;

        EndHistoryDrag(saveOrder: false);
        _pendingHistoryRenameItem = item;
        HistoryRenameAuthorText.Text =
            LocalizationService.Current?.Format("Dialog.Rename.Author", item.UserName, item.UserId)
            ?? $"当前作者：{item.UserName}（UID：{item.UserId}）";
        HistoryRenameTextBox.Text = item.UserName;
        HistoryRenameErrorText.Text = string.Empty;
        HistoryRenameErrorText.IsVisible = false;
        HistoryRenameConfirmButton.IsEnabled = true;
        HistoryRenameOverlay.IsVisible = true;

        Dispatcher.UIThread.Post(
            () =>
            {
                HistoryRenameTextBox.Focus();
                HistoryRenameTextBox.SelectAll();
            },
            DispatcherPriority.Input);
    }

    private void HistoryRenameCancelButton_Click(object? sender, RoutedEventArgs e)
        => CloseHistoryRenameOverlay();

    private async void HistoryRenameConfirmButton_Click(object? sender, RoutedEventArgs e)
        => await CompleteHistoryRenameAsync();

    private async void HistoryRenameTextBox_KeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            CloseHistoryRenameOverlay();
            e.Handled = true;
            return;
        }

        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            await CompleteHistoryRenameAsync();
        }
    }

    private async Task CompleteHistoryRenameAsync()
    {
        if (_isRenamingHistoryAuthor
            || _pendingHistoryRenameItem is not { } item
            || DataContext is not MainWindowViewModel viewModel)
        {
            return;
        }

        var newName = HistoryRenameTextBox.Text?.Trim() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(newName))
        {
            HistoryRenameErrorText.Text =
                LocalizationService.Current?.Get("Dialog.Rename.Empty", "作者名称不能为空。")
                ?? "作者名称不能为空。";
            HistoryRenameErrorText.IsVisible = true;
            HistoryRenameTextBox.Focus();
            return;
        }

        _isRenamingHistoryAuthor = true;
        HistoryRenameConfirmButton.IsEnabled = false;
        HistoryRenameErrorText.IsVisible = false;
        try
        {
            var error = await viewModel.RenameHistoryAuthorAsync(item, newName);
            if (string.IsNullOrWhiteSpace(error))
            {
                _isRenamingHistoryAuthor = false;
                CloseHistoryRenameOverlay();
                return;
            }

            HistoryRenameErrorText.Text = error;
            HistoryRenameErrorText.IsVisible = true;
            HistoryRenameTextBox.Focus();
            HistoryRenameTextBox.SelectAll();
        }
        finally
        {
            _isRenamingHistoryAuthor = false;
            HistoryRenameConfirmButton.IsEnabled = true;
        }
    }

    private void CloseHistoryRenameOverlay()
    {
        if (_isRenamingHistoryAuthor)
            return;

        HistoryRenameOverlay.IsVisible = false;
        HistoryRenameErrorText.Text = string.Empty;
        HistoryRenameErrorText.IsVisible = false;
        _pendingHistoryRenameItem = null;
    }

    private async void HistoryRecollect_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is MenuItem { Tag: DownloadHistoryItem item }
            && DataContext is MainWindowViewModel viewModel)
        {
            await viewModel.RecollectHistoryAsync(item);
        }
    }

    private async void HistoryMoveToTop_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is MenuItem { Tag: DownloadHistoryItem item }
            && DataContext is MainWindowViewModel viewModel)
        {
            await viewModel.MoveHistoryItemToBoundaryAsync(item, moveToTop: true);
        }
    }

    private async void HistoryMoveToBottom_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is MenuItem { Tag: DownloadHistoryItem item }
            && DataContext is MainWindowViewModel viewModel)
        {
            await viewModel.MoveHistoryItemToBoundaryAsync(item, moveToTop: false);
        }
    }

    private void HistoryRemove_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is not MenuItem { Tag: DownloadHistoryItem item }
            || DataContext is not MainWindowViewModel viewModel)
        {
            return;
        }

        EndHistoryDrag(saveOrder: false);
        _pendingHistoryDeleteItem = item;
        HistoryDeleteAuthorText.Text = LocalizationService.Current?.Format("Dialog.Delete.Author", item.UserName, item.UserId)
                                      ?? $"作者：{item.UserName}（UID：{item.UserId}）";

        try
        {
            HistoryDeletePathText.Text = LocalizationService.Current?.Format("Dialog.Delete.Path", viewModel.GetHistoryFolderPath(item))
                                         ?? $"磁盘目录：{viewModel.GetHistoryFolderPath(item)}";
        }
        catch (Exception ex)
        {
            HistoryDeletePathText.Text = LocalizationService.Current?.Format("Dialog.Delete.PathError", ex.Message)
                                         ?? $"磁盘目录解析失败：{ex.Message}";
        }

        HistoryDeleteOverlay.IsVisible = true;
    }

    private void HistoryDeleteCancelButton_Click(object? sender, RoutedEventArgs e)
        => CloseHistoryDeleteOverlay();

    private async void HistoryDeleteHistoryOnlyButton_Click(object? sender, RoutedEventArgs e)
        => await CompleteHistoryDeleteAsync(deleteDiskFiles: false);

    private async void HistoryDeleteFilesButton_Click(object? sender, RoutedEventArgs e)
        => await CompleteHistoryDeleteAsync(deleteDiskFiles: true);

    private async Task CompleteHistoryDeleteAsync(bool deleteDiskFiles)
    {
        var item = _pendingHistoryDeleteItem;
        CloseHistoryDeleteOverlay();

        if (item is not null && DataContext is MainWindowViewModel viewModel)
            await viewModel.RemoveHistoryAsync(item, deleteDiskFiles);
    }

    private void CloseHistoryDeleteOverlay()
    {
        HistoryDeleteOverlay.IsVisible = false;
        _pendingHistoryDeleteItem = null;
    }

    private async void OnClosed(object? sender, EventArgs e)
    {
        _startupCacheCheckCts?.Cancel();
        _floatingLogoWindow?.Close();
        UnbindDiskSpacePrompt();
        CancelDiskSpacePrompt();
        if (_subscribedLogs is not null)
            _subscribedLogs.CollectionChanged -= Logs_CollectionChanged;

        EndHistoryDrag(saveOrder: false);

        if (DataContext is MainWindowViewModel viewModel)
            await viewModel.DisposeAsync();
    }
}
