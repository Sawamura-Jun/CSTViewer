using System.IO;
using System.Windows;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Microsoft.Win32;

namespace CSTViewer;

public partial class MainWindow : Window
{
    // TIFFの画像状態の名称:
    // ① ページ全体を初期表示寸法の1.8倍で読み込み、ページ切り替えやズーム中にも使う。
    // ② 表示用高精細画像（Loading image details…）: 表示倍率の1.8倍で生成・保存する（元解像度が上限）。
    // ②は表示領域を先に描画し、各辺50%のパン用余白、ページ全体の順に同じ解像度で補う。
    // Fit時は先行領域が既にページ全体のため、その②を保存して二重生成を省く。
    private readonly ImageViewport _viewport = new();
    private readonly string _performanceLogPath;
    private readonly DirectoryImageListCache _directoryImageCache;
    private bool _isLoading;
    private bool _isPanning;
    private bool _isClosed;
    private HelpWindow? _helpWindow;
    private Point _lastPanPosition;
    private ImageLoadMeasurement? _pendingRenderMeasurement;
    private DispatcherTimer? _renderMeasurementTimeout;
    private DispatcherTimer? _detailLoadTimer;
    private DispatcherTimer? _zoomInteractionTimer;
    private ImageLoadSession? _session;
    private DirectoryImageList _directoryImages = DirectoryImageList.Empty;
    private ImageLoadSession? _openingSession;
    private ImagePage? _currentPage;
    private bool _isChangingPage;
    private bool _isDetailLoading;
    private bool _isInteracting;
    private bool _isZoomInteracting;
    private bool _keepZoomStartImage;
    private bool _isFittingWindow;
    private BitmapSource? _displaySource;
    private BitmapSource? _interactionPreview;
    private BitmapSource? _currentDetailBitmap;
    private long _viewRevision;
    private long _fileNavigationRevision;

    internal bool IsFitWheelZoomEnabled => FitWheelZoomButton.IsChecked == true;

    public MainWindow() : this(ViewerSettings.PerformanceLogPath)
    {
    }

    internal MainWindow(string performanceLogPath, DirectoryImageListCache? directoryImageCache = null,
        SpreadController? spreadController = null)
    {
        _performanceLogPath = performanceLogPath;
        _directoryImageCache = directoryImageCache ?? new DirectoryImageListCache();
        _spreadController = spreadController ?? SpreadController.ForDispatcher(Dispatcher);
        InitializeComponent();
        FitWheelZoomButton.IsChecked = (Application.Current as App)?.LastClosedFitWheelZoomEnabled
            ?? ViewerSettings.DefaultFitWheelZoomEnabled;
        InitializeCropOverlay();
        _spreadController.Register(this);
        UpdateSpreadControls();
    }

    internal async Task PrepareStartupImageAsync(string path)
    {
        Size imageSize;
        try
        {
            imageSize = await Task.Run(() => ImageLoader.ReadSourceSize(path));
        }
        catch (Exception exception) when (IsImageLoadException(exception))
        {
            // 寸法取得に失敗しても起動を続け、通常の読み込み処理でエラーを表示する。
            return;
        }
        if (_isClosed) return;

        ApplyAutomaticImageWindowSize(imageSize);
    }

    private Size MeasureWindowChrome()
    {
        Size clientSize = WindowScreen.ClientSize(this);
        var content = (FrameworkElement)Content;
        content.Measure(clientSize);
        content.Arrange(new Rect(clientSize));
        content.UpdateLayout();
        return new Size(Math.Max(0, Width - ImageViewportCanvas.ActualWidth),
            Math.Max(0, Height - ImageViewportCanvas.ActualHeight));
    }

    private void HelpButton_Click(object sender, RoutedEventArgs e)
    {
        if (_helpWindow is { } openHelp)
        {
            if (openHelp.WindowState == WindowState.Minimized) openHelp.WindowState = WindowState.Normal;
            openHelp.Activate();
            return;
        }

        var help = new HelpWindow(this);
        help.Closed += (_, _) => _helpWindow = null;
        _helpWindow = help;
        help.Show();
    }

    private async void OpenImageButton_Click(object sender, RoutedEventArgs e)
    {
        if (_isLoading || _isCropBusy || IsDiffBusy || IsSaveBusy)
        {
            return;
        }

        var dialog = new OpenFileDialog
        {
            Title = "Open image",
            Filter = ViewerSettings.ImageFileFilter,
            Multiselect = false
        };
        if (dialog.ShowDialog(this) == true)
        {
            await OpenImageAsync(dialog.FileName);
        }
    }

    private void Window_PreviewDragOver(object sender, DragEventArgs e)
    {
        bool canOpen = !_isLoading && !_isCropBusy && !IsDiffBusy && !IsSaveBusy && GetDroppedImagePath(e.Data) is not null;
        e.Effects = canOpen ? DragDropEffects.Copy : DragDropEffects.None;
        DropImageOverlay.Visibility = canOpen ? Visibility.Visible : Visibility.Collapsed;
        e.Handled = true;
    }

    private void Window_PreviewDragLeave(object sender, DragEventArgs e)
    {
        DropImageOverlay.Visibility = Visibility.Collapsed;
    }

    private async void Window_PreviewDrop(object sender, DragEventArgs e)
    {
        DropImageOverlay.Visibility = Visibility.Collapsed;
        e.Handled = true;
        e.Effects = DragDropEffects.None;
        if (!_isLoading && !_isCropBusy && !IsDiffBusy && !IsSaveBusy && GetDroppedImagePath(e.Data) is string path)
        {
            e.Effects = DragDropEffects.Copy;
            await OpenImageAsync(path);
        }
    }

    private static string? GetDroppedImagePath(IDataObject data)
    {
        return data.GetDataPresent(DataFormats.FileDrop)
            && data.GetData(DataFormats.FileDrop) is string[] paths
            ? ImageLoader.FindFirstSupportedPath(paths)
            : null;
    }

