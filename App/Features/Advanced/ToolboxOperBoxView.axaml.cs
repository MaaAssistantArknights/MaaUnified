using System.ComponentModel;
using System.IO;
using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Avalonia.VisualTree;
using MAAUnified.App.Controls;
using MAAUnified.App.ViewModels.Toolbox;
using MAAUnified.Application.Models;

namespace MAAUnified.App.Features.Advanced;

public partial class ToolboxOperBoxView : UserControl
{
    // 指针从按钮移入 Popup（独立窗口）要跨一层窗口，留一点宽限时间，避免刚移开就收起下拉
    private const int ExportPopupCloseDelayMs = 180;

    private readonly AppSlidingSegmentController _modeSlider;
    private readonly DispatcherTimer _exportPopupCloseTimer;
    private ToolboxPageViewModel? _subscribedViewModel;
    private Window? _hostWindow;
    private bool _attachedToVisualTree;

    public ToolboxOperBoxView()
    {
        InitializeComponent();
        _modeSlider = new AppSlidingSegmentController(
            OperBoxModeTrack,
            OperBoxModeSelectionSlider,
            () => VM?.IsOperBoxHaveSelected == true ? OperBoxHaveButton : OperBoxNotHaveButton);
        _exportPopupCloseTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(ExportPopupCloseDelayMs) };
        _exportPopupCloseTimer.Tick += OnExportPopupCloseTimerTick;
        AttachedToVisualTree += OnAttachedToVisualTree;
        DetachedFromVisualTree += OnDetachedFromVisualTree;
        DataContextChanged += OnDataContextChanged;
        OperBoxModeTrack.SizeChanged += OnModeSliderLayoutMetricChanged;
        OperBoxNotHaveButton.SizeChanged += OnModeSliderLayoutMetricChanged;
        OperBoxHaveButton.SizeChanged += OnModeSliderLayoutMetricChanged;
    }

    private ToolboxPageViewModel? VM => DataContext as ToolboxPageViewModel;

    private void OnSelectOperBoxNotHaveClick(object? sender, RoutedEventArgs e)
    {
        if (VM is not null)
        {
            VM.OperBoxSelectedIndex = 0;
            _modeSlider.QueueSync(animate: true);
        }
    }

    private void OnSelectOperBoxHaveClick(object? sender, RoutedEventArgs e)
    {
        if (VM is not null)
        {
            VM.OperBoxSelectedIndex = 1;
            _modeSlider.QueueSync(animate: true);
        }
    }

    private void OnAttachedToVisualTree(object? sender, VisualTreeAttachmentEventArgs e)
    {
        _attachedToVisualTree = true;
        AttachViewModel(VM);
        DetachHostWindow();
        if (TopLevel.GetTopLevel(this) is Window window)
        {
            _hostWindow = window;
            window.Deactivated += OnHostWindowDeactivated;
        }

        _modeSlider.QueueSync();
    }

    private void OnDetachedFromVisualTree(object? sender, VisualTreeAttachmentEventArgs e)
    {
        _attachedToVisualTree = false;
        AttachViewModel(null);
        DetachHostWindow();
        CloseOperBoxExportPopup();
        _modeSlider.Hide();
    }

    private void OnHostWindowDeactivated(object? sender, EventArgs e)
    {
        // 悬停下拉是非 light dismiss 弹层，窗口失焦（切到别的应用）时不会自动收起，手动兜住
        CloseOperBoxExportPopup();
    }

    private void DetachHostWindow()
    {
        if (_hostWindow is null)
        {
            return;
        }

        _hostWindow.Deactivated -= OnHostWindowDeactivated;
        _hostWindow = null;
    }

    private void OnDataContextChanged(object? sender, EventArgs e)
    {
        AttachViewModel(_attachedToVisualTree ? VM : null);
        CloseOperBoxExportPopup();
        _modeSlider.QueueSync();
    }

    private void OnModeSliderLayoutMetricChanged(object? sender, SizeChangedEventArgs e)
    {
        _modeSlider.QueueSync(resetMetrics: false);
    }

    private void AttachViewModel(ToolboxPageViewModel? viewModel)
    {
        if (ReferenceEquals(_subscribedViewModel, viewModel))
        {
            return;
        }

        if (_subscribedViewModel is not null)
        {
            _subscribedViewModel.PropertyChanged -= OnViewModelPropertyChanged;
        }

        _subscribedViewModel = viewModel;

        if (_subscribedViewModel is not null)
        {
            _subscribedViewModel.PropertyChanged += OnViewModelPropertyChanged;
        }
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        // 识别流程会在代码里改写页签（开始时切到已持有、出结果后切回未持有），滑块原先只在
        // 点击与尺寸变化时同步：选中页签的白字一旦落在没有蓝底的浅色条上就看不见了
        if (string.IsNullOrEmpty(e.PropertyName)
            || e.PropertyName is nameof(ToolboxPageViewModel.OperBoxSelectedIndex)
                or nameof(ToolboxPageViewModel.IsOperBoxHaveSelected)
                or nameof(ToolboxPageViewModel.IsOperBoxNotHaveSelected))
        {
            _modeSlider.QueueSync(animate: true);
        }

        if (e.PropertyName is nameof(ToolboxPageViewModel.CanExportOperBox)
            && VM is not { CanExportOperBox: true })
        {
            CloseOperBoxExportPopup();
        }
    }

    private async void OnOperBoxStartClick(object? sender, RoutedEventArgs e)
    {
        if (VM is not null)
        {
            if (VM.IsOperBoxExecuting)
            {
                await VM.StopActiveToolAsync();
                return;
            }

            await VM.StartOperBoxAsync();
        }
    }

    private void OnOperBoxStartPointerEntered(object? sender, PointerEventArgs e)
    {
        VM?.SetToolActionHover(ToolboxToolKind.OperBox, hovering: true);
    }

    private void OnOperBoxStartPointerExited(object? sender, PointerEventArgs e)
    {
        VM?.SetToolActionHover(ToolboxToolKind.OperBox, hovering: false);
    }

    private async void OnOperBoxCopyClick(object? sender, RoutedEventArgs e)
    {
        if (VM is not { } viewModel)
        {
            return;
        }

        var content = viewModel.OperBoxClipboardText;
        if (string.IsNullOrWhiteSpace(content))
        {
            return;
        }

        await CopyTextAsync(content);
        viewModel.NotifyOperBoxExportCopied();
        viewModel.NotifyOperBoxExported();
    }

    private void OnOperBoxExportPointerEntered(object? sender, PointerEventArgs e)
    {
        if (VM is not { CanExportOperBox: true })
        {
            return;
        }

        CancelOperBoxExportPopupClose();
        OperBoxExportPopup.IsOpen = true;
    }

    private void OnOperBoxExportPointerExited(object? sender, PointerEventArgs e)
    {
        ScheduleOperBoxExportPopupClose();
    }

    private void OnOperBoxExportPopupPointerEntered(object? sender, PointerEventArgs e)
    {
        CancelOperBoxExportPopupClose();
    }

    private void OnOperBoxExportPopupPointerExited(object? sender, PointerEventArgs e)
    {
        ScheduleOperBoxExportPopupClose();
    }

    private void OnExportPopupCloseTimerTick(object? sender, EventArgs e)
    {
        CloseOperBoxExportPopup();
    }

    private void ScheduleOperBoxExportPopupClose()
    {
        _exportPopupCloseTimer.Stop();
        _exportPopupCloseTimer.Start();
    }

    private void CancelOperBoxExportPopupClose()
    {
        _exportPopupCloseTimer.Stop();
    }

    private void CloseOperBoxExportPopup()
    {
        _exportPopupCloseTimer.Stop();
        OperBoxExportPopup.IsOpen = false;
    }

    private async void OnOperBoxExportFormatPressed(object? sender, PointerPressedEventArgs e)
    {
        if (VM is not { } viewModel
            || sender is not Control { DataContext: ToolboxNamedOption option } control)
        {
            return;
        }

        var point = e.GetCurrentPoint(control);
        if (!point.Properties.IsLeftButtonPressed
            && point.Properties.PointerUpdateKind != PointerUpdateKind.LeftButtonPressed)
        {
            return;
        }

        e.Handled = true;
        viewModel.SelectedOperBoxExportFormatOption = option;
        CloseOperBoxExportPopup();
        if (!viewModel.IsOperBoxExportFileFormat)
        {
            return;
        }

        await ExportOperBoxToFileAsync(viewModel);
    }

    private async Task ExportOperBoxToFileAsync(ToolboxPageViewModel viewModel)
    {
        var content = viewModel.OperBoxExportText;
        if (string.IsNullOrWhiteSpace(content))
        {
            return;
        }

        // WPF parity (131f2d248d, ExportOperBoxToFile): the file formats go through a save
        // dialog and are written as UTF-8 with BOM so spreadsheet tools detect the encoding.
        var topLevel = TopLevel.GetTopLevel(this);
        if (topLevel?.StorageProvider is null)
        {
            return;
        }

        var suggestedName = viewModel.OperBoxExportSuggestedFileName;
        var extension = Path.GetExtension(suggestedName);
        var file = await topLevel.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            SuggestedFileName = suggestedName,
            DefaultExtension = extension.TrimStart('.'),
            FileTypeChoices =
            [
                new FilePickerFileType(extension.TrimStart('.').ToUpperInvariant())
                {
                    Patterns = ["*" + extension],
                },
            ],
            ShowOverwritePrompt = true,
        });
        if (file is null)
        {
            return;
        }

        await using (var stream = await file.OpenWriteAsync())
        await using (var writer = new StreamWriter(stream, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true)))
        {
            await writer.WriteAsync(content);
            await writer.FlushAsync();
        }

        viewModel.NotifyOperBoxExportSaved(file.Name);
        viewModel.NotifyOperBoxExported();
    }

    private async Task CopyTextAsync(string text)
    {
        var topLevel = TopLevel.GetTopLevel(this);
        if (topLevel?.Clipboard is null || string.IsNullOrWhiteSpace(text))
        {
            return;
        }

        await topLevel.Clipboard.SetTextAsync(text);
    }
}