    internal async Task OpenImageAsync(string path)
    {
        if (_isLoading || _isCropBusy || IsDiffBusy || IsSaveBusy || _isClosed)
        {
            return;
        }

        var session = new ImageLoadSession(path, GetPreviewSize());
        _saveStatus = null;
        _spreadStatus = null;
        _diffStatus = null;
        _openingSession = session;
        var total = CreateMeasurement(session, "AllPagePreviews");
        total?.StartStage("AllPages");
        ImageLoadMeasurement? measurement = CreateMeasurement(session, "FirstPreview");
        measurement?.StartStage("UiPreparation");
        StopPanning();
        CancelCropDrag();
        ResetTiffOcr();
        SetLoadingState(true);
        try
        {
            // 先頭ページを最初から表示に必要な解像度で読み込み、残りページに先立って表示する。
            ImagePage page = await session.LoadPageAsync(0, session.PreviewSize, measurement);
            session.Token.ThrowIfCancellationRequested();
            CompleteRenderMeasurement("SupersededBeforeRenderCallback");
            _session?.Cancel();
            _session = session;
            _openingSession = null;
            _ = UpdateFileNavigationAsync(session);
            session.PageCount = page.PageCount;
            session.LoadedPages = 1;
            if (total is not null)
            {
                total.PageCount = session.PageCount;
                total.LoadedPages = 1;
                total.FileSizeBytes = measurement?.FileSizeBytes;
            }
            session.Previews.Add(page);
            measurement?.StartStage("UiApply");
            ShowPage(page);
            EmptyImageHint.Visibility = Visibility.Collapsed;
            // 先頭ページが使える時点で操作を戻し、残りページは順次先読みする。
            SetLoadingState(false);
            ScheduleDetailLoad();
            ImageViewportCanvas.Focus();
            if (measurement is not null)
            {
                measurement.ImageReadyMilliseconds = measurement.ElapsedMilliseconds;
                BeginRenderMeasurement(measurement);
            }
            measurement = null;
            // 残りページの①を先読みする。②のページ全体版の新規デコードは先読み完了後に開始する。
            for (int index = 1; index < session.PageCount; index++)
            {
                measurement = CreateMeasurement(session, "PagePreview");
                page = await session.LoadPageAsync(index, session.PreviewSize, measurement, isPreload: true);
                session.Token.ThrowIfCancellationRequested();
                session.Previews.Add(page);
                session.LoadedPages = index + 1;
                if (total is not null) total.LoadedPages = session.LoadedPages;
                if (_session == session) UpdatePageControls();
                WriteMeasurement(measurement, "Completed");
                measurement = null;
            }
            WriteMeasurement(total, "Completed");
        }
        catch (OperationCanceledException)
        {
            WriteMeasurement(measurement, "Cancelled");
            WriteMeasurement(total, "Cancelled");
        }
        catch (Exception exception) when (IsImageLoadException(exception))
        {
            WriteMeasurement(measurement, "Failed", exception);
            WriteMeasurement(total, "Failed", exception);
            session.Error = "Some pages could not be loaded";
            if (!_isClosed && (_session == session || _openingSession == session))
            {
                // 失敗時は表示中の画像を保ち、再度別のファイルを開けるようにする。
                MessageBox.Show(this, $"Could not load the image.\n{Path.GetFileName(path)}\n\n{exception.Message}",
                    "Image loading error", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }
        finally
        {
            session.IsPreloading = false;
            if (_openingSession == session)
            {
                _openingSession = null;
                session.Cancel();
                if (!_isClosed) SetLoadingState(false);
            }
            if (!_isClosed && _session == session)
            {
                UpdatePageControls();
                // 先読み完了で、実行中または予約済みの高精細化を中止・延期しない。
                if (!_isDetailLoading && _detailMarginCancellation is null && _detailLoadTimer?.IsEnabled != true)
                    ScheduleDetailLoad();
            }
        }
    }

    private static bool IsImageLoadException(Exception exception) => exception is IOException
        or UnauthorizedAccessException or FormatException or NotSupportedException or ArgumentException
        or System.Runtime.InteropServices.COMException or InvalidOperationException or OutOfMemoryException
        or NetVips.VipsException or DllNotFoundException or TypeInitializationException;

    private ImageLoadMeasurement? CreateMeasurement(ImageLoadSession session, string operation) =>
        ViewerSettings.EnablePerformanceLogging ? new ImageLoadMeasurement(session.Path)
        {
            SessionId = session.Id, Operation = operation,
            Backend = ImageLoader.GetBackend(session.Path)
        } : null;

    private void WriteMeasurement(ImageLoadMeasurement? measurement, string outcome, Exception? exception = null)
    {
        if (measurement is not null)
            _ = ImageLoadPerformanceLog.WriteAsync(measurement, outcome, exception, _performanceLogPath);
    }

    private Size GetPreviewSize()
    {
        var dpi = VisualTreeHelper.GetDpi(this);
        double dpiScale = Math.Max(dpi.DpiScaleX, dpi.DpiScaleY);
        return new Size(Math.Max(ViewerSettings.MinimumPreviewDimension, ImageViewportCanvas.ActualWidth * dpiScale)
                * ViewerSettings.DetailOversamplingFactor,
            Math.Max(ViewerSettings.MinimumPreviewDimension, ImageViewportCanvas.ActualHeight * dpiScale)
                * ViewerSettings.DetailOversamplingFactor);
    }

    private void ShowPage(ImagePage page, bool resizeForOrientationChange = false)
    {
        Size previousDisplaySize = _viewport.DisplayImageSize;
        bool hadImage = _viewport.HasImage;
        _saveStatus = null;
        StopPanning();
        ClearCropSelection();
        _viewRevision++;
        _detailLoadTimer?.Stop();
        _zoomInteractionTimer?.Stop();
        _currentPage = page;
        _detailAfterPanRequested = false;
        CancelPendingDetailRegion();
        ClearDisplayedDetailRegion();
        _isInteracting = false;
        _isZoomInteracting = false;
        _interactionPreview = page.Bitmap;
        _currentDetailBitmap = ImageLoader.IsTiff(_session!.Path) ? null : page.Bitmap;
        _displaySource = page.Bitmap;
        DisplayedImage.Source = page.Bitmap;
        // 表示用画像の解像度にかかわらず、パン・ズームと寸法表示には元画像の座標を使う。
        DisplayedImage.Width = page.SourceWidth;
        DisplayedImage.Height = page.SourceHeight;
        _viewport.SetImage(new Size(page.SourceWidth, page.SourceHeight), _session.GetPageRotation(page.Index));
        Size displaySize = _viewport.DisplayImageSize;
        bool orientationChanged = resizeForOrientationChange && hadImage
            && (previousDisplaySize.Width >= previousDisplaySize.Height) != (displaySize.Width >= displaySize.Height);
        if (orientationChanged) ResizeWindowForPageOrientation(displaySize);
        ApplyViewport();
        Title = $"{Path.GetFileName(_session.Path)} — Page {page.Index + 1} / {page.PageCount}"
            + $" — {page.SourceWidth:N0} × {page.SourceHeight:N0} px — {ViewerSettings.ApplicationTitle}";
        UpdatePageControls();
        ScheduleDetailLoad();
    }

    private void UpdatePageControls()
    {
        UpdateSpreadControls();
        UpdateSearchControls();
        UpdateStatusText();
        UpdateFileControls();
    }

    private void UpdateStatusText()
    {
        // 保存結果とエラーは既存の下部ステータス欄へ表示し、ツールバーの行数を増やさない。
        PreloadStatusText.Text = _saveStatus ?? _diffStatus ?? _cropStatus ?? _spreadStatus ?? _ocrProgressStatus
            ?? _ocrStatus ?? _searchStatus
            ?? (_session is null ? "Open an image file" : _session.Error
            ?? (_isDetailLoading || _detailMarginCancellation is { IsCancellationRequested: false }
                || _currentPage is { } page && _session.IsFullPageLoading(page.Index)
                ? (ImageLoader.IsTiff(_session.Path) ? "Loading image details…" : "Adjusting image display…")
                : _session.IsPreloading ? $"Preloading pages: {_session.LoadedPages} / {_session.PageCount}"
                : $"Page previews loaded: {_session.LoadedPages}"));
    }

    private async Task UpdateFileNavigationAsync(ImageLoadSession session, bool refresh = false)
    {
        long revision = ++_fileNavigationRevision;
        _directoryImages = DirectoryImageList.Empty;
        try
        {
            Task<DirectoryImageList> loading = _directoryImageCache.GetAsync(session.Path, refresh);
            UpdateFileControls();
            // 初回・手動更新だけ列挙し、同一フォルダーでは取得中の処理も共有する。
            var images = await loading;
            if (_isClosed || revision != _fileNavigationRevision || _session != session) return;
            _directoryImages = images.ForPath(session.Path);
        }
        catch (OperationCanceledException) { }
        finally
        {
            // フォルダー変更後に届いた古い一覧で、現在のボタンを上書きしない。
            if (!_isClosed && revision == _fileNavigationRevision) UpdateFileControls();
        }
    }

    private void UpdateFileControls()
    {
        UpdateSpreadControls();
        _spreadController.RefreshControls(this);
    }

    private async void PreviousFileButton_Click(object sender, RoutedEventArgs e) => await ChangeFileAsync(-1);
    private async void NextFileButton_Click(object sender, RoutedEventArgs e) => await ChangeFileAsync(1);

    internal async Task RefreshFileListAsync()
    {
        if (_isClosed || _isLoading || _isChangingPage || _isCropBusy || IsDiffBusy || IsSaveBusy || _directoryImageCache.IsLoading
            || _session is not { } session
            || !ViewerSettings.SupportedImageExtensions.Contains(Path.GetExtension(session.Path))) return;
        await UpdateFileNavigationAsync(session, refresh: true);
    }

    internal Task ChangeFileAsync(int step) => _spreadController.ChangeImagesAsync(this, step, file: true);

    private async Task ChangeFileLocallyAsync(int step)
    {
        if (_isClosed || _isLoading || _isChangingPage || _isCropBusy || IsDiffBusy || IsSaveBusy || _session is null) return;
        if (_directoryImages.GetNeighbor(step) is string path) await OpenImageAsync(path);
    }

    private async void PreviousPageButton_Click(object sender, RoutedEventArgs e) => await ChangePageAsync(-1);
    private async void NextPageButton_Click(object sender, RoutedEventArgs e) => await ChangePageAsync(1);

    private async void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (Keyboard.Modifiers == ModifierKeys.Control && e.Key == ViewerSettings.SaveShortcutKey)
        {
            e.Handled = true;
            if (!e.IsRepeat) await SaveCurrentFileAsAsync();
            return;
        }
        if (Keyboard.FocusedElement is TextBoxBase) return;

        if (e.Key == Key.N && Keyboard.Modifiers == (ModifierKeys.Control | ModifierKeys.Shift))
        {
            e.Handled = true;
            if (!e.IsRepeat) CreateNewWindow();
            return;
        }
        if (Keyboard.Modifiers == ModifierKeys.None && e.Key == ViewerSettings.SpreadShortcutKey)
        {
            e.Handled = true;
            if (!e.IsRepeat) ToggleSpread();
            return;
        }
        if (Keyboard.Modifiers == ModifierKeys.None && e.Key == ViewerSettings.FitShortcutKey)
        {
            e.Handled = true;
            if (!e.IsRepeat) _spreadController.Fit(this);
            return;
        }
        if (Keyboard.Modifiers == ModifierKeys.None && e.Key == ViewerSettings.FitWheelZoomShortcutKey)
        {
            e.Handled = true;
            if (!e.IsRepeat && FitWheelZoomButton.IsEnabled) FitWheelZoomButton.IsChecked = !IsFitWheelZoomEnabled;
            return;
        }
        if (Keyboard.Modifiers == ModifierKeys.None && e.Key == ViewerSettings.DiffShortcutKey)
        {
            e.Handled = true;
            if (!e.IsRepeat) await CreateDiffAsync();
            return;
        }
        if (Keyboard.Modifiers == ModifierKeys.None
            && e.Key is ViewerSettings.RotateRightShortcutKey or ViewerSettings.RotateLeftShortcutKey)
        {
            e.Handled = true;
            if (!e.IsRepeat) RotateCurrentPage(e.Key == ViewerSettings.RotateRightShortcutKey ? 1 : -1);
            return;
        }
        if (Keyboard.Modifiers == ModifierKeys.None && e.Key == ViewerSettings.CloseShortcutKey)
        {
            e.Handled = true;
            if (!e.IsRepeat) _spreadController.Close(this);
            return;
        }
        if (e.Key == Key.Escape && !_isCropBusy)
        {
            ClearCropSelection();
            e.Handled = true;
            return;
        }
        if (e.Key == Key.C && Keyboard.Modifiers == ModifierKeys.Control && _cropSelection.HasSelection)
        {
            e.Handled = true;
            if (!e.IsRepeat) await CopyCropAsync();
            return;
        }
        if (e.Key is Key.PageUp or Key.PageDown
            || (Keyboard.Modifiers == ModifierKeys.None
                && e.Key is ViewerSettings.PreviousPageShortcutKey or ViewerSettings.NextPageShortcutKey))
        {
            e.Handled = true;
            await ChangePageAsync(e.Key is Key.PageUp or ViewerSettings.PreviousPageShortcutKey ? -1 : 1);
        }
        else if (Keyboard.Modifiers == ModifierKeys.None
            && e.Key is ViewerSettings.PreviousFileShortcutKey or ViewerSettings.NextFileShortcutKey)
        {
            e.Handled = true;
            // 押しっぱなしのキーリピートで、複数ファイルを意図せず飛ばさない。
            if (!e.IsRepeat) await ChangeFileAsync(e.Key == ViewerSettings.PreviousFileShortcutKey ? -1 : 1);
        }
        else if (Keyboard.Modifiers == ModifierKeys.None && e.Key == ViewerSettings.RefreshFileListShortcutKey)
        {
            e.Handled = true;
            if (!e.IsRepeat) await RefreshFileListAsync();
        }
    }

    internal Task ChangePageAsync(int delta) => _spreadController.ChangeImagesAsync(this, delta, file: false);

    private async Task ChangePageLocallyAsync(int delta)
    {
        if (_isLoading || _isChangingPage || _isCropBusy || IsDiffBusy || IsSaveBusy || _session is not { } session || _currentPage is not { } current) return;
        int index = current.Index + delta;
        if (index < 0 || index >= session.LoadedPages) return;
        StopPanning();
        CancelCropDrag();
        _isChangingPage = true;
        UpdatePageControls();
        ImageLoadMeasurement? measurement = null;
        try
        {
            var page = session.Previews.Get(index);
            if (page is null)
            {
                PreloadStatusText.Text = "Loading page…";
                measurement = CreateMeasurement(session, "PagePreviewReload");
                page = await session.LoadPageAsync(index, session.PreviewSize, measurement);
                session.Previews.Add(page);
            }
            if (!_isClosed && _session == session && !session.Token.IsCancellationRequested)
                ShowPage(page, resizeForOrientationChange: true);
            WriteMeasurement(measurement, "Completed");
        }
        catch (OperationCanceledException) { WriteMeasurement(measurement, "Cancelled"); }
        catch (Exception exception) when (IsImageLoadException(exception))
        {
            WriteMeasurement(measurement, "Failed", exception);
            if (_session == session) session.Error = "Could not load the page";
        }
        finally
        {
            _isChangingPage = false;
            if (!_isClosed) UpdatePageControls();
        }
    }

    private void ScheduleDetailLoad(int delayMilliseconds = ViewerSettings.DetailLoadDelayMilliseconds,
        bool preserveRunningDetail = false)
    {
        if (!preserveRunningDetail) _detailAfterPanRequested = false;
        _viewRevision++;
        CancelPendingDetailRegion(preserveRunningDetail);
        _detailLoadTimer?.Stop();
        // 先読み中やTIFF以外でも、操作停止後に描画品質を戻すタイマーを動かす。
        if (_isClosed || _isLoading || _isCropBusy || IsDiffBusy || IsSaveBusy || _isPanning || _currentPage is null) return;
        _detailLoadTimer ??= CreateDetailLoadTimer();
        _detailLoadTimer.Interval = TimeSpan.FromMilliseconds(delayMilliseconds);
        _detailLoadTimer.Start();
    }

    private DispatcherTimer CreateDetailLoadTimer()
    {
        var timer = new DispatcherTimer(DispatcherPriority.Background, Dispatcher)
        { Interval = TimeSpan.FromMilliseconds(ViewerSettings.DetailLoadDelayMilliseconds) };
        timer.Tick += DetailLoadTimer_Tick;
        return timer;
    }

    private async void DetailLoadTimer_Tick(object? sender, EventArgs e)
    {
        _detailLoadTimer?.Stop();
        if (_isClosed || _isLoading || _isCropBusy || IsDiffBusy || IsSaveBusy || _isPanning || _isZoomInteracting || _currentPage is not { } page) return;
        _isInteracting = false;
        UpdateBitmapScalingMode();
        if (_isDetailLoading || _session is not { } session) return;
        _detailAfterPanRequested = false;
        if (ImageLoader.IsTiff(session.Path))
        {
            await LoadTiffDetailsAsync(session, page);
            return;
        }
        double displayScale = GetDisplayScale();
        BitmapSource source = _currentDetailBitmap ?? page.Bitmap;
        int level = GetMipmapLevel(source, page, displayScale);
        if (session.Mipmaps.Get(source, level, page.Index) is { } cached)
        {
            SetDisplayedBitmap(source, cached);
            UpdateInteractionPreview(source, cached);
            return;
        }
        long revision = _viewRevision;
        _isDetailLoading = true;
        UpdateStatusText();
        bool retry = false;
        try
        {
            var bitmap = await session.Mipmaps.GetOrCreateAsync(source, GetMipmapLevel(source, page, displayScale), session.Token, page.Index);
            if (_session == session && !session.Token.IsCancellationRequested)
            {
                // 操作やページ変更で古くなった結果を、現在の表示に上書きしない。
                if (!_isClosed && revision == _viewRevision)
                {
                    SetDisplayedBitmap(source, bitmap);
                    UpdateInteractionPreview(source, bitmap);
                }
                else retry = true;
            }
            else retry = true;
        }
        catch (OperationCanceledException) { retry = true; }
        catch (Exception exception) when (IsImageLoadException(exception))
        {
            if (_session == session) session.Error = "Failed to update the image display";
        }
        finally
        {
            _isDetailLoading = false;
            if (!_isClosed)
            {
                UpdatePageControls();
                if (retry || revision != _viewRevision) ScheduleDetailRetry();
            }
        }
    }

    private void BeginRenderMeasurement(ImageLoadMeasurement measurement)
    {
        measurement.StartStage("FirstRenderWait");
        _pendingRenderMeasurement = measurement;
        // Renderingは描画直前の通知であり、GPU処理やモニターへの表示完了は計測しない。
        CompositionTarget.Rendering += Image_FirstRendering;
        _renderMeasurementTimeout = new DispatcherTimer(DispatcherPriority.Background, Dispatcher)
        {
            Interval = TimeSpan.FromMilliseconds(ViewerSettings.FirstRenderMeasurementTimeoutMilliseconds)
        };
        _renderMeasurementTimeout.Tick += RenderMeasurementTimeout_Tick;
        _renderMeasurementTimeout.Start();
    }

    private void Image_FirstRendering(object? sender, EventArgs e)
    {
        // 非表示・最小化中は、別ウィンドウの描画イベントを初回描画として扱わない。
        if (IsVisible && WindowState != WindowState.Minimized)
        {
            CompleteRenderMeasurement("FirstRenderCallback");
        }
    }

    private void RenderMeasurementTimeout_Tick(object? sender, EventArgs e)
    {
        CompleteRenderMeasurement("RenderCallbackNotObserved");
    }

    private void CompleteRenderMeasurement(string outcome)
    {
        if (_pendingRenderMeasurement is not ImageLoadMeasurement measurement)
        {
            return;
        }

        _pendingRenderMeasurement = null;
        CompositionTarget.Rendering -= Image_FirstRendering;
        if (_renderMeasurementTimeout is not null)
        {
            _renderMeasurementTimeout.Stop();
            _renderMeasurementTimeout.Tick -= RenderMeasurementTimeout_Tick;
            _renderMeasurementTimeout = null;
        }
        _ = ImageLoadPerformanceLog.WriteAsync(measurement, outcome, logPath: _performanceLogPath);
    }

    private void SetLoadingState(bool isLoading)
    {
        _isLoading = isLoading;
        if (isLoading)
        {
            _viewRevision++;
            CancelPendingDetailRegion();
            _session?.CancelFullPages();
            _detailLoadTimer?.Stop();
            _zoomInteractionTimer?.Stop();
            _isInteracting = false;
            _isZoomInteracting = false;
            UpdateBitmapScalingMode();
        }
        // 先読みの完了時も、実行中のクリップ保存・コピーの進行表示と操作制限を保つ。
        UpdateCropBusyState();
    }

    private void FitImageButton_Click(object sender, RoutedEventArgs e) => _spreadController.Fit(this);

    internal void FitImageLocally(bool resizeWindow = true)
    {
        if (IsSpreadBusy || !_viewport.HasImage) return;
        StopPanning();
        CancelCropDrag();
        _zoomInteractionTimer?.Stop();
        _isZoomInteracting = false;
        _isInteracting = false;
        // 全体表示中のFitは倍率を保ってウィンドウを詰め、拡大中は全体表示へ戻す。
        if (!resizeWindow || !_viewport.IsFitMode || !ResizeWindowToDisplayedImage()) _viewport.Fit();
        RestoreCachedDetail();
        ApplyViewport();
        ScheduleDetailLoad();
    }

    private bool ResizeWindowToDisplayedImage(double? wheelZoomScale = null)
    {
        var viewportSize = new Size(ImageViewportCanvas.ActualWidth, ImageViewportCanvas.ActualHeight);
        if (viewportSize.Width <= 0 || viewportSize.Height <= 0) return false;
        Size imageSize = _viewport.DisplayImageSize;
        Size displayedImageSize = _viewport.ImageToView(_viewport.ImageBounds).Size;
        Point center = WindowScreen.Center(this);
        Rect workArea = WindowScreen.WorkArea(this, alignVisibleFrame: wheelZoomScale.HasValue);
        _isFittingWindow = true;
        try
        {
            WindowState = WindowState.Normal;
            UpdateLayout();
            // 幅を詰めてツールバーが折り返した場合も、画像表示領域の高さを維持する。
            for (int pass = 0; pass < 2; pass++)
            {
                var chromeSize = new Size(Math.Max(0, ActualWidth - ImageViewportCanvas.ActualWidth),
                    Math.Max(0, ActualHeight - ImageViewportCanvas.ActualHeight));
                var minimumSize = new Size(MinWidth, MinHeight);
                Rect bounds = wheelZoomScale is { } scale
                    ? WindowSizing.ImageZoomBounds(center, imageSize, scale, chromeSize, minimumSize, workArea)
                    : WindowSizing.FitBounds(center, displayedImageSize, viewportSize, chromeSize, minimumSize, workArea);
                if (Width == bounds.Width && Height == bounds.Height && Left == bounds.Left && Top == bounds.Top) break;
                ApplyWindowBounds(bounds, userRequested: true);
                UpdateLayout();
            }
        }
        finally { _isFittingWindow = false; }
        return true;
    }

    private void ImageViewportCanvas_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (_isFittingWindow)
        {
            // 最大化解除やサイズ変更で再フィットせず、操作前の画像倍率を保つ。
            _viewport.Resize(e.NewSize, preserveScale: true);
            return;
        }
        CancelCropDrag();
        BeginViewportInteraction();
        _viewport.Resize(e.NewSize);
        ApplyViewport();
        ScheduleDetailLoad();
    }

    private void ImageViewportCanvas_MouseWheel(object sender, MouseWheelEventArgs e)
    {
        HandleViewportWheel(e.GetPosition(ImageViewportCanvas), e.Delta, Keyboard.Modifiers,
            e.RightButton == MouseButtonState.Pressed);
        e.Handled = true;
    }

    internal void HandleViewportWheel(Point anchor, int delta, ModifierKeys modifiers, bool isRightButtonPressed = false)
    {
        if (_isLoading || _isCropBusy || IsDiffBusy || IsSaveBusy || _isClosed || delta == 0) return;
        CancelCropDrag(restorePreviousSelection: isRightButtonPressed);
        if (isRightButtonPressed || (modifiers & ModifierKeys.Control) != 0)
        {
            if (WindowState != WindowState.Normal) return;
            StopPanning();
            Rect bounds = WindowSizing.WheelBounds(new Rect(Left, Top, ActualWidth, ActualHeight),
                new Size(ImageViewportCanvas.ActualWidth, ImageViewportCanvas.ActualHeight),
                new Size(MinWidth, MinHeight), WindowScreen.WorkArea(this), delta);
            ApplyWindowBounds(bounds, userRequested: true);
            return;
        }
        if (!_viewport.HasImage) return;

        double previousScale = _viewport.Scale;
        bool wasFit = _viewport.IsFitMode;
        if (IsFitWheelZoomEnabled)
        {
            ZoomWithWindow(anchor, delta);
        }
        else
        {
            _viewport.Zoom(anchor, delta);
        }
        if (_viewport.Scale == previousScale && _viewport.IsFitMode == wasFit) return;

        BeginZoomInteraction();
        ApplyViewport();
        ScheduleDetailLoad();
    }

    private void ZoomWithWindow(Point anchor, int delta)
    {
        if (ImageViewportCanvas.ActualWidth <= 0 || ImageViewportCanvas.ActualHeight <= 0) return;
        double scale = _viewport.GetWheelZoomScale(delta);
        if (delta > 0 && scale == _viewport.Scale) return;
        StopPanning();
        Size imageSize = _viewport.DisplayImageSize;
        if (WindowState == WindowState.Maximized && (delta > 0
            || (imageSize.Width * scale >= ImageViewportCanvas.ActualWidth
                && imageSize.Height * scale >= ImageViewportCanvas.ActualHeight)))
        {
            // 最大化を維持する間は、スクリーン座標への変換でマウス位置が丸められるのを避ける。
            _viewport.ZoomToScale(anchor, scale);
            return;
        }

        Point imageAnchor = _viewport.ViewToImage(anchor);
        Point screenOrigin = ImageViewportCanvas.PointToScreen(new Point());
        DpiScale dpi = VisualTreeHelper.GetDpi(ImageViewportCanvas);
        if (!ResizeWindowToDisplayedImage(scale)) return;

        double width = ImageViewportCanvas.ActualWidth;
        double height = ImageViewportCanvas.ActualHeight;
        // DPIの丸めで生じる差だけなら、画像全体が見えるようにフィットする。
        if (imageSize.Width * scale <= width + ViewerSettings.FitWindowPaddingTolerance
            && imageSize.Height * scale <= height + ViewerSettings.FitWindowPaddingTolerance)
        {
            _viewport.Fit();
            return;
        }

        // マウス位置の端数を保ち、作業領域の上限でウィンドウが動かなくなっても表示がずれないようにする。
        Vector screenShift = screenOrigin - ImageViewportCanvas.PointToScreen(new Point());
        DpiScale newDpi = VisualTreeHelper.GetDpi(ImageViewportCanvas);
        var newAnchor = new Point(
            Math.Clamp((anchor.X * dpi.DpiScaleX + screenShift.X) / newDpi.DpiScaleX, 0, width),
            Math.Clamp((anchor.Y * dpi.DpiScaleY + screenShift.Y) / newDpi.DpiScaleY, 0, height));
        _viewport.ZoomToScale(newAnchor, scale, imageAnchor);
    }

    private void ApplyWindowBounds(Rect bounds, bool userRequested = false)
    {
        // レイアウト通知より先に次のページへ進んでも、ユーザーが決めた寸法を優先する。
        if (userRequested && (Width != bounds.Width || Height != bounds.Height)) _hasUserResizedWindow = true;
        Width = bounds.Width;
        Height = bounds.Height;
        Left = bounds.Left;
        Top = bounds.Top;
    }

    private void ImageViewportBorder_PreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton == MouseButton.Middle)
        {
            e.Handled = true;
            _spreadController.Close(this);
        }
        else if (e.ChangedButton == MouseButton.Left && e.ClickCount == 2)
        {
            StopPanning();
            CancelCropDrag();
            WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
            e.Handled = true;
        }
    }

    private void ImageViewportCanvas_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (!_viewport.HasImage || !CanEditCrop || _cropSelection.IsDragging)
        {
            return;
        }

        ImageViewportCanvas.Focus();
        _lastPanPosition = e.GetPosition(ImageViewportCanvas);
        if (BeginCropAdjustment(_lastPanPosition))
        {
            e.Handled = true;
            return;
        }
        if (_viewport.IsFitMode)
        {
            if (WindowState == WindowState.Normal && !IsInActiveSpreadLayout && e.ButtonState == MouseButtonState.Pressed
                && _viewport.VisibleImageBounds.Contains(_lastPanPosition))
            {
                e.Handled = true;
                BeginWindowCaptionDrag(ImageViewportCanvas.PointToScreen(_lastPanPosition));
            }
            return;
        }
        // マウスキャプチャにより、表示領域の外へドラッグしても操作を継続する。
        _isPanning = ImageViewportCanvas.CaptureMouse();
        if (_isPanning) InvalidateViewport(preserveRunningDetail: true);
        ImageViewportCanvas.Cursor = _isPanning ? Cursors.SizeAll : Cursors.Hand;
        e.Handled = true;
    }

    private void ImageViewportCanvas_MouseMove(object sender, MouseEventArgs e)
    {
        Point position = e.GetPosition(ImageViewportCanvas);
        if (_cropSelection.IsDragging)
        {
            bool pressed = _cropSelection.Mode == CropHit.NewSelection
                ? e.RightButton == MouseButtonState.Pressed : e.LeftButton == MouseButtonState.Pressed;
            if (pressed) UpdateCropDrag(position);
            // キャプチャ取得直後の移動通知では更新せず、解放・キャプチャ喪失で操作を終える。
            e.Handled = true;
            return;
        }
        if (!_isPanning)
        {
            UpdateCropCursor(position);
            return;
        }

        if (e.LeftButton != MouseButtonState.Pressed)
        {
            StopPanning();
            return;
        }

        PanImage(position - _lastPanPosition);
        _lastPanPosition = position;
        e.Handled = true;
    }

    internal void PanImage(Vector delta)
    {
        if (!_isPanning || _isLoading || _isClosed) return;
        InvalidateViewport(preserveRunningDetail: true);
        _viewport.Pan(delta);
        ApplyViewport();
    }

    private async void ImageViewportCanvas_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (_cropSelection.IsDragging && _cropSelection.Mode != CropHit.NewSelection)
        {
            e.Handled = true;
            await CompleteCropAdjustmentAsync(e.GetPosition(ImageViewportCanvas));
            return;
        }
        if (_isPanning)
        {
            StopPanning();
            e.Handled = true;
        }
    }

    private void ImageViewportCanvas_LostMouseCapture(object sender, MouseEventArgs e)
    {
        _cropSelection.CancelDrag();
        UpdateCropOverlay();
        bool wasPanning = _isPanning;
        _isPanning = false;
        ImageViewportCanvas.Cursor = _viewport.HasImage ? Cursors.Hand : Cursors.Arrow;
        if (wasPanning) ScheduleDetailLoadAfterPan();
    }

    private void StopPanning()
    {
        bool wasPanning = _isPanning;
        _isPanning = false;
        if (wasPanning && ImageViewportCanvas.IsMouseCaptured)
        {
            ImageViewportCanvas.ReleaseMouseCapture();
        }
        ImageViewportCanvas.Cursor = _viewport.HasImage ? Cursors.Hand : Cursors.Arrow;
        if (wasPanning) ScheduleDetailLoadAfterPan();
    }

    private void InvalidateViewport(bool preserveRunningDetail = false)
    {
        // 古い詳細画像の適用を防ぐ。パンでは実行中のデコードと補間品質を保つ。
        _detailAfterPanRequested = false;
        _viewRevision++;
        CancelPendingDetailRegion(preserveRunningDetail);
        _detailLoadTimer?.Stop();
    }

    private void BeginViewportInteraction()
    {
        // ズームとリサイズのときだけ、描画品質を速度優先に切り替える。
        _isInteracting = true;
        InvalidateViewport();
        UpdateBitmapScalingMode();
    }

    private void BeginZoomInteraction()
    {
        bool started = !_isZoomInteracting;
        BeginViewportInteraction();
        _isZoomInteracting = true;
        if (started)
        {
            // 操作の途中で表示元が変わらないよう、ズームを始めるたびに設定を読む。
            _keepZoomStartImage = ViewerSettings.KeepZoomStartImage
                && _session is { } session && ImageLoader.IsTiff(session.Path);
            if (!_keepZoomStartImage && _interactionPreview is { } preview)
            {
                HideDisplayedDetailRegion();
                SetDisplayedBitmap(preview);
            }
        }
        if (_zoomInteractionTimer is null)
        {
            _zoomInteractionTimer = new DispatcherTimer(DispatcherPriority.Background, Dispatcher)
            { Interval = TimeSpan.FromMilliseconds(ViewerSettings.ZoomInteractionIdleMilliseconds) };
            _zoomInteractionTimer.Tick += ZoomInteractionTimer_Tick;
        }
        _zoomInteractionTimer.Stop();
        _zoomInteractionTimer.Start();
    }

    private void ZoomInteractionTimer_Tick(object? sender, EventArgs e)
    {
        _zoomInteractionTimer?.Stop();
        if (_isClosed || _isLoading) return;
        _isZoomInteracting = false;
        _isInteracting = false;
        if (!_isPanning) RestoreCachedDetail();
        UpdateBitmapScalingMode();
        ScheduleDetailLoad(ViewerSettings.DetailAfterZoomIdleDelayMilliseconds);
    }

    private void RestoreCachedDetail()
    {
        if (_session is { } session && ImageLoader.IsTiff(session.Path))
        {
            UpdateDetailRegionViewport();
            return;
        }
        if (_session is not { } imageSession || _currentDetailBitmap is not { } source) return;
        // 段階画像が未生成ならプレビューを保ち、ワーカーで生成してから詳細へ戻す。
        if (imageSession.Mipmaps.Get(source, GetMipmapLevel(source), _currentPage?.Index ?? 0) is { } bitmap) SetDisplayedBitmap(source, bitmap);
        else if (_interactionPreview is { } preview) SetDisplayedBitmap(preview);
    }

    private void ApplyViewport()
    {
        if (!(_isZoomInteracting && _keepZoomStartImage) && _displaySource is { } source
            && _session?.Mipmaps.Get(source, GetMipmapLevel(source), _currentPage?.Index ?? 0) is { } bitmap)
            DisplayedImage.Source = bitmap;
        // RenderTransformはレイアウトの再計算を避け、パン・ズーム時の負荷を抑える。
        ImageTransform.Matrix = _viewport.ImageToViewMatrix;
        UpdateDetailRegionViewport();
        UpdateSearchHighlights();
        UpdateCropOverlay();
        UpdateBitmapScalingMode();
        ZoomStatusText.Text = _viewport.HasImage
            ? $"{_viewport.Scale:P0}{(_viewport.IsFitMode ? " (Fit)" : "")}" : "—";
        if (!_isPanning)
        {
            ImageViewportCanvas.Cursor = _viewport.HasImage ? Cursors.Hand : Cursors.Arrow;
        }
        _spreadController.ScheduleView(this);
    }

    private void SetDisplayedBitmap(BitmapSource source, BitmapSource? bitmap = null)
    {
        _displaySource = source;
        DisplayedImage.Source = bitmap ?? _session?.Mipmaps.Get(source, GetMipmapLevel(source), _currentPage?.Index ?? 0) ?? source;
        UpdateBitmapScalingMode();
    }

    private double GetDisplayScale()
    {
        var dpi = VisualTreeHelper.GetDpi(this);
        return _viewport.Scale * Math.Max(dpi.DpiScaleX, dpi.DpiScaleY);
    }

    private int GetMipmapLevel(BitmapSource source)
    {
        if (_currentPage is not { } page) return 0;
        return GetMipmapLevel(source, page, GetDisplayScale());
    }

    private static int GetMipmapLevel(BitmapSource source, ImagePage page, double displayScale)
    {
        double scale = displayScale * Math.Min(page.SourceWidth / (double)source.PixelWidth,
            page.SourceHeight / (double)source.PixelHeight);
        return BitmapMipmapCache.RequiredLevel(scale);
    }

    private void UpdateInteractionPreview(BitmapSource source, BitmapSource bitmap)
    {
        // TIFF以外も、最初の全体表示で作った軽い段階画像を操作用プレビューとして使う。
        if (_viewport.IsFitMode && _currentPage?.Bitmap == source && _session is { } session
            && !ImageLoader.IsTiff(session.Path)) _interactionPreview = bitmap;
    }

    private static bool HasEnoughResolution(BitmapSource bitmap, Size size) =>
        bitmap.PixelWidth >= size.Width - 1 && bitmap.PixelHeight >= size.Height - 1;

    internal void UpdateBitmapScalingMode()
    {
        UpdateDetailRegionScalingMode();
        if (DisplayedImage.Source is not BitmapSource bitmap) return;
        // WPFの表示寸法をDPIで画面の画素数に換算し、表示中のBitmapに対する倍率を求める。
        var dpi = VisualTreeHelper.GetDpi(this);
        double scaleX = DisplayedImage.Width * _viewport.Scale * dpi.DpiScaleX / bitmap.PixelWidth;
        double scaleY = DisplayedImage.Height * _viewport.Scale * dpi.DpiScaleY / bitmap.PixelHeight;
        bool isMipmap = _displaySource is { } source && !ReferenceEquals(source, bitmap);
        RenderOptions.SetBitmapScalingMode(DisplayedImage, GetBitmapScalingMode(Math.Min(scaleX, scaleY), isMipmap));
    }

    private BitmapScalingMode GetBitmapScalingMode(double scale, bool isMipmap = false)
    {
        if (scale < ViewerSettings.BitmapSmoothScaleThreshold)
            return _isInteracting ? BitmapScalingMode.LowQuality : ViewerSettings.IdleDownscaleMode;
        // メインの段階画像は、等倍以上でも切り替え時の滑らかさを保つ。
        if (isMipmap) return _isInteracting ? BitmapScalingMode.LowQuality : BitmapScalingMode.HighQuality;
        return BitmapScalingMode.NearestNeighbor;
    }

    protected override void OnClosed(EventArgs e)
    {
        _isClosed = true;
        ResetTiffOcr();
        CancelPendingDetailRegion();
        RemoveSpreadWindowHook();
        _saveCancellation?.Cancel();
        _diffCancellation?.Cancel();
        _spreadController.Unregister(this);
        ClearCropSelection();
        _detailLoadTimer?.Stop();
        if (_detailLoadTimer is not null) _detailLoadTimer.Tick -= DetailLoadTimer_Tick;
        _detailLoadTimer = null;
        _zoomInteractionTimer?.Stop();
        if (_zoomInteractionTimer is not null) _zoomInteractionTimer.Tick -= ZoomInteractionTimer_Tick;
        _zoomInteractionTimer = null;
        _session?.Cancel();
        _openingSession?.Cancel();
        _directoryImageCache.Dispose();
        CompleteRenderMeasurement("WindowClosedBeforeRenderCallback");
        StopPanning();
        // 閉じた画面の画像・キャッシュへの参照を外し、常駐中も回収できるようにする。
        DisplayedImage.Source = null;
        ClearDisplayedDetailRegion();
        _session = _openingSession = null;
        _currentPage = null;
        _displaySource = _interactionPreview = _currentDetailBitmap = null;
        _directoryImages = DirectoryImageList.Empty;
        if (Application.Current is App app) app.ReleaseClosedWindow(this);
        base.OnClosed(e);
    }
}
