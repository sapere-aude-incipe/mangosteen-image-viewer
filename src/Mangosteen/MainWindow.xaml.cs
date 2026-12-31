using Mangosteen.Caching;
using Mangosteen.Core;
using Mangosteen.Decoding;
using Mangosteen.Editing;
using Mangosteen.Icons;
using Mangosteen.Localization;
using Mangosteen.Navigation;
using Mangosteen.Printing;
using Mangosteen.Shell;
using Mangosteen.Rendering;
using Mangosteen.Rendering.Advanced;
using Mangosteen.Updates;
using Microsoft.VisualBasic.FileIO;
using Microsoft.Win32;
using SkiaSharp;
using SkiaSharp.Views.Desktop;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Interop;
using System.Windows.Threading;
using WpfPoint = System.Windows.Point;

namespace Mangosteen;

internal enum PreloadAggressiveness
{
    Conservative,
    Balanced,
    Aggressive
}

internal readonly record struct PreloadProfile(
    int ForwardCount,
    int BackwardCount,
    int FullPreloadLikelyPathLimit,
    int SmallFullPreloadCount,
    int FullPreloadIdleDelayMilliseconds,
    int LargeFullPreloadLimitAdjustment);

internal readonly record struct WindowPlacement(
    double Left,
    double Top,
    double Width,
    double Height);

internal enum ViewerContentMode
{
    Image,
    GpuLargeImage,
    Model
}

internal enum ViewerKeyboardCommand
{
    None,
    Suppress,
    Open,
    Print,
    Previous,
    Next,
    ActualPixels,
    Fit,
    Delete
}

public partial class MainWindow : Window
{
    private const int BalancedForwardPreloadCount = 50;
    private const int BalancedBackwardPreloadCount = 10;
    private const int BalancedFullPreloadLikelyPathLimit = 4;
    private const int BalancedSmallFullPreloadCount = 5;
    private const long SmallFullPreloadLimitBytes = 128L * ImageMemoryEstimator.Megabyte;
    private const long LargeImageThresholdBytes = 512L * ImageMemoryEstimator.Megabyte;
    private const long AutoFullDecodeLimitBytes = 512L * ImageMemoryEstimator.Megabyte;
    private const long CleanupThresholdBytes = 512L * ImageMemoryEstimator.Megabyte;
    private const int BalancedFullPreloadIdleDelayMilliseconds = 1_200;
    private const int DefaultPreloadBudgetGigabytes = 2;
    private const double DefaultTopChromeHeightDips = 48.0;
    private const double DefaultToolbarHeightDips = 48.0;
    private const int DwmWindowCornerPreferenceAttribute = 33;
    private const int MonitorDefaultToNearest = 2;
    private const int SpiSetDesktopWallpaper = 0x0014;
    private const int SpifUpdateIniFile = 0x0001;
    private const int SpifSendChange = 0x0002;
    private const uint ShopFilePath = 0x00000002;
    private const int WmGetMinMaxInfo = 0x0024;
    private const double EmptyStateMinimumWidth = 280.0;
    private const double EmptyStateMaximumWidth = 500.0;
    private const double EmptyStateHorizontalMargin = 240.0;
    private const double ZoomSliderMinimumValue = 0.0;
    private const double ZoomSliderMaximumValue = 100.0;
    private const double MinimumSliderZoom = 0.0001;
    private const double ActualPixelZoomTolerance = 0.0001;
    private const double InitialWorkAreaCoverage = 0.86;
    private const string MaximizeWindowIconGlyph = "\uE922";
    private const string RestoreWindowIconGlyph = "\uE923";
    private static readonly SKColor LightViewerBackground = new(244, 246, 248);
    private static readonly SKColor DarkViewerBackground = new(33, 33, 33);

    private readonly Lazy<DecoderRegistry> _decoders = new(DecoderRegistry.CreateDefault);
    private readonly ImageNavigator _navigator = new();
    private readonly ViewerState _viewerState = new();
    private readonly DispatcherTimer _animationTimer = new();
    private readonly DispatcherTimer _autoRefreshTimer = new() { Interval = TimeSpan.FromMilliseconds(500) };
    private readonly ImagePreloadCache _fullPreloadCache = new();
    private readonly ImagePreloadCache _previewPreloadCache = new();
    private readonly ModelFilePreloader _modelFilePreloader = new();
    private readonly Lazy<GitHubUpdateService> _updates = new(static () => new GitHubUpdateService());
    private readonly ImageRotationService _rotationService = new();
    private readonly SKPaint _imagePaint = new() { IsAntialias = true };
    private readonly OptionalComponentCatalog _optionalComponents = new();
    private readonly object _preloadWorkerGate = new();
    private readonly object _backgroundFullWarmupGate = new();
    private readonly HashSet<string> _backgroundFullWarmups = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<Task> _backgroundFullWarmupTasks = [];
    private readonly SemaphoreSlim _previewDecodeGate = new(1, 1);
    private readonly SemaphoreSlim _fullDecodeGate = new(1, 1);
    private LoadSession? _loadSession;
    private CancellationTokenSource? _folderIndexCts;
    private CancellationTokenSource? _updateCheckCts;
    private string? _imageStatusText;
    private string? _updateStatusText;
    private CancellationTokenSource? _rotationSaveCts;
    private CancellationTokenSource? _printCts;
    private CancellationTokenSource _preloadCts = new();
    private CancellationTokenSource _backgroundFullWarmupCts = new();
    private Task _preloadWorkerTask = Task.CompletedTask;
    private DecodedImage? _image;
    private int _frameIndex;
    private int _loadGeneration;
    private int _openGeneration;
    private int _fullDecodeTaskCount;
    private int _pendingRotationQuarterTurns;
    private bool _isClosing;
    private bool _isPanning;
    private bool _isCurrentPreviewAwaitingFullResolution;
    private bool _setActualPixelsAfterFullLoad;
    private bool _useSmoothSampling = true;
    private bool _isPreloadEnabled = true;
    private bool _isAutoRefreshEnabled;
    private bool _keepReadyInBackground = true;
    private bool _isModelGridAtWorldOrigin;
    private bool _isUpdatingZoomSlider;
    private bool _isUpdatingZoomText;
    private bool _isZoomTextDirty;
    private bool _isDarkMode = true;
    private bool _isAutoRefreshReloading;
    private bool _isApplyingRotation;
    private bool _isNavigating;
    private bool _isPrinting;
    private bool _exitRequested;
    private bool _isBackgroundWarmup;
    private bool _activationRequestedDuringWarmup;
    private int _preloadBudgetGigabytes = DefaultPreloadBudgetGigabytes;
    private PreloadAggressiveness _preloadAggressiveness = PreloadAggressiveness.Balanced;
    private SKColor _viewerBackgroundColor = DarkViewerBackground;
    private SKPoint _lastPanPoint;
    private HwndSource? _hwndSource;
    private FileSystemWatcher? _autoRefreshWatcher;
    private string? _autoRefreshPath;
    private ToolbarIconKind? _actualPixelsIconKind;
    private Brush? _actualPixelsIconBrush;
    private bool? _actualPixelsIconEnabled;
    private NativeGlHost? _gpuGlHost;
    private NativeGlHost? _modelGlHost;
    private GpuLargeImageRenderer? _gpuLargeImageRenderer;
    private string? _gpuFailurePath;
    private F3dModelRenderer? _modelRenderer;
    private bool? _isGpuLargeImageRenderingEnabled;
    private CancellationTokenSource? _modelStatisticsCts;
    private long _lastImagePaintTimestamp;
    private bool _isNativeInputFlushQueued;
    private double _pendingOrbitX;
    private double _pendingOrbitY;
    private double _pendingModelZoom = 1;
    private long _lastRelativeNavigationTimestamp;
    private bool _isRapidNavigation;
    private DispatcherTimer? _qualityRepaintTimer;
    private DispatcherTimer? _modelLoadProgressTimer;
    private bool _isModelLoadProgressVisible;
    private ModelStatistics? _modelStatistics;
    private ViewerContentMode _contentMode;
    private bool _isNativePointerDown;
    private NativePointerEvent _lastNativePointer;

    private DecoderRegistry Decoders => _decoders.Value;

    private GitHubUpdateService Updates => _updates.Value;

    public MainWindow()
        : this(AppSettings.Load())
    {
    }

    internal MainWindow(AppSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        StartupDiagnostics.Mark("window.ctor.begin");
        InitializeComponent();
        StartupDiagnostics.Mark("window.initialize_component.end");
        ContentRendered += Window_ContentRendered;
        ApplyInitialWindowPlacement();
        StartupDiagnostics.Mark("window.initial_placement_applied");
        StartupDiagnostics.Mark("window.settings_loaded");
        ApplySettings(settings);
        StartupDiagnostics.Mark("window.settings_applied");
        ApplyLocalization();
        StartupDiagnostics.Mark("window.localization_applied");
        UpdateViewport();
        UpdateNavigationButtons();
        ApplyPreloadCacheBudget();
        UpdateActualPixelsIcon();
        UpdateToolbarDensity();
        UpdateMaximizeRestoreButton();

        Deactivated += CloseZoomPopup;
        LocationChanged += CloseZoomPopup;
        SizeChanged += CloseZoomPopup;
        _animationTimer.Tick += AnimationTimer_Tick;
        _autoRefreshTimer.Tick += AutoRefreshTimer_Tick;
        StartupDiagnostics.Mark("window.ctor.end");
    }

    private void ApplyInitialWindowPlacement()
    {
        var workArea = SystemParameters.WorkArea;
        var placement = CalculateInitialWindowPlacement(
            workArea.Left,
            workArea.Top,
            workArea.Width,
            workArea.Height,
            MinWidth,
            MinHeight,
            Width,
            Height);

        WindowStartupLocation = WindowStartupLocation.Manual;
        Width = placement.Width;
        Height = placement.Height;
        Left = placement.Left;
        Top = placement.Top;
    }

    private void ApplySettings(AppSettings settings)
    {
        _useSmoothSampling = settings.UseSmoothSampling;
        _isPreloadEnabled = settings.IsPreloadEnabled;
        _isAutoRefreshEnabled = settings.IsAutoRefreshEnabled;
        _keepReadyInBackground = settings.KeepReadyInBackground;
        _isModelGridAtWorldOrigin = settings.IsModelGridAtWorldOrigin;
        _isGpuLargeImageRenderingEnabled = settings.IsGpuLargeImageRenderingEnabled;
        _preloadBudgetGigabytes = Math.Clamp(settings.PreloadBudgetGigabytes, 1, 15);
        _preloadAggressiveness = settings.PreloadAggressiveness;
        if (settings.IsDarkMode == _isDarkMode)
        {
            DarkModeMenuItem.IsChecked = _isDarkMode;
            DarkModeMenuItem.ToolTip = _isDarkMode
                ? LocalizedText.Get(LocalizedText.UseLightMode)
                : LocalizedText.Get(LocalizedText.UseDarkMode);
            UpdateToolbarIcons();
        }
        else
        {
            ApplyTheme(settings.IsDarkMode);
        }
    }

    private void SaveSettings()
    {
        new AppSettings
        {
            IsDarkMode = _isDarkMode,
            UseSmoothSampling = _useSmoothSampling,
            IsPreloadEnabled = _isPreloadEnabled,
            IsAutoRefreshEnabled = _isAutoRefreshEnabled,
            KeepReadyInBackground = _keepReadyInBackground,
            IsModelGridAtWorldOrigin = _isModelGridAtWorldOrigin,
            IsGpuLargeImageRenderingEnabled = _isGpuLargeImageRenderingEnabled,
            PreloadBudgetGigabytes = _preloadBudgetGigabytes,
            PreloadAggressiveness = _preloadAggressiveness
        }.Save();
    }

    private void ApplyLocalization()
    {
        UpdateWindowTitle(_navigator.CurrentPath is null ? null : Path.GetFileName(_navigator.CurrentPath));
        UpdateModelStatisticsText();
        FileMenuItem.Header = LocalizedText.Get(LocalizedText.FileMenu);
        OpenMenuItem.Header = LocalizedText.Get(LocalizedText.OpenCommand);
        PrintMenuItem.Header = LocalizedText.Get(LocalizedText.PrintCommand);
        DeleteMenuItem.Header = LocalizedText.Get(LocalizedText.DeleteImage);
        ExitMenuItem.Header = LocalizedText.Get(LocalizedText.Exit);
        OptionsMenuItem.Header = LocalizedText.Get(LocalizedText.OptionsMenu);
        HelpMenuItem.Header = LocalizedText.Get(LocalizedText.HelpMenu);
        CheckForUpdatesMenuItem.Header = LocalizedText.Get(LocalizedText.CheckForUpdates);
        var cancelUpdateText = LocalizedText.Get(LocalizedText.CancelUpdate);
        CancelUpdateButton.Content = cancelUpdateText;
        AutomationProperties.SetName(CancelUpdateButton, cancelUpdateText);
        SamplingMenuItem.Header = LocalizedText.Get(LocalizedText.Upscaling);
        SmoothSamplingMenuItem.Header = LocalizedText.Get(LocalizedText.Smooth);
        NearestSamplingMenuItem.Header = LocalizedText.Get(LocalizedText.Nearest);
        PreloadEnabledMenuItem.Header = LocalizedText.Get(LocalizedText.PreloadNearbyImages);
        PreloadMemoryBudgetMenuItem.Header = LocalizedText.Get(LocalizedText.PreloadMemoryBudget);
        PreloadAggressivenessMenuItem.Header = LocalizedText.Get(LocalizedText.PreloadAggressiveness);
        PerformanceMenuItem.Header = LocalizedText.Get(LocalizedText.Performance);
        ConservativePreloadMenuItem.Header = LocalizedText.Get(LocalizedText.Conservative);
        BalancedPreloadMenuItem.Header = LocalizedText.Get(LocalizedText.Balanced);
        AggressivePreloadMenuItem.Header = LocalizedText.Get(LocalizedText.Aggressive);
        AutoRefreshMenuItem.Header = LocalizedText.Get(LocalizedText.AutoRefreshCurrentImage);
        KeepReadyInBackgroundMenuItem.Header = LocalizedText.Get(LocalizedText.KeepReadyInBackground);
        GpuLargeImagesMenuItem.Header = LocalizedText.Get(LocalizedText.GpuLargeImages);
        GpuLargeImagesMenuItem.ToolTip = LocalizedText.Get(LocalizedText.GpuLargeImagesTooltip);
        ModelViewMenuItem.Header = LocalizedText.Get(LocalizedText.ModelView);
        ModelGridAtWorldOriginMenuItem.Header = LocalizedText.Get(LocalizedText.ModelGridAtWorldOrigin);
        ModelGridAtWorldOriginMenuItem.ToolTip = LocalizedText.Get(LocalizedText.ModelGridAtWorldOriginTooltip);
        DarkModeMenuItem.Header = LocalizedText.Get(LocalizedText.ToggleDarkMode);
        OptionsHelpMenuItem.Header = LocalizedText.Get(LocalizedText.OptionsHelp);
        SamplingMenuItem.ToolTip = LocalizedText.Get(LocalizedText.UpscalingTooltip);
        SmoothSamplingMenuItem.ToolTip = LocalizedText.Get(LocalizedText.SmoothUpscalingTooltip);
        NearestSamplingMenuItem.ToolTip = LocalizedText.Get(LocalizedText.NearestUpscalingTooltip);
        PreloadEnabledMenuItem.ToolTip = LocalizedText.Get(LocalizedText.PreloadNearbyImagesTooltip);
        PreloadMemoryBudgetMenuItem.ToolTip = LocalizedText.Get(LocalizedText.PreloadMemoryBudgetTooltip);
        PreloadAggressivenessMenuItem.ToolTip = LocalizedText.Get(LocalizedText.PreloadAggressivenessTooltip);
        AutoRefreshMenuItem.ToolTip = LocalizedText.Get(LocalizedText.AutoRefreshCurrentImageTooltip);
        KeepReadyInBackgroundMenuItem.ToolTip = LocalizedText.Get(LocalizedText.KeepReadyInBackgroundTooltip);
        ConservativePreloadMenuItem.ToolTip = LocalizedText.Get(LocalizedText.ConservativePreloadTooltip);
        BalancedPreloadMenuItem.ToolTip = LocalizedText.Get(LocalizedText.BalancedPreloadTooltip);
        AggressivePreloadMenuItem.ToolTip = LocalizedText.Get(LocalizedText.AggressivePreloadTooltip);
        CheckForUpdatesMenuItem.ToolTip = LocalizedText.Get(LocalizedText.CheckForUpdatesTooltip);
        OptionsHelpMenuItem.ToolTip = LocalizedText.Get(LocalizedText.OptionsHelpTooltip);
        foreach (var item in PreloadMemoryBudgetMenuItem.Items.OfType<MenuItem>())
        {
            item.ToolTip = LocalizedText.Get(LocalizedText.PreloadMemoryBudgetOptionTooltip);
        }

        if (_image is null)
        {
            ShowStatus(LocalizedText.Get(LocalizedText.NoImage));
        }
        UpdateStatusOverlayOpenState();

        PreviewOnlyText.Text = LocalizedText.Get(LocalizedText.PreviewOnly);
        DarkModeMenuItem.ToolTip = DarkModeMenuItem.IsChecked
            ? LocalizedText.Get(LocalizedText.UseLightMode)
            : LocalizedText.Get(LocalizedText.UseDarkMode);
        var previousImageText = LocalizedText.Get(LocalizedText.PreviousImage);
        var nextImageText = LocalizedText.Get(LocalizedText.NextImage);
        var actualPixelsText = LocalizedText.Get(LocalizedText.ToggleActualPixels);
        var zoomText = LocalizedText.Get(LocalizedText.Zoom);
        var showInFolderText = LocalizedText.Get(LocalizedText.ShowImageInFolder);
        var deleteImageText = LocalizedText.Get(LocalizedText.DeleteImage);
        var rotateLeftText = LocalizedText.Get(LocalizedText.RotateLeft);
        var rotateRightText = LocalizedText.Get(LocalizedText.RotateRight);
        ActualPixelsButton.ToolTip = $"{actualPixelsText} (1 / F)";
        ZoomPopupButton.ToolTip = zoomText;
        ShowInFolderButton.ToolTip = showInFolderText;
        RotateLeftButton.ToolTip = rotateLeftText;
        RotateRightButton.ToolTip = rotateRightText;
        ResetRotationButton.Content = LocalizedText.Get(LocalizedText.ResetRotation);
        ApplyRotationButton.Content = LocalizedText.Get(LocalizedText.ApplyRotation);
        AutomationProperties.SetName(PreviousButton, previousImageText);
        AutomationProperties.SetName(NextButton, nextImageText);
        AutomationProperties.SetName(ActualPixelsButton, actualPixelsText);
        AutomationProperties.SetName(ZoomPopupButton, zoomText);
        AutomationProperties.SetName(ShowInFolderButton, showInFolderText);
        AutomationProperties.SetName(DeleteButton, deleteImageText);
        AutomationProperties.SetName(RotateLeftButton, rotateLeftText);
        AutomationProperties.SetName(RotateRightButton, rotateRightText);
        AutomationProperties.SetName(ResetRotationButton, LocalizedText.Get(LocalizedText.ResetRotation));
        AutomationProperties.SetName(ApplyRotationButton, LocalizedText.Get(LocalizedText.ApplyRotation));
        ContextOpenWithMenuItem.Header = LocalizedText.Get(LocalizedText.OpenWith);
        ContextSetDesktopBackgroundMenuItem.Header = LocalizedText.Get(LocalizedText.SetAsDesktopBackground);
        ContextOpenFileLocationMenuItem.Header = LocalizedText.Get(LocalizedText.OpenFileLocation);
        ContextCopyMenuItem.Header = LocalizedText.Get(LocalizedText.Copy);
        ContextDeleteMenuItem.Header = LocalizedText.Get(LocalizedText.DeleteImage);
        ContextPropertiesMenuItem.Header = LocalizedText.Get(LocalizedText.Properties);
        ZoomText.ToolTip = zoomText;
        AutomationProperties.SetName(ZoomText, zoomText);
        ZoomSlider.ToolTip = zoomText;
        AutomationProperties.SetName(ZoomSlider, zoomText);
        OpenMenuItem.InputGestureText = "Ctrl+O";
        PrintMenuItem.InputGestureText = "Ctrl+P";
        DeleteMenuItem.InputGestureText = "Del";
        ContextDeleteMenuItem.InputGestureText = "Del";
        UpdateSettingsMenuChecks();
        UpdateZoomText();
        UpdateRotationControls();
        UpdateDisabledToolbarTooltips();
        UpdateMaximizeRestoreButton();
        MinimizeButton.ToolTip = LocalizedText.Get(LocalizedText.MinimizeWindow);
        CloseWindowButton.ToolTip = LocalizedText.Get(LocalizedText.CloseWindow);
        AutomationProperties.SetName(MinimizeButton, LocalizedText.Get(LocalizedText.MinimizeWindow));
        AutomationProperties.SetName(CloseWindowButton, LocalizedText.Get(LocalizedText.CloseWindow));
    }

    private void OptionsHelpMenuItem_Click(object sender, RoutedEventArgs e)
    {
        MessageBox.Show(
            this,
            LocalizedText.Get(LocalizedText.OptionsHelpDialogText),
            LocalizedText.Get(LocalizedText.OptionsHelpDialogTitle),
            MessageBoxButton.OK,
            MessageBoxImage.Information);
    }

    private async void CheckForUpdatesMenuItem_Click(object sender, RoutedEventArgs e)
    {
        if (_updateCheckCts is not null)
        {
            return;
        }

        var currentVersion = GetCurrentReleaseVersion();
        var updateCheckCts = new CancellationTokenSource();
        _updateCheckCts = updateCheckCts;
        CheckForUpdatesMenuItem.IsEnabled = false;

        try
        {
            ShowUpdateStatus(LocalizedText.Get(LocalizedText.CheckingForUpdates));
            var update = await Updates.CheckLatestReleaseAsync(currentVersion, updateCheckCts.Token);
            if (!update.IsUpdateAvailable)
            {
                MessageBox.Show(
                    this,
                    LocalizedText.Format(LocalizedText.NoUpdatesAvailableFormat, currentVersion),
                    LocalizedText.Get(LocalizedText.UpdatesDialogTitle),
                    MessageBoxButton.OK,
                    MessageBoxImage.Information);
                return;
            }

            if (!IsInstalledBuild())
            {
                var portableChoice = MessageBox.Show(
                    this,
                    LocalizedText.Format(
                        LocalizedText.UpdateAvailablePortableFormat,
                        update.LatestVersion,
                        update.CurrentVersion),
                    LocalizedText.Get(LocalizedText.UpdatesDialogTitle),
                    MessageBoxButton.YesNo,
                    MessageBoxImage.Information);

                if (portableChoice == MessageBoxResult.Yes)
                {
                    OpenExternalUrl(update.ReleasePageUrl);
                }

                return;
            }

            if (update.InstallerAsset is null)
            {
                MessageBox.Show(
                    this,
                    LocalizedText.Get(LocalizedText.UpdateInstallerMissing),
                    LocalizedText.Get(LocalizedText.UpdatesDialogTitle),
                    MessageBoxButton.OK,
                    MessageBoxImage.Warning);
                OpenExternalUrl(update.ReleasePageUrl);
                return;
            }

            var installedChoice = MessageBox.Show(
                this,
                LocalizedText.Format(
                    LocalizedText.UpdateAvailableInstalledFormat,
                    update.LatestVersion,
                    update.CurrentVersion),
                LocalizedText.Get(LocalizedText.UpdatesDialogTitle),
                MessageBoxButton.YesNo,
                MessageBoxImage.Information);

            if (installedChoice != MessageBoxResult.Yes)
            {
                return;
            }

            ShowUpdateStatus(LocalizedText.Get(LocalizedText.DownloadingUpdate));
            CancelUpdateButton.IsEnabled = true;
            ShowUpdateDownloadProgress(default);
            var isDownloadActive = true;
            var progress = new Progress<UpdateDownloadProgress>(value =>
            {
                if (isDownloadActive)
                {
                    ShowUpdateDownloadProgress(value);
                }
            });

            string installerPath;
            try
            {
                installerPath = await Updates.DownloadInstallerAsync(
                    update,
                    GetUpdateDownloadDirectory(update.LatestVersion),
                    progress,
                    updateCheckCts.Token);
            }
            finally
            {
                isDownloadActive = false;
            }

            updateCheckCts.Token.ThrowIfCancellationRequested();
            ShowUpdateStatus(LocalizedText.Get(LocalizedText.StartingInstaller));
            Process.Start(new ProcessStartInfo(installerPath)
            {
                UseShellExecute = true
            });
            RequestApplicationExit();
        }
        catch (OperationCanceledException) when (_isClosing || updateCheckCts.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            TraceBackgroundError("Failed to check for updates", ex);
            MessageBox.Show(
                this,
                LocalizedText.Format(LocalizedText.UpdateCheckFailedFormat, ex.Message),
                LocalizedText.Get(LocalizedText.UpdatesDialogTitle),
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
        }
        finally
        {
            if (ReferenceEquals(_updateCheckCts, updateCheckCts))
            {
                _updateCheckCts = null;
            }

            updateCheckCts.Dispose();
            if (!_isClosing)
            {
                RestoreStatusAfterUpdateCheck();
                CheckForUpdatesMenuItem.IsEnabled = true;
            }
        }
    }

    private void CancelUpdateButton_Click(object sender, RoutedEventArgs e)
    {
        if (_updateCheckCts is null || _updateCheckCts.IsCancellationRequested)
        {
            return;
        }

        CancelUpdateButton.IsEnabled = false;
        _updateCheckCts.Cancel();
    }

    private void UpdateWindowTitle(string? fileName = null)
    {
        var appTitle = LocalizedText.Get(LocalizedText.AppTitle);
        var hasFileName = !string.IsNullOrWhiteSpace(fileName);
        var chromeTitle = hasFileName ? fileName! : appTitle;
        Title = hasFileName ? $"{fileName} - {appTitle}" : appTitle;
        ChromeTitleText.Text = chromeTitle;
        ChromeTitleText.ToolTip = Title;
    }

    public async Task OpenPathAsync(string path)
    {
        _rotationSaveCts?.Cancel();
        _printCts?.Cancel();
        StartupDiagnostics.Mark("open_path.begin", Path.GetFileName(path));
        if (_isClosing)
        {
            return;
        }

        if (!File.Exists(path))
        {
            ClearForMissingFile();
            ShowStatus(LocalizedText.Format(LocalizedText.FileNotFoundFormat, path));
            return;
        }

        var fullPath = Path.GetFullPath(path);
        DiscardPendingRotation(refitImage: false);
        var openGeneration = ++_openGeneration;
        _navigator.LoadSingle(fullPath);
        StartupDiagnostics.Mark("open_path.navigator_loaded", Path.GetFileName(fullPath));
        CancelPreloadWorker();
        CancelFolderIndexing();
        CancelBackgroundFullWarmups();
        ClearPreloadCaches();
        UpdateNavigationButtons();
        await LoadCurrentImageAsync(fitToWindow: true);
        QueueFolderIndexingAfterFirstPreview(fullPath, openGeneration);
        StartupDiagnostics.Mark("open_path.end", Path.GetFileName(fullPath));
    }

    public void ReportError(string message)
    {
        if (_isClosing)
        {
            return;
        }

        ShowStatus(string.IsNullOrWhiteSpace(message) ? LocalizedText.Get(LocalizedText.UnexpectedError) : message);
    }

    internal async Task WarmForBackgroundAsync()
    {
        if (_isClosing)
        {
            return;
        }

        _isBackgroundWarmup = true;
        _activationRequestedDuringWarmup = false;
        ShowActivated = false;
        ShowInTaskbar = false;
        Opacity = 0;
        IsHitTestVisible = false;
        Show();

        try
        {
            await Dispatcher.InvokeAsync(static () => { }, DispatcherPriority.ContextIdle);
        }
        finally
        {
            _isBackgroundWarmup = false;
            IsHitTestVisible = true;
            Opacity = 1;
            ShowActivated = true;

            if (_activationRequestedDuringWarmup)
            {
                ShowInTaskbar = true;
                BringWindowToForeground();
            }
            else
            {
                Hide();
                ShowInTaskbar = false;
            }

            PrimeDecodersInBackground();
        }
    }

    /// <summary>
    /// The ready shell otherwise loads the decoder stack (libvips' native DLLs and init) on the
    /// first image after login. Do it once the shell is idle, never on the startup path.
    /// </summary>
    private void PrimeDecodersInBackground()
    {
        _ = Task.Run(() =>
        {
            try
            {
                _ = _decoders.Value;
                _ = NetVips.NetVips.Version(0);
            }
            catch (Exception ex)
            {
                // A decoder that fails here will report its error on first real use.
                TraceBackgroundError("Decoder warm-up failed", ex);
            }
        });
    }

    internal async Task HandleActivationAsync(AppActivationRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (request.RequestShutdown)
        {
            RequestApplicationExit();
            return;
        }

        if (!request.Activate || _isClosing)
        {
            return;
        }

        _activationRequestedDuringWarmup = true;
        IsHitTestVisible = true;
        Opacity = 1;
        ShowInTaskbar = true;
        if (!IsVisible)
        {
            Show();
        }

        if (WindowState == WindowState.Minimized)
        {
            WindowState = WindowState.Normal;
        }

        BringWindowToForeground();
        if (!string.IsNullOrWhiteSpace(request.FilePath))
        {
            await OpenPathAsync(request.FilePath);
            BringWindowToForeground();
        }
    }

    internal event EventHandler? ApplicationExitStarting;

    internal void RequestApplicationExit()
    {
        if (_exitRequested)
        {
            return;
        }

        _exitRequested = true;
        NotifyApplicationExitStarting();
        Application.Current.Shutdown();
    }

    private void NotifyApplicationExitStarting()
    {
        var handler = ApplicationExitStarting;
        ApplicationExitStarting = null;
        handler?.Invoke(this, EventArgs.Empty);
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        var dispatcherIsShuttingDown = Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished;
        if (ShouldHideOnClose(_keepReadyInBackground, _exitRequested, dispatcherIsShuttingDown))
        {
            e.Cancel = true;
            EnterBackgroundMode();
            return;
        }

        base.OnClosing(e);
        if (!e.Cancel)
        {
            NotifyApplicationExitStarting();
        }
    }

    protected override void OnClosed(EventArgs e)
    {
        _isClosing = true;
        SaveSettings();
        _autoRefreshTimer.Stop();
        _autoRefreshTimer.Tick -= AutoRefreshTimer_Tick;
        DisposeAutoRefreshWatcher();
        _animationTimer.Stop();
        _animationTimer.Tick -= AnimationTimer_Tick;
        StopPanning();
        _loadSession?.CancelAndDisposeWhenInactive();
        _loadSession = null;
        _modelStatisticsCts?.Cancel();
        CancelUpdateCheck();
        _printCts?.Cancel();
        _rotationSaveCts?.Cancel();
        _rotationSaveCts = null;
        CancelFolderIndexing();
        CancelPreloadWorker(replaceToken: false);
        CancelBackgroundFullWarmups(replaceToken: false);
        _fullPreloadCache.Dispose();
        _previewPreloadCache.Dispose();
        _image?.Dispose();
        _image = null;
        _imagePaint.Dispose();
        _gpuLargeImageRenderer?.Dispose();
        _gpuLargeImageRenderer = null;
        var modelRendererDisposed = _modelRenderer?.TryDisposeWithoutBlocking() ?? true;
        _modelRenderer = null;
        DisposeNativeGlHost(ref _gpuGlHost);
        if (modelRendererDisposed)
        {
            DisposeNativeGlHost(ref _modelGlHost);
        }
        else
        {
            _modelGlHost?.AbandonForProcessShutdown();
            _modelGlHost = null;
        }
        if (_decoders.IsValueCreated)
        {
            _decoders.Value.Dispose();
        }

        if (_updates.IsValueCreated)
        {
            _updates.Value.Dispose();
        }
        base.OnClosed(e);
    }

    internal static bool ShouldHideOnClose(
        bool keepReadyInBackground,
        bool exitRequested,
        bool dispatcherIsShuttingDown)
    {
        return keepReadyInBackground && !exitRequested && !dispatcherIsShuttingDown;
    }

    private void EnterBackgroundMode()
    {
        if (_isClosing || _isBackgroundWarmup)
        {
            return;
        }

        ZoomPopup.IsOpen = false;
        DiscardPendingRotation(refitImage: false);
        _rotationSaveCts?.Cancel();
        _printCts?.Cancel();
        ClearForMissingFile();
        ShowStatus(LocalizedText.Get(LocalizedText.NoImage));
        Hide();
        ShowInTaskbar = false;
    }

    private void BringWindowToForeground()
    {
        _ = Activate();
        Focus();
        var handle = new WindowInteropHelper(this).Handle;
        if (handle != nint.Zero)
        {
            _ = SetForegroundWindow(handle);
        }
    }

    private async Task LoadCurrentImageAsync(bool fitToWindow)
    {
        StartupDiagnostics.Mark("load_current.begin", Path.GetFileName(_navigator.CurrentPath ?? string.Empty));
        if (_isClosing)
        {
            return;
        }

        var path = _navigator.CurrentPath;
        if (path is null) return;

        if (ShouldUseModelViewer(path))
        {
            StartupDiagnostics.Mark("model.route", Path.GetFileName(path));
            await LoadCurrentModelAsync(path);
            return;
        }

        StopCurrentImageInteraction();
        CloseAdvancedContent();
        ShowImageSurface();
        CancelBackgroundFullWarmups();
        var generation = ++_loadGeneration;
        _isCurrentPreviewAwaitingFullResolution = false;
        _setActualPixelsAfterFullLoad = false;
        var session = StartLoadSession(generation);
        var token = session.Token;
        CancelPreloadWorker();
        var preloaded = TryTakePreload(path);
        StartupDiagnostics.Mark(preloaded is null ? "load_current.preload_miss" : "load_current.preload_hit", Path.GetFileName(path));

        UpdateNavigationButtons();
        if (preloaded is null)
        {
            ShowStatus(LocalizedText.Get(LocalizedText.Loading));
        }
        UpdateWindowTitle(Path.GetFileName(path));

        try
        {
            if (preloaded is not null)
            {
                if (generation != _loadGeneration || token.IsCancellationRequested)
                {
                    preloaded.Dispose();
                    return;
                }

                SetImage(preloaded, fitToWindow);
                StartupDiagnostics.Mark("load_current.preloaded_set_image", Path.GetFileName(path));
                if (await TryActivateGpuLargeImageAsync(preloaded, path, token))
                {
                    ScheduleSmartPreloads(allowFullPreloads: false);
                }
                else
                {
                    HandleDisplayedImageLoadState(preloaded, path, session);
                }

                return;
            }

            StartupDiagnostics.Mark("load_current.preview_decode.begin", Path.GetFileName(path));
            var preview = await DecodePreviewExclusiveAsync(path, GetViewportPixelSize(), session);
            StartupDiagnostics.Mark("load_current.preview_decode.end", Path.GetFileName(path));
            if (preview is null)
            {
                return;
            }

            SetImage(preview, fitToWindow);
            StartupDiagnostics.Mark("load_current.preview_set_image", $"{Path.GetFileName(path)} full={preview.IsFullResolution}");
            if (await TryActivateGpuLargeImageAsync(preview, path, token))
            {
                ScheduleSmartPreloads(allowFullPreloads: false);
            }
            else
            {
                HandleDisplayedImageLoadState(preview, path, session);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            if (BackgroundExceptionPolicy.IsExpectedShutdownOrCancellation(ex, _isClosing, token))
            {
                return;
            }

            if (IsCurrentLoad(generation, token))
            {
                ClearImage();
                ShowStatus(GetLoadFailureMessage(path, ex));
            }
        }
        finally
        {
            session.Release();
            StartupDiagnostics.Mark("load_current.end", Path.GetFileName(path));
        }
    }

    private bool ShouldUseModelViewer(string path)
    {
        return ModelFileExtensions.IsSupported(path) &&
            _optionalComponents.IsInstalled(OptionalComponentKind.ModelViewer);
    }

    private static string GetLoadFailureMessage(string path, Exception error)
    {
        if (error is NotSupportedException)
        {
            // Decoders reject missing files as unsupported, e.g. after a delete outside the app.
            if (!File.Exists(path)) return LocalizedText.Format(LocalizedText.FileNotFoundFormat, path);
            // Without the optional 3D component, model files fall through to the image decoders.
            if (ModelFileExtensions.IsSupported(path)) return LocalizedText.Get(LocalizedText.ModelViewerNotInstalled);
        }

        return error.Message;
    }

    internal const long LargeModelFileBytes = 256L * 1024 * 1024;

    private static bool IsLargeModelFile(string path)
    {
        try
        {
            return new FileInfo(path).Length >= LargeModelFileBytes;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return false;
        }
    }

    private void StartModelStatistics(string path, int generation, ModelReadCounter readCounter)
    {
        ClearModelStatistics();
        var cts = new CancellationTokenSource();
        _modelStatisticsCts = cts;
        _ = LoadModelStatisticsAsync(path, generation, cts, readCounter);
    }

    private async Task LoadModelStatisticsAsync(string path, int generation, CancellationTokenSource cts, ModelReadCounter readCounter)
    {
        var token = cts.Token;
        try
        {
            var statistics = await Task.Run(() => ModelStatisticsReader.TryRead(path, token, readCounter), token);
            if (statistics is null || _isClosing || token.IsCancellationRequested || generation != _loadGeneration) return;
            _modelStatistics = statistics;
            UpdateModelStatisticsText();
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            TraceBackgroundError("Model statistics failed", ex);
        }
        finally
        {
            if (ReferenceEquals(_modelStatisticsCts, cts)) _modelStatisticsCts = null;
            cts.Dispose();
        }
    }

    private void StartModelLoadProgress(string path, int generation, ModelReadCounter readCounter)
    {
        StopModelLoadProgress();
        long fileBytes;
        try
        {
            fileBytes = new FileInfo(path).Length;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return;
        }

        if (fileBytes < ModelLoadProgress.MinimumFileBytes ||
            ModelLoadProgress.TryGetProcessBytesRead() is not { } readsAtStart)
        {
            return;
        }

        var shownFraction = 0d;
        var timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(250) };
        timer.Tick += (_, _) =>
        {
            if (_isClosing || generation != _loadGeneration || !ReferenceEquals(timer, _modelLoadProgressTimer) ||
                ModelLoadProgress.TryGetProcessBytesRead() is not { } readsNow)
            {
                return;
            }

            var progress = ModelLoadProgress.Estimate(readsAtStart, readsNow, readCounter.BytesRead, fileBytes);
            // Other reads can only inflate the estimate briefly; never move the bar backwards.
            shownFraction = Math.Max(shownFraction, progress.Fraction);
            if (new ModelLoadProgress((long)(shownFraction * fileBytes), fileBytes).IsPreparing)
            {
                ShowStatus(LocalizedText.Get(LocalizedText.PreparingModel));
                ModelLoadProgressBar.IsIndeterminate = true;
            }
            else
            {
                ShowStatus(LocalizedText.Format(
                    LocalizedText.ModelLoadingProgressFormat,
                    (int)Math.Floor(shownFraction * 100),
                    FormatMegabytes((long)(shownFraction * fileBytes)),
                    FormatMegabytes(fileBytes)));
                ModelLoadProgressBar.IsIndeterminate = false;
                ModelLoadProgressBar.Value = shownFraction;
            }

            _isModelLoadProgressVisible = true;
            RefreshStatusOverlay();
        };
        _modelLoadProgressTimer = timer;
        timer.Start();
    }

    private static string FormatMegabytes(long bytes)
    {
        return (bytes / (1024d * 1024)).ToString("N0", CultureInfo.CurrentCulture) + " MB";
    }

    private void StopModelLoadProgress()
    {
        _modelLoadProgressTimer?.Stop();
        _modelLoadProgressTimer = null;
        if (!_isModelLoadProgressVisible) return;
        _isModelLoadProgressVisible = false;
        ModelLoadProgressBar.IsIndeterminate = false;
        ModelLoadProgressBar.Value = 0;
        RefreshStatusOverlay();
    }

    private void ClearModelStatistics()
    {
        _modelStatisticsCts?.Cancel();
        _modelStatisticsCts = null;
        _modelStatistics = null;
        UpdateModelStatisticsText();
    }

    private void UpdateModelStatisticsText()
    {
        var text = FormatModelStatistics(_modelStatistics, CultureInfo.CurrentUICulture);
        ModelStatisticsText.Text = text;
        ModelStatisticsText.ToolTip = text;
        ModelStatisticsText.Visibility = text is null ? Visibility.Collapsed : Visibility.Visible;
    }

    internal static string? FormatModelStatistics(ModelStatistics? statistics, CultureInfo culture)
    {
        if (statistics is not { } value) return null;
        var faces = value.Faces.ToString("N0", culture);
        return value.Vertices is { } vertices
            ? string.Format(culture, LocalizedText.Get(LocalizedText.ModelStatisticsFormat, culture), vertices.ToString("N0", culture), faces)
            : string.Format(culture, LocalizedText.Get(LocalizedText.ModelFacesFormat, culture), faces);
    }

    private async Task LoadCurrentModelAsync(string path)
    {
        StartupDiagnostics.Mark("model.load.begin", Path.GetFileName(path));
        StopCurrentImageInteraction();
        CancelBackgroundFullWarmups();
        CancelPreloadWorker();
        CloseAdvancedContent();
        ShowImageSurface();
        ClearImage();
        var generation = ++_loadGeneration;
        var session = StartLoadSession(generation);
        var token = session.Token;
        // F3D imports are a single native call with no progress, so say when it may take a while.
        ShowStatus(LocalizedText.Get(IsLargeModelFile(path) ? LocalizedText.LoadingLargeModel : LocalizedText.Loading));
        UpdateWindowTitle(Path.GetFileName(path));
        UpdateNavigationButtons();
        var readCounter = new ModelReadCounter();
        StartModelLoadProgress(path, generation, readCounter);
        StartModelStatistics(path, generation, readCounter);

        try
        {
            var host = EnsureNativeGlHost(ViewerContentMode.Model);
            await Dispatcher.InvokeAsync(UpdateLayout, DispatcherPriority.Loaded, token);
            host.TryRender(() =>
            {
                OpenGl11.Viewport(0, 0, Math.Max(1, host.PixelWidth), Math.Max(1, host.PixelHeight));
                OpenGl11.ClearColor(0.129f, 0.129f, 0.129f, 1f);
                OpenGl11.Clear(OpenGl11.ColorBufferBit | OpenGl11.DepthBufferBit);
            });
            StartupDiagnostics.Mark("model.surface", $"ready={host.IsSurfaceReady} {host.PixelWidth}x{host.PixelHeight}");
            if (!host.IsSurfaceReady)
            {
                throw new InvalidOperationException("The optional 3D rendering surface could not be initialized.");
            }

            if (host.IsSoftwareRenderer)
            {
                // F3D needs OpenGL 3.2; creating its engine on the 1.1 software renderer crashes the process.
                throw new InvalidOperationException("3D viewing needs a graphics driver with OpenGL 3.2. Windows is currently using its basic software renderer.");
            }

            if (_modelRenderer is null)
            {
                _modelRenderer = new F3dModelRenderer(
                    host,
                    _optionalComponents.GetComponentDirectory(OptionalComponentKind.ModelViewer));
                _modelRenderer.RenderingFailed += ModelRenderer_RenderingFailed;
            }
            _modelRenderer.SetGridAtWorldOrigin(_isModelGridAtWorldOrigin);
            await _modelRenderer.OpenAsync(path, _isDarkMode, token);
            StopModelLoadProgress();
            StartupDiagnostics.Mark("model.f3d.opened", Path.GetFileName(path));
            if (!IsCurrentLoad(generation, token) || !_modelRenderer.IsOpen)
            {
                return;
            }

            _contentMode = ViewerContentMode.Model;
            ShowNativeSurface(host);
            UpdateLayout();
            host.ResizeToDips(ViewerSurfaceContainer.ActualWidth, ViewerSurfaceContainer.ActualHeight);
            _modelRenderer.ApplyTheme(_isDarkMode);
            if (!_modelRenderer.IsOpen) return;
            HideStatus();
            HidePreviewOnlyBadge();
            UpdateNavigationButtons();
            StartupDiagnostics.Mark("model.load.end", Path.GetFileName(path));
            ScheduleSmartPreloads(allowFullPreloads: false);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            StartupDiagnostics.Mark("model.load.error", ex.ToString());
            if (IsCurrentLoad(generation, token))
            {
                ClearModelStatistics();
                StopModelLoadProgress();
                ShowImageSurface();
                ShowStatus(ex.Message);
            }
        }
        finally
        {
            if (generation == _loadGeneration) StopModelLoadProgress();
            session.Release();
        }
    }

    private async Task<bool> TryActivateGpuLargeImageAsync(
        DecodedImage image,
        string path,
        CancellationToken token)
    {
        var generation = _loadGeneration;
        // The setting check comes last: its default asks DXGI for the graphics adapters, which
        // should only happen once an image is large enough to need the GPU renderer.
        if (image.FrameCount != 1 ||
            string.Equals(path, _gpuFailurePath, StringComparison.OrdinalIgnoreCase) ||
            !LargeImageClassifier.Classify(image.Metadata, path).UseAdvancedRenderer ||
            !IsGpuLargeImageRenderingEnabled)
        {
            return false;
        }

        try
        {
            var host = EnsureNativeGlHost(ViewerContentMode.GpuLargeImage);
            await Dispatcher.InvokeAsync(UpdateLayout, DispatcherPriority.Loaded, token);
            if (!host.IsSurfaceReady)
            {
                return false;
            }

            if (_gpuLargeImageRenderer is null)
            {
                _gpuLargeImageRenderer = new GpuLargeImageRenderer(host);
                _gpuLargeImageRenderer.RenderingFailed += GpuRenderer_RenderingFailed;
            }
            var activated = await _gpuLargeImageRenderer.OpenAsync(
                path,
                image.Metadata,
                image.Frames[0].Image,
                _viewerState,
                token);
            if (!IsCurrentLoad(generation, token)) throw new OperationCanceledException(token);
            if (!activated)
            {
                return false;
            }

            _contentMode = ViewerContentMode.GpuLargeImage;
            ShowNativeSurface(host);
            host.ResizeToDips(ViewerSurfaceContainer.ActualWidth, ViewerSurfaceContainer.ActualHeight);
            _isCurrentPreviewAwaitingFullResolution = false;
            _setActualPixelsAfterFullLoad = false;
            HideStatus();
            HidePreviewOnlyBadge();
            _gpuLargeImageRenderer.UpdateView(_viewerBackgroundColor, _useSmoothSampling);
            UpdateNavigationButtons();
            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            if (!IsCurrentLoad(generation, token)) throw new OperationCanceledException(token);
            TraceBackgroundError("GPU large-image renderer activation failed", ex);
            _gpuLargeImageRenderer?.CloseCurrent();
            _contentMode = ViewerContentMode.Image;
            ShowImageSurface();
            return false;
        }
    }

    private NativeGlHost EnsureNativeGlHost(ViewerContentMode mode)
    {
        ref var host = ref (mode == ViewerContentMode.Model ? ref _modelGlHost : ref _gpuGlHost);
        if (host is not null) return host;
        host = new NativeGlHost();
        host.PointerPressed += NativeGlHost_PointerPressed;
        host.PointerMoved += NativeGlHost_PointerMoved;
        host.PointerReleased += NativeGlHost_PointerReleased;
        host.WheelChanged += NativeGlHost_WheelChanged;
        host.NavigationRequested += NativeGlHost_NavigationRequested;
        host.ContextMenuRequested += NativeGlHost_ContextMenuRequested;
        host.KeyPressed += NativeGlHost_KeyPressed;
        NativeSurfaceMount.Children.Add(host);
        SetNativeHostVisibility(host, visible: false);
        return host;
    }

    private void CloseAdvancedContent()
    {
        ClearModelStatistics();
        StopModelLoadProgress();
        _gpuLargeImageRenderer?.CloseCurrent();
        _modelRenderer?.CloseCurrent();
        _contentMode = ViewerContentMode.Image;
        _isNativePointerDown = false;
    }

    private async void GpuRenderer_RenderingFailed(object? sender, Exception error)
    {
        if (_isClosing || sender != _gpuLargeImageRenderer || _contentMode != ViewerContentMode.GpuLargeImage) return;
        TraceBackgroundError("GPU rendering failed; returning to the standard decoder", error);
        _gpuFailurePath = _navigator.CurrentPath;
        await RunUiCommandAsync(() => LoadCurrentImageAsync(fitToWindow: false));
    }

    private void ModelRenderer_RenderingFailed(object? sender, Exception error)
    {
        if (_isClosing || sender != _modelRenderer) return;
        TraceBackgroundError("3D rendering failed", error);
        CloseAdvancedContent();
        ShowImageSurface();
        ShowStatus(error.Message);
        UpdateNavigationButtons();
    }

    private void ShowImageSurface()
    {
        SetStatusOverlayPlacement(nativeSurfaceVisible: false);
        SetNativeHostVisibility(_gpuGlHost, visible: false);
        SetNativeHostVisibility(_modelGlHost, visible: false);
        NativeSurfaceMount.IsHitTestVisible = false;
        ImageSurface.Visibility = Visibility.Visible;
    }

    private void ShowNativeSurface(NativeGlHost host)
    {
        SetStatusOverlayPlacement(nativeSurfaceVisible: true);
        ImageSurface.Visibility = Visibility.Hidden;
        NativeSurfaceMount.IsHitTestVisible = true;
        SetNativeHostVisibility(_gpuGlHost, ReferenceEquals(host, _gpuGlHost));
        SetNativeHostVisibility(_modelGlHost, ReferenceEquals(host, _modelGlHost));
    }

    private void SetStatusOverlayPlacement(bool nativeSurfaceVisible)
    {
        Grid.SetRow(StatusOverlay, nativeSurfaceVisible ? 2 : 1);
        StatusOverlay.Margin = nativeSurfaceVisible ? new Thickness(16, 6, 16, 0) : new Thickness(0);
        StatusOverlay.VerticalAlignment = nativeSurfaceVisible ? VerticalAlignment.Top : VerticalAlignment.Center;
    }

    private void SetNativeHostVisibility(NativeGlHost? host, bool visible)
    {
        if (host is null) return;
        host.Width = visible ? Math.Max(1, ViewerSurfaceContainer.ActualWidth) : 1;
        host.Height = visible ? Math.Max(1, ViewerSurfaceContainer.ActualHeight) : 1;
        Canvas.SetLeft(host, visible ? 0 : -4);
        Canvas.SetTop(host, visible ? 0 : -4);
        host.IsHitTestVisible = visible;
    }

    private void DisposeNativeGlHost(ref NativeGlHost? host)
    {
        if (host is null) return;
        NativeSurfaceMount.Children.Remove(host);
        host.Dispose();
        host = null;
    }

    private void InvalidateViewer()
    {
        if (_contentMode == ViewerContentMode.GpuLargeImage)
        {
            _gpuLargeImageRenderer?.UpdateView(_viewerBackgroundColor, _useSmoothSampling);
            return;
        }

        ImageSurface.InvalidateVisual();
    }

    private void NativeGlHost_PointerPressed(object? sender, NativePointerEvent e)
    {
        ZoomPopup.IsOpen = false; // clicks on the native surface never reach WPF
        _isNativePointerDown = true;
        _lastNativePointer = e;
    }

    private void NativeGlHost_PointerMoved(object? sender, NativePointerEvent e)
    {
        if (!_isNativePointerDown) return;
        var deltaX = e.X - _lastNativePointer.X;
        var deltaY = e.Y - _lastNativePointer.Y;
        _lastNativePointer = e;
        if (_contentMode == ViewerContentMode.Model)
        {
            _pendingOrbitX += deltaX;
            _pendingOrbitY += deltaY;
            QueueNativeInputFlush();
            return;
        }

        if (_contentMode == ViewerContentMode.GpuLargeImage)
        {
            _viewerState.PanBy(new SKPoint(deltaX, deltaY));
            QueueNativeInputFlush();
        }
    }

    private void NativeGlHost_PointerReleased(object? sender, NativePointerEvent e)
    {
        _isNativePointerDown = false;
    }

    private void NativeGlHost_WheelChanged(object? sender, NativePointerEvent e)
    {
        var factor = e.Delta > 0 ? 1.15 : 1.0 / 1.15;
        if (_contentMode == ViewerContentMode.Model)
        {
            _pendingModelZoom *= factor;
            QueueNativeInputFlush();
            return;
        }

        if (_contentMode == ViewerContentMode.GpuLargeImage)
        {
            _viewerState.ZoomAt(factor, new SKPoint(e.X, e.Y));
            QueueNativeInputFlush();
        }
    }

    /// <summary>
    /// Each native render waits for vsync on the UI thread, so rendering per mouse-move or
    /// wheel notch let input queue up behind frames. WPF runs Input-priority work only once
    /// no input is pending, so all moves and notches since the last frame become one render.
    /// </summary>
    private void QueueNativeInputFlush()
    {
        if (_isNativeInputFlushQueued) return;
        _isNativeInputFlushQueued = true;
        Dispatcher.BeginInvoke(DispatcherPriority.Input, new Action(FlushNativeInput));
    }

    private void FlushNativeInput()
    {
        _isNativeInputFlushQueued = false;
        var (orbitX, orbitY, zoom) = (_pendingOrbitX, _pendingOrbitY, _pendingModelZoom);
        (_pendingOrbitX, _pendingOrbitY, _pendingModelZoom) = (0, 0, 1);
        if (_isClosing) return;
        if (_contentMode == ViewerContentMode.Model)
        {
            if (orbitX != 0 || orbitY != 0) _modelRenderer?.OrbitFromDrag(orbitX, orbitY);
            if (zoom != 1) _modelRenderer?.Zoom(zoom);
        }
        else if (_contentMode == ViewerContentMode.GpuLargeImage)
        {
            InvalidateViewer();
        }

        UpdateZoomText();
    }

    private async void NativeGlHost_NavigationRequested(object? sender, int delta)
    {
        await RunUiCommandAsync(() => NavigateRelativeAsync(delta));
    }

    private void NativeGlHost_ContextMenuRequested(object? sender, EventArgs e)
    {
        if (_isClosing)
        {
            return;
        }

        ZoomPopup.IsOpen = false;
        UpdateImageContextMenuItems();
        ImageContextMenu.Placement = System.Windows.Controls.Primitives.PlacementMode.MousePoint;
        ImageContextMenu.IsOpen = true;
    }

    private void HandleDisplayedImageLoadState(DecodedImage image, string path, LoadSession session)
    {
        StartupDiagnostics.Mark("load_state.begin", $"{Path.GetFileName(path)} full={image.IsFullResolution}");
        if (image.IsFullResolution)
        {
            ScheduleSmartPreloads(allowFullPreloads: true);
            StartupDiagnostics.Mark("load_state.full_resolution_done", Path.GetFileName(path));
            return;
        }

        if (TryApplyCachedFullResolution(path, setActualPixels: false))
        {
            ScheduleSmartPreloads(allowFullPreloads: true);
            StartupDiagnostics.Mark("load_state.cached_full_applied", Path.GetFileName(path));
            return;
        }

        if (image.FrameCount > 1 && ShouldDeferFullResolution(image.Metadata))
        {
            // A viewport-sized animation is already useful and responsive. Avoid
            // immediately replacing it with a multi-gigabyte full-frame decode;
            // actual-pixel viewing can still request that upgrade explicitly.
            ScheduleSmartPreloads(allowFullPreloads: true);
            StartupDiagnostics.Mark(
                "load_state.animated_preview_retained",
                $"{Path.GetFileName(path)} frames={image.FrameCount}");
            return;
        }

        ShowCurrentPreviewFullResolutionLoading();

        if (ShouldDeferFullResolution(image.Metadata))
        {
            StartBackgroundFullResolutionWarmup(path);
            ScheduleSmartPreloads(allowFullPreloads: true);
            StartupDiagnostics.Mark("load_state.deferred_full_warmup", Path.GetFileName(path));
            return;
        }

        ScheduleSmartPreloads(allowFullPreloads: false);
        if (_isRapidNavigation)
        {
            StartFullResolutionLoadWhenNavigationSettles(path, session);
            return;
        }

        StartFullResolutionLoad(path, session);
        StartupDiagnostics.Mark("load_state.started_full_decode", Path.GetFileName(path));
    }

    internal static readonly TimeSpan RapidNavigationInterval = TimeSpan.FromMilliseconds(300);
    internal static readonly TimeSpan NavigationSettleDelay = TimeSpan.FromMilliseconds(200);

    /// <summary>
    /// Decodes cannot be interrupted once started, so while steps arrive in quick succession
    /// (a held arrow key) each one would leave a stale full decode occupying the single full
    /// decode slot. The viewport-sized preview is already shown; wait until the user pauses.
    /// </summary>
    private async void StartFullResolutionLoadWhenNavigationSettles(string path, LoadSession session)
    {
        if (!session.TryAddReference()) return;
        try
        {
            await Task.Delay(NavigationSettleDelay, session.Token);
            if (!IsCurrentLoad(session.Generation, session.Token)) return;
            StartFullResolutionLoad(path, session);
            StartupDiagnostics.Mark("load_state.started_full_decode", Path.GetFileName(path));
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            session.Release();
        }
    }

    private async Task<DecodedImage?> DecodePreviewExclusiveAsync(
        string path,
        PixelSize previewSize,
        LoadSession session)
    {
        var generation = session.Generation;
        var token = session.Token;

        await _previewDecodeGate.WaitAsync(token);
        try
        {
            if (!IsCurrentLoad(generation, token))
            {
                return null;
            }

            var preview = await Decoders.DecodeAsync(
                new ImageDecodeRequest(
                    path,
                    previewSize,
                    FullResolution: false,
                    MaxDecodedBytes: GetInteractiveDecodedByteLimit())
                {
                    PreferFullResolutionWhenUnscalable = true
                },
                token);
            if (!IsCurrentLoad(generation, token))
            {
                preview.Dispose();
                return null;
            }

            return preview;
        }
        finally
        {
            _previewDecodeGate.Release();
        }
    }

    private async Task LoadFullResolutionAsync(string path, LoadSession session)
    {
        var generation = session.Generation;
        var token = session.Token;

        try
        {
            var full = await DecodeFullResolutionExclusiveAsync(
                path,
                token,
                () => IsCurrentLoad(generation, token),
                schedulePreloadsWhenIdle: true,
                maxDecodedBytes: GetInteractiveDecodedByteLimit(),
                waitForGate: true);
            if (full is null)
            {
                return;
            }

            var appliedFullImage = false;
            await TryDispatchAsync(() =>
            {
                if (generation != _loadGeneration || token.IsCancellationRequested)
                {
                    return;
                }

                SetImage(full, fitToWindow: false);
                if (_setActualPixelsAfterFullLoad)
                {
                    _setActualPixelsAfterFullLoad = false;
                    UpdateZoomText();
                    InvalidateViewer();
                }

                appliedFullImage = true;
            });
            if (!appliedFullImage)
            {
                full.Dispose();
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            if (BackgroundExceptionPolicy.IsExpectedShutdownOrCancellation(ex, _isClosing, token))
            {
                return;
            }

            // Keep the already displayed preview if full-resolution decoding fails.
            if (IsCurrentLoad(generation, token))
            {
                await TryDispatchAsync(() =>
                {
                    _setActualPixelsAfterFullLoad = false;
                    _isCurrentPreviewAwaitingFullResolution = false;
                    HideStatus();
                    ShowPreviewOnlyBadge(ex.Message);
                });
            }
        }
        finally
        {
            session.Release();
        }
    }

    private async Task<DecodedImage?> DecodeFullResolutionExclusiveAsync(
        string path,
        CancellationToken token,
        Func<bool>? shouldContinue,
        bool schedulePreloadsWhenIdle,
        long? maxDecodedBytes,
        bool waitForGate,
        Func<IImageDecoder, bool>? decoderFilter = null)
    {
        var enteredDecodeGate = false;
        Interlocked.Increment(ref _fullDecodeTaskCount);

        try
        {
            if (waitForGate)
            {
                await _fullDecodeGate.WaitAsync(token);
                enteredDecodeGate = true;
            }
            else
            {
                enteredDecodeGate = await _fullDecodeGate.WaitAsync(TimeSpan.Zero, token);
                if (!enteredDecodeGate)
                {
                    return null;
                }
            }

            if (token.IsCancellationRequested || shouldContinue?.Invoke() == false)
            {
                return null;
            }

            var request = new ImageDecodeRequest(path, FullResolution: true, MaxDecodedBytes: maxDecodedBytes);
            var full = await Decoders.DecodeAsync(request, token, decoderFilter);
            if (token.IsCancellationRequested || shouldContinue?.Invoke() == false)
            {
                full.Dispose();
                return null;
            }

            return full;
        }
        finally
        {
            if (enteredDecodeGate)
            {
                _fullDecodeGate.Release();
            }

            if (Interlocked.Decrement(ref _fullDecodeTaskCount) == 0 &&
                schedulePreloadsWhenIdle &&
                ShouldSchedulePreloadsAfterFullDecode(token, shouldContinue))
            {
                await TryDispatchAsync(() =>
                {
                    if (!_isClosing)
                    {
                        ScheduleSmartPreloads(allowFullPreloads: true);
                    }
                });
            }
        }
    }

    private void SetImage(DecodedImage image, bool fitToWindow)
    {
        var old = _image;
        _image = image;
        _isCurrentPreviewAwaitingFullResolution = false;
        ApplyPreloadCacheBudget();
        _frameIndex = 0;
        var displaySize = ImageRotation.GetRotatedSize(
            image.Width,
            image.Height,
            _pendingRotationQuarterTurns);
        _viewerState.SetImage(displaySize.Width, displaySize.Height, fitToWindow);
        ConfigureAnimationTimer();
        HideStatus();
        HidePreviewOnlyBadge();
        var oldBytes = old?.EstimatedBytes ?? 0;
        var oldReleasedBytes = CacheOrDisposeReplacedImage(old, image.Metadata.Path);
        RequestMemoryCleanup(oldReleasedBytes == 0 ? 0 : oldBytes);
        UpdateZoomText();
        UpdateNavigationButtons();
        InvalidateViewer();
    }

    private long CacheOrDisposeReplacedImage(DecodedImage? image, string replacementPath)
    {
        if (image is null)
        {
            return 0;
        }

        var releasedBytes = image.EstimatedBytes;
        if (_isPreloadEnabled &&
            (!image.Metadata.Path.Equals(replacementPath, StringComparison.OrdinalIgnoreCase) ||
                !image.IsFullResolution))
        {
            ApplyPreloadCacheBudget();
            var cache = image.IsFullResolution ? _fullPreloadCache : _previewPreloadCache;
            if (cache.Store(image.Metadata.Path, image, evictionPriority: 0))
            {
                return 0;
            }
        }
        else
        {
            image.Dispose();
        }

        return releasedBytes;
    }

    private void ClearImage()
    {
        if (_contentMode != ViewerContentMode.Image)
        {
            CloseAdvancedContent();
            ShowImageSurface();
        }
        // A model that is still loading has not switched the content mode yet.
        StopModelLoadProgress();
        ClearModelStatistics();
        _animationTimer.Stop();
        var old = _image;
        var oldBytes = old?.EstimatedBytes ?? 0;
        old?.Dispose();
        _image = null;
        _isCurrentPreviewAwaitingFullResolution = false;
        _pendingRotationQuarterTurns = 0;
        _viewerState.ClearImage();
        ApplyPreloadCacheBudget();
        RequestMemoryCleanup(oldBytes);
        _frameIndex = 0;
        HidePreviewOnlyBadge();
        UpdateZoomText();
        UpdateRotationControls();
        InvalidateViewer();
    }

    private void ConfigureAnimationTimer()
    {
        _animationTimer.Stop();
        if (_image is not { FrameCount: > 1 }) return;

        _animationTimer.Interval = _image.Frames[0].Delay;
        _animationTimer.Start();
        StartupDiagnostics.Mark("animation.started", $"frames={_image.FrameCount}");
    }

    private void AnimationTimer_Tick(object? sender, EventArgs e)
    {
        if (_image is not { FrameCount: > 1 }) return;

        _frameIndex = (_frameIndex + 1) % _image.FrameCount;
        _animationTimer.Interval = _image.Frames[_frameIndex].Delay;
        InvalidateViewer();
    }

    private void ImageSurface_PaintSurface(object? sender, SKPaintSurfaceEventArgs e)
    {
        var canvas = e.Surface.Canvas;
        canvas.Clear(_viewerBackgroundColor);

        if (_image is null || _image.FrameCount == 0) return;

        var frame = _image.Frames[Math.Clamp(_frameIndex, 0, _image.FrameCount - 1)];
        var destination = _viewerState.GetDestinationRect();
        var sampling = GetPaintSamplingOptions();
        if (_pendingRotationQuarterTurns == 0)
        {
            canvas.DrawImage(frame.Image, destination, sampling, _imagePaint);
            return;
        }

        var sourceWidth = (float)(_image.Width * _viewerState.Zoom);
        var sourceHeight = (float)(_image.Height * _viewerState.Zoom);
        canvas.Save();
        canvas.Translate(destination.MidX, destination.MidY);
        canvas.RotateDegrees((float)ImageRotation.GetClockwiseDegrees(_pendingRotationQuarterTurns));
        canvas.DrawImage(
            frame.Image,
            new SKRect(-sourceWidth / 2f, -sourceHeight / 2f, sourceWidth / 2f, sourceHeight / 2f),
            sampling,
            _imagePaint);
        canvas.Restore();
    }

    private void ImageSurface_MouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (_image is null) return;

        var factor = e.Delta > 0 ? 1.15 : 1.0 / 1.15;
        _viewerState.ZoomAt(factor, ToPixelPoint(e.GetPosition(ImageSurface)));
        UpdateZoomText();
        InvalidateViewer();
        e.Handled = true;
    }

    private void ZoomSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_isUpdatingZoomSlider || !CanAdjustZoom)
        {
            return;
        }

        var targetZoom = GetZoomFromSliderValue(e.NewValue);
        SetZoom(targetZoom);
    }

    private bool CanAdjustZoom => !_isApplyingRotation &&
        (_contentMode == ViewerContentMode.Model ? _modelRenderer?.IsOpen == true : _image is not null && IsDisplayedImageCurrent());

    private void SetZoom(double targetZoom)
    {
        if (!CanAdjustZoom || !double.IsFinite(targetZoom) || targetZoom <= 0) return;
        targetZoom = Math.Clamp(targetZoom, GetSliderMinimumZoom(), GetSliderMaximumZoom());
        if (_contentMode == ViewerContentMode.Model)
        {
            _pendingModelZoom = 1; // the chosen zoom replaces wheel input still waiting
            _modelRenderer?.SetZoom(targetZoom);
            UpdateZoomText();
            return;
        }
        if (Math.Abs(targetZoom - _viewerState.Zoom) < 0.0001 || _viewerState.Zoom <= 0)
        {
            return;
        }

        var viewportCenter = new SKPoint(
            _viewerState.ViewportSize.Width / 2f,
            _viewerState.ViewportSize.Height / 2f);
        _viewerState.ZoomAt(targetZoom / _viewerState.Zoom, viewportCenter);
        UpdateZoomText();
        InvalidateViewer();
    }

    private void ImageSurface_MouseDown(object sender, MouseButtonEventArgs e)
    {
        ImageSurface.Focus();
        if (e.ChangedButton != MouseButton.Left || _image is null) return;

        _isPanning = true;
        _lastPanPoint = ToPixelPoint(e.GetPosition(ImageSurface));
        ImageSurface.CaptureMouse();
        e.Handled = true;
    }

    private async void Window_PreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (ZoomPopup.IsOpen && ClickClosesZoomPopup(e.OriginalSource as DependencyObject)) ZoomPopup.IsOpen = false;
        var navigationDelta = GetNavigationDeltaForMouseButton(e.ChangedButton);
        if (navigationDelta == 0)
        {
            return;
        }

        e.Handled = true;
        await RunUiCommandAsync(() => NavigateRelativeAsync(navigationDelta));
    }

    private void ImageSurface_MouseMove(object sender, MouseEventArgs e)
    {
        if (!_isPanning || _image is null) return;

        var point = ToPixelPoint(e.GetPosition(ImageSurface));
        _viewerState.PanBy(new SKPoint(point.X - _lastPanPoint.X, point.Y - _lastPanPoint.Y));
        _lastPanPoint = point;
        InvalidateViewer();
        e.Handled = true;
    }

    private void ImageSurface_MouseUp(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left) return;

        _isPanning = false;
        ImageSurface.ReleaseMouseCapture();
        e.Handled = true;
    }

    private void ImageSurface_LostMouseCapture(object sender, MouseEventArgs e)
    {
        _isPanning = false;
    }

    private void StopCurrentImageInteraction()
    {
        // Do not apply unfinished zoom text to the next file.
        UpdateZoomText();
        ZoomPopup.IsOpen = false;
        _animationTimer.Stop();
        StopPanning();
    }

    private void StopPanning()
    {
        _isPanning = false;
        if (ImageSurface.IsMouseCaptured)
        {
            ImageSurface.ReleaseMouseCapture();
        }
    }

    private async void PreviousButton_Click(object sender, RoutedEventArgs e)
    {
        await RunUiCommandAsync(NavigatePreviousAsync);
    }

    private async void NextButton_Click(object sender, RoutedEventArgs e)
    {
        await RunUiCommandAsync(NavigateNextAsync);
    }

    private async Task NavigateRelativeAsync(int delta)
    {
        // Do not cancel an in-flight display load on every keyboard repeat or queue stale steps.
        if (_isApplyingRotation || _isNavigating || _isClosing)
        {
            return;
        }

        _isNavigating = true;
        var now = Stopwatch.GetTimestamp();
        _isRapidNavigation = Stopwatch.GetElapsedTime(_lastRelativeNavigationTimestamp, now) < RapidNavigationInterval;
        _lastRelativeNavigationTimestamp = now;
        try
        {
            var path = delta < 0
                ? (_navigator.CanMovePrevious ? _navigator.MovePrevious() : null)
                : (_navigator.CanMoveNext ? _navigator.MoveNext() : null);
            if (path is not null)
            {
                _printCts?.Cancel();
                DiscardPendingRotation(refitImage: false);
                await LoadCurrentImageAsync(fitToWindow: true);
            }
        }
        finally
        {
            _isNavigating = false;
            _isRapidNavigation = false;
        }
    }

    private Task NavigatePreviousAsync() => NavigateRelativeAsync(-1);

    private Task NavigateNextAsync() => NavigateRelativeAsync(1);

    private void ActualPixelsButton_Click(object sender, RoutedEventArgs e)
    {
        ToggleActualPixels();
    }

    private void ZoomPopupButton_Click(object sender, RoutedEventArgs e)
    {
        ZoomPopup.IsOpen = !ZoomPopup.IsOpen;
    }

    /// <summary>
    /// A self-closing popup (StaysOpen=False) swallows the click that closes it, so the button
    /// under the pointer had to be clicked twice. Closing it here lets that click through.
    /// </summary>
    internal bool ClickClosesZoomPopup(DependencyObject? target)
    {
        for (var node = target; node is not null; node = node is Visual
            ? VisualTreeHelper.GetParent(node) ?? LogicalTreeHelper.GetParent(node)
            : LogicalTreeHelper.GetParent(node))
        {
            // The zoom button closes the popup with its own click.
            if (ReferenceEquals(node, ZoomPopup.Child) || ReferenceEquals(node, ZoomPopupButton)) return false;
        }

        return true;
    }

    private void CloseZoomPopup(object? sender, EventArgs e) => ZoomPopup.IsOpen = false;

    private void ZoomPopup_Opened(object? sender, EventArgs e)
    {
        UpdateZoomText();
        if (CanAdjustZoom) ZoomText.Focus();
    }

    private void ZoomPopup_Closed(object? sender, EventArgs e)
    {
        CommitZoomText();
    }

    private void ZoomText_GotKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        ZoomText.SelectAll();
    }

    private void ZoomText_LostKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        CommitZoomText();
    }

    private void ZoomText_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key is not (Key.Enter or Key.Escape)) return;
        e.Handled = true;
        if (e.Key == Key.Enter) CommitZoomText();
        else UpdateZoomText();
        ZoomPopup.IsOpen = false;
        ZoomPopupButton.Focus();
    }

    private void CommitZoomText()
    {
        var wasEdited = _isZoomTextDirty;
        _isZoomTextDirty = false;
        if (wasEdited && TryParseZoomPercentage(ZoomText.Text, CultureInfo.CurrentCulture, out var zoom)) SetZoom(zoom);
        UpdateZoomText();
    }

    private void ZoomText_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (!_isUpdatingZoomText) _isZoomTextDirty = true;
    }

    internal static bool TryParseZoomPercentage(string? text, CultureInfo culture, out double zoom)
    {
        zoom = 0;
        var value = text?.Trim() ?? string.Empty;
        var symbol = culture.NumberFormat.PercentSymbol;
        if (!string.IsNullOrEmpty(symbol) && value.EndsWith(symbol, StringComparison.Ordinal))
            value = value[..^symbol.Length].TrimEnd();
        else if (value.EndsWith('%')) value = value[..^1].TrimEnd();
        if (!double.TryParse(value, NumberStyles.Float, culture, out var percent) ||
            !double.IsFinite(percent) || percent <= 0) return false;
        zoom = percent / 100;
        return zoom > 0;
    }

    private void RotateLeftButton_Click(object sender, RoutedEventArgs e)
    {
        RotatePreview(-1);
    }

    private void RotateRightButton_Click(object sender, RoutedEventArgs e)
    {
        RotatePreview(1);
    }

    private void ResetRotationButton_Click(object sender, RoutedEventArgs e)
    {
        DiscardPendingRotation(refitImage: true);
    }

    private async void ApplyRotationButton_Click(object sender, RoutedEventArgs e)
    {
        await RunUiCommandAsync(ApplyPendingRotationAsync);
    }

    private void ShowInFolderButton_Click(object sender, RoutedEventArgs e)
    {
        ShowCurrentImageInFolder();
    }

    private async void DeleteButton_Click(object sender, RoutedEventArgs e)
    {
        await RunUiCommandAsync(DeleteCurrentImageAsync);
    }

    private async void StatusOverlay_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (!CanOpenFromStatusOverlay())
        {
            return;
        }

        e.Handled = true;
        await RunUiCommandAsync(ShowOpenDialogAsync);
    }

    private async void OpenMenuItem_Click(object sender, RoutedEventArgs e)
    {
        await RunUiCommandAsync(ShowOpenDialogAsync);
    }

    private async void PrintMenuItem_Click(object sender, RoutedEventArgs e)
    {
        await RunUiCommandAsync(PrintCurrentImageAsync);
    }

    private async void DeleteMenuItem_Click(object sender, RoutedEventArgs e)
    {
        await RunUiCommandAsync(DeleteCurrentImageAsync);
    }

    private void ImageSurface_ContextMenuOpening(object sender, ContextMenuEventArgs e)
    {
        UpdateImageContextMenuItems();
        if (!CanUseCurrentImageFile() && !CanCopyCurrentImage())
        {
            e.Handled = true;
        }
    }

    private async void ContextOpenWithMenuItem_Click(object sender, RoutedEventArgs e)
    {
        await RunUiCommandAsync(() =>
        {
            OpenCurrentImageWith();
            return Task.CompletedTask;
        });
    }

    private async void ContextSetDesktopBackgroundMenuItem_Click(object sender, RoutedEventArgs e)
    {
        await RunUiCommandAsync(() =>
        {
            SetCurrentImageAsDesktopBackground();
            return Task.CompletedTask;
        });
    }

    private void ContextOpenFileLocationMenuItem_Click(object sender, RoutedEventArgs e)
    {
        ShowCurrentImageInFolder();
    }

    private async void ContextCopyMenuItem_Click(object sender, RoutedEventArgs e)
    {
        await RunUiCommandAsync(() =>
        {
            CopyCurrentImageToClipboard();
            return Task.CompletedTask;
        });
    }

    private async void ContextDeleteMenuItem_Click(object sender, RoutedEventArgs e)
    {
        await RunUiCommandAsync(DeleteCurrentImageAsync);
    }

    private async void ContextPropertiesMenuItem_Click(object sender, RoutedEventArgs e)
    {
        await RunUiCommandAsync(() =>
        {
            ShowCurrentImageProperties();
            return Task.CompletedTask;
        });
    }

    private void ExitMenuItem_Click(object sender, RoutedEventArgs e)
    {
        RequestApplicationExit();
    }

    private async void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        // Only global modified shortcuts tunnel past controls. Menu arrows and
        // Space must first be offered to the focused control's KeyDown handler.
        if (Keyboard.Modifiers != ModifierKeys.Control || e.Key is not (Key.P or Key.O))
        {
            return;
        }

        e.Handled = true;
        await RunUiCommandAsync(() => ExecuteKeyboardCommandAsync(
            _isApplyingRotation ? ViewerKeyboardCommand.Suppress :
            e.Key == Key.P ? ViewerKeyboardCommand.Print : ViewerKeyboardCommand.Open));
    }

    private async void Window_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.OriginalSource is TextBox) return;
        var command = ResolveKeyboardCommand(
            e.Key,
            Keyboard.Modifiers,
            _isApplyingRotation,
            _navigator.CanMovePrevious,
            _navigator.CanMoveNext,
            CanDeleteCurrentImage());
        if (command == ViewerKeyboardCommand.None)
        {
            return;
        }

        e.Handled = true;
        await RunUiCommandAsync(() => ExecuteKeyboardCommandAsync(command));
    }

    private void NativeGlHost_KeyPressed(object? sender, NativeKeyEventArgs e)
    {
        var command = ResolveKeyboardCommand(
            e.Key,
            e.Modifiers,
            _isApplyingRotation,
            _navigator.CanMovePrevious,
            _navigator.CanMoveNext,
            CanDeleteCurrentImage());
        if (command == ViewerKeyboardCommand.None)
        {
            return;
        }

        e.Handled = true;
        _ = Dispatcher.InvokeAsync(
            () => RunUiCommandAsync(() => ExecuteKeyboardCommandAsync(command)),
            DispatcherPriority.Input);
    }

    internal static ViewerKeyboardCommand ResolveKeyboardCommand(
        Key key,
        ModifierKeys modifiers,
        bool isApplyingRotation,
        bool canMovePrevious,
        bool canMoveNext,
        bool canDelete)
    {
        if (isApplyingRotation)
        {
            return ViewerKeyboardCommand.Suppress;
        }

        if (key == Key.O && modifiers == ModifierKeys.Control)
        {
            return ViewerKeyboardCommand.Open;
        }

        if (key == Key.P && modifiers == ModifierKeys.Control)
        {
            return ViewerKeyboardCommand.Print;
        }

        if (modifiers != ModifierKeys.None)
        {
            return ViewerKeyboardCommand.None;
        }

        if (key is Key.Left or Key.Back && canMovePrevious)
        {
            return ViewerKeyboardCommand.Previous;
        }

        if (key is Key.Right or Key.Space && canMoveNext)
        {
            return ViewerKeyboardCommand.Next;
        }

        if (key is Key.D1 or Key.NumPad1)
        {
            return ViewerKeyboardCommand.ActualPixels;
        }

        if (key == Key.F)
        {
            return ViewerKeyboardCommand.Fit;
        }

        if (key == Key.Delete && canDelete)
        {
            return ViewerKeyboardCommand.Delete;
        }

        return ViewerKeyboardCommand.None;
    }

    private async Task ExecuteKeyboardCommandAsync(ViewerKeyboardCommand command)
    {
        switch (command)
        {
            case ViewerKeyboardCommand.Open:
                await ShowOpenDialogAsync();
                break;
            case ViewerKeyboardCommand.Print:
                await PrintCurrentImageAsync();
                break;
            case ViewerKeyboardCommand.Previous:
                await NavigatePreviousAsync();
                break;
            case ViewerKeyboardCommand.Next:
                await NavigateNextAsync();
                break;
            case ViewerKeyboardCommand.ActualPixels:
                ToggleActualPixels();
                break;
            case ViewerKeyboardCommand.Fit:
                if (_contentMode == ViewerContentMode.Model)
                {
                    ResetModelView();
                    break;
                }
                if (IsCurrentPreviewAwaitingFullResolution)
                {
                    break;
                }

                _viewerState.FitToWindow();
                UpdateZoomText();
                InvalidateViewer();
                break;
            case ViewerKeyboardCommand.Delete:
                await DeleteCurrentImageAsync();
                break;
        }
    }

    private void Window_DragOver(object sender, DragEventArgs e)
    {
        e.Effects = !_isApplyingRotation && e.Data.GetDataPresent(DataFormats.FileDrop)
            ? DragDropEffects.Copy
            : DragDropEffects.None;
        e.Handled = true;
    }

    private async void Window_Drop(object sender, DragEventArgs e)
    {
        await RunUiCommandAsync(async () =>
        {
            if (_isApplyingRotation)
            {
                return;
            }

            if (e.Data.GetData(DataFormats.FileDrop) is string[] { Length: > 0 } files)
            {
                await OpenPathAsync(files[0]);
            }
        });
    }

    private void ImageSurface_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        UpdateViewport();
        UpdateZoomText();
        UpdateToolbarDensity();
        UpdateStatusOverlayMaxWidth();
        if (_contentMode == ViewerContentMode.GpuLargeImage)
        {
            SetNativeHostVisibility(_gpuGlHost, visible: true);
            _gpuGlHost?.ResizeToDips(ViewerSurfaceContainer.ActualWidth, ViewerSurfaceContainer.ActualHeight);
        }
        else if (_contentMode == ViewerContentMode.Model)
        {
            SetNativeHostVisibility(_modelGlHost, visible: true);
            _modelGlHost?.ResizeToDips(ViewerSurfaceContainer.ActualWidth, ViewerSurfaceContainer.ActualHeight);
        }
        InvalidateViewer();
    }

    private void Window_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        UpdateToolbarDensity();
    }

    private void Window_ContentRendered(object? sender, EventArgs e)
    {
        ContentRendered -= Window_ContentRendered;
        StartupDiagnostics.Mark("window.content_rendered");
    }

    private void Window_SourceInitialized(object? sender, EventArgs e)
    {
        var source = (HwndSource?)PresentationSource.FromVisual(this);
        if (source is null)
        {
            return;
        }

        _hwndSource = source;
        source.AddHook(WindowProc);
        ApplyNativeRoundedCorners(source.Handle);
    }

    private void Window_StateChanged(object? sender, EventArgs e)
    {
        UpdateMaximizeRestoreButton();
        UpdateToolbarDensity();
        if (!_isClosing && WindowState != WindowState.Minimized)
        {
            _modelGlHost?.RequestRepaint();
            _gpuGlHost?.RequestRepaint();
        }
    }

    private void MinimizeButton_Click(object sender, RoutedEventArgs e)
    {
        SystemCommands.MinimizeWindow(this);
    }

    private void MaximizeRestoreButton_Click(object sender, RoutedEventArgs e)
    {
        if (WindowState == WindowState.Maximized)
        {
            SystemCommands.RestoreWindow(this);
            return;
        }

        SystemCommands.MaximizeWindow(this);
    }

    private void CloseWindowButton_Click(object sender, RoutedEventArgs e)
    {
        SystemCommands.CloseWindow(this);
    }

    private void DarkModeMenuItem_Click(object sender, RoutedEventArgs e)
    {
        ApplyTheme(DarkModeMenuItem.IsChecked);
        SaveSettings();
    }

    private void SmoothSamplingMenuItem_Click(object sender, RoutedEventArgs e)
    {
        SetSmoothSampling(true);
    }

    private void NearestSamplingMenuItem_Click(object sender, RoutedEventArgs e)
    {
        SetSmoothSampling(false);
    }

    private void PreloadEnabledMenuItem_Click(object sender, RoutedEventArgs e)
    {
        SetPreloadEnabled(PreloadEnabledMenuItem.IsChecked == true);
    }

    private void PreloadBudgetMenuItem_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not MenuItem { Tag: string tag } || !int.TryParse(tag, out var gigabytes))
        {
            UpdateSettingsMenuChecks();
            return;
        }

        SetPreloadBudgetGigabytes(gigabytes);
    }

    private void PreloadAggressivenessMenuItem_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not MenuItem { Tag: string tag } ||
            !Enum.TryParse<PreloadAggressiveness>(tag, out var aggressiveness))
        {
            UpdateSettingsMenuChecks();
            return;
        }

        SetPreloadAggressiveness(aggressiveness);
    }

    private void AutoRefreshMenuItem_Click(object sender, RoutedEventArgs e)
    {
        SetAutoRefreshEnabled(AutoRefreshMenuItem.IsChecked == true);
    }

    private void KeepReadyInBackgroundMenuItem_Click(object sender, RoutedEventArgs e)
    {
        var requested = KeepReadyInBackgroundMenuItem.IsChecked == true;
        if (!StartupRegistration.TrySetEnabled(requested, out var error))
        {
            UpdateSettingsMenuChecks();
            MessageBox.Show(
                this,
                LocalizedText.Format(
                    LocalizedText.StartupRegistrationFailedFormat,
                    error ?? LocalizedText.Get(LocalizedText.UnexpectedError)),
                LocalizedText.Get(LocalizedText.AppTitle),
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
            return;
        }

        _keepReadyInBackground = requested;
        UpdateSettingsMenuChecks();
        SaveSettings();
    }

    private void SetSmoothSampling(bool useSmoothSampling)
    {
        _useSmoothSampling = useSmoothSampling;
        UpdateSettingsMenuChecks();
        SaveSettings();
        InvalidateViewer();
    }

    private void SetPreloadEnabled(bool isEnabled)
    {
        _isPreloadEnabled = isEnabled;
        UpdateSettingsMenuChecks();
        SaveSettings();

        if (_isPreloadEnabled)
        {
            ScheduleSmartPreloads(allowFullPreloads: !IsFullDecodeInProgress);
        }
        else
        {
            CancelPreloadWorker();
            ClearPreloadCaches();
        }
    }

    private void SetPreloadBudgetGigabytes(int gigabytes)
    {
        _preloadBudgetGigabytes = Math.Clamp(gigabytes, 1, 15);
        UpdateSettingsMenuChecks();
        ApplyPreloadCacheBudget();
        SaveSettings();

        if (RestartFullResolutionLoadForCurrentPreview())
        {
            return;
        }

        if (_isPreloadEnabled)
        {
            ScheduleSmartPreloads(allowFullPreloads: !IsFullDecodeInProgress);
        }
    }

    private void SetPreloadAggressiveness(PreloadAggressiveness aggressiveness)
    {
        _preloadAggressiveness = aggressiveness;
        UpdateSettingsMenuChecks();
        SaveSettings();

        if (_isPreloadEnabled)
        {
            ScheduleSmartPreloads(allowFullPreloads: !IsFullDecodeInProgress);
        }
    }

    private void SetAutoRefreshEnabled(bool isEnabled)
    {
        _isAutoRefreshEnabled = isEnabled;
        UpdateSettingsMenuChecks();
        UpdateAutoRefreshWatcher();
        SaveSettings();
    }

    // An explicit choice wins; otherwise detect a dedicated graphics card (lazily, off the startup path).
    private bool IsGpuLargeImageRenderingEnabled =>
        _isGpuLargeImageRenderingEnabled ?? GraphicsAdapters.HasDedicatedGpu;

    private void PerformanceMenuItem_SubmenuOpened(object sender, RoutedEventArgs e)
    {
        GpuLargeImagesMenuItem.IsChecked = IsGpuLargeImageRenderingEnabled;
    }

    private async void GpuLargeImagesMenuItem_Click(object sender, RoutedEventArgs e)
    {
        var wasEnabled = IsGpuLargeImageRenderingEnabled;
        _isGpuLargeImageRenderingEnabled = GpuLargeImagesMenuItem.IsChecked;
        _gpuFailurePath = null;
        SaveSettings();
        // Reload so the current image switches renderer immediately.
        if (wasEnabled != IsGpuLargeImageRenderingEnabled &&
            _contentMode != ViewerContentMode.Model &&
            _navigator.CurrentPath is not null &&
            !_isApplyingRotation)
        {
            await RunUiCommandAsync(() => LoadCurrentImageAsync(fitToWindow: false));
        }
    }

    private void ModelGridAtWorldOriginMenuItem_Click(object sender, RoutedEventArgs e)
    {
        _isModelGridAtWorldOrigin = ModelGridAtWorldOriginMenuItem.IsChecked;
        _modelRenderer?.SetGridAtWorldOrigin(_isModelGridAtWorldOrigin);
        UpdateSettingsMenuChecks();
        SaveSettings();
    }

    private void UpdateSettingsMenuChecks()
    {
        SmoothSamplingMenuItem.IsChecked = _useSmoothSampling;
        NearestSamplingMenuItem.IsChecked = !_useSmoothSampling;
        PreloadEnabledMenuItem.IsChecked = _isPreloadEnabled;
        AutoRefreshMenuItem.IsChecked = _isAutoRefreshEnabled;
        // Another installation may own the startup entry; show what Windows will run,
        // so choosing the item registers this copy instead of removing the other one.
        KeepReadyInBackgroundMenuItem.IsChecked =
            _keepReadyInBackground && StartupRegistration.IsEnabledForCurrentExecutable();
        ModelGridAtWorldOriginMenuItem.IsChecked = _isModelGridAtWorldOrigin;

        foreach (var item in PreloadMemoryBudgetMenuItem.Items.OfType<MenuItem>())
        {
            item.IsChecked = item.Tag is string tag &&
                int.TryParse(tag, out var gigabytes) &&
                gigabytes == _preloadBudgetGigabytes;
        }

        ConservativePreloadMenuItem.IsChecked = _preloadAggressiveness == PreloadAggressiveness.Conservative;
        BalancedPreloadMenuItem.IsChecked = _preloadAggressiveness == PreloadAggressiveness.Balanced;
        AggressivePreloadMenuItem.IsChecked = _preloadAggressiveness == PreloadAggressiveness.Aggressive;
    }

    private async Task ShowOpenDialogAsync()
    {
        var dialog = new OpenFileDialog
        {
            Title = LocalizedText.Get(LocalizedText.OpenImage),
            Filter = ImageDialogFilter.Build(
                GetSupportedContentExtensions(),
                LocalizedText.Get(LocalizedText.ImageFiles),
                LocalizedText.Get(LocalizedText.AllFiles))
        };

        if (dialog.ShowDialog(this) == true)
        {
            await OpenPathAsync(dialog.FileName);
        }
    }

    private IReadOnlyCollection<string> GetSupportedContentExtensions()
    {
        if (!_optionalComponents.IsInstalled(OptionalComponentKind.ModelViewer))
        {
            return Decoders.SupportedExtensions;
        }

        return Decoders.SupportedExtensions
            .Concat(ModelFileExtensions.Supported)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    private void ShowCurrentImageInFolder()
    {
        var path = _navigator.CurrentPath;
        if (string.IsNullOrWhiteSpace(path))
        {
            return;
        }

        try
        {
            var fullPath = Path.GetFullPath(path);
            var directory = Path.GetDirectoryName(fullPath);
            if (!File.Exists(fullPath) && (string.IsNullOrWhiteSpace(directory) || !Directory.Exists(directory)))
            {
                UpdateNavigationButtons();
                return;
            }

            if (File.Exists(fullPath) && WindowsShell.TryOpenFolderAndSelectItem(fullPath))
            {
                return;
            }

            Process.Start(new ProcessStartInfo(directory!)
            {
                UseShellExecute = true
            });
        }
        catch (Exception ex)
        {
            TraceBackgroundError($"Failed to show image in folder for '{path}'", ex);
            ShowStatus(LocalizedText.Get(LocalizedText.UnexpectedError));
        }
    }

    private static ReleaseVersion GetCurrentReleaseVersion()
    {
        var assembly = typeof(MainWindow).Assembly;
        var informationalVersion = assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()
            ?.InformationalVersion;
        if (ReleaseVersion.TryParse(informationalVersion, out var releaseVersion))
        {
            return releaseVersion;
        }

        var assemblyVersion = assembly.GetName().Version;
        return assemblyVersion is null
            ? new ReleaseVersion(0, 0, 0, null)
            : new ReleaseVersion(
                Math.Max(assemblyVersion.Major, 0),
                Math.Max(assemblyVersion.Minor, 0),
                Math.Max(assemblyVersion.Build, 0),
                null);
    }

    private static string GetUpdateDownloadDirectory(ReleaseVersion version)
    {
        return Path.Combine(Path.GetTempPath(), "Mangosteen", "Updates", version.ToString());
    }

    private static bool IsInstalledBuild()
    {
        try
        {
            return Directory.EnumerateFiles(AppContext.BaseDirectory, "unins*.exe", System.IO.SearchOption.TopDirectoryOnly).Any();
        }
        catch (IOException)
        {
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static void OpenExternalUrl(string url)
    {
        Process.Start(new ProcessStartInfo(url)
        {
            UseShellExecute = true
        });
    }

    private void OpenCurrentImageWith()
    {
        var path = GetExistingCurrentImagePath();
        if (path is null)
        {
            UpdateNavigationButtons();
            return;
        }

        var ownerHandle = _hwndSource?.Handle ?? new WindowInteropHelper(this).Handle;
        OpenWithService.Show(path, ownerHandle);
    }

    private void SetCurrentImageAsDesktopBackground()
    {
        var path = GetExistingCurrentImagePath();
        if (path is null)
        {
            UpdateNavigationButtons();
            return;
        }

        if (!SystemParametersInfo(
            SpiSetDesktopWallpaper,
            0,
            path,
            SpifUpdateIniFile | SpifSendChange))
        {
            throw new InvalidOperationException(LocalizedText.Get(LocalizedText.UnexpectedError));
        }
    }

    private void CopyCurrentImageToClipboard()
    {
        if (!CanCopyCurrentImage() || _image is null)
        {
            UpdateNavigationButtons();
            return;
        }

        var frameIndex = Math.Clamp(_frameIndex, 0, _image.Frames.Count - 1);
        Clipboard.SetImage(CreateBitmapSource(_image.Frames[frameIndex].Image));
    }

    private void ShowCurrentImageProperties()
    {
        var path = GetExistingCurrentImagePath();
        if (path is null)
        {
            UpdateNavigationButtons();
            return;
        }

        var ownerHandle = _hwndSource?.Handle ?? new WindowInteropHelper(this).Handle;
        if (SHObjectProperties(ownerHandle, ShopFilePath, path, propertyPage: null))
        {
            return;
        }

        var error = Marshal.GetLastWin32Error();
        throw error == 0
            ? new InvalidOperationException(LocalizedText.Get(LocalizedText.UnexpectedError))
            : new Win32Exception(error);
    }

    private async Task DeleteCurrentImageAsync()
    {
        if (_isApplyingRotation) return;
        var path = _navigator.CurrentPath;
        if (path is null || !File.Exists(path))
        {
            UpdateNavigationButtons();
            return;
        }

        // Windows only asks when its Recycle Bin confirmation setting is on (off by default),
        // so ask here otherwise; asking in both places would show two prompts in a row.
        if (!ShellDeleteSettings.WindowsConfirmsRecycle())
        {
            var confirmed = MessageBox.Show(this,
                LocalizedText.Format(LocalizedText.DeleteImageConfirmationFormat, Path.GetFileName(path)),
                LocalizedText.Get(LocalizedText.DeleteImage), MessageBoxButton.YesNo,
                MessageBoxImage.Warning, MessageBoxResult.Yes) == MessageBoxResult.Yes;
            if (!confirmed || _isClosing || _isApplyingRotation || !File.Exists(path))
            {
                if (!_isClosing) UpdateNavigationButtons();
                return;
            }
        }

        // The shell confirmation dialog and the recycle are a single operation, so a
        // cancelled dialog can only be detected by the file still existing afterwards.
        // The dialog pumps the dispatcher, so an activation can open another image
        // meanwhile; only drop the deleted file if it is still the one being viewed.
        var openGeneration = _openGeneration;
        FileSystem.DeleteFile(path, UIOption.AllDialogs, RecycleOption.SendToRecycleBin, UICancelOption.DoNothing);
        if (File.Exists(path))
        {
            return;
        }

        if (!IsDeletedImageStillCurrent(path, openGeneration, _navigator.CurrentPath, _openGeneration, _isClosing))
        {
            if (!_isClosing) UpdateNavigationButtons();
            return;
        }

        DiscardPendingRotation(refitImage: false);

        StopCurrentImageInteraction();
        _printCts?.Cancel();
        _loadGeneration++;
        _openGeneration++;
        _setActualPixelsAfterFullLoad = false;
        _loadSession?.CancelAndDisposeWhenInactive();
        _loadSession = null;
        CancelPreloadWorker();
        CancelFolderIndexing();
        CancelBackgroundFullWarmups();
        ClearPreloadCaches();
        ClearImage();

        if (_navigator.RemoveCurrent() is null)
        {
            UpdateWindowTitle();
            ShowStatus(LocalizedText.Get(LocalizedText.NoImage));
            UpdateNavigationButtons();
            return;
        }

        await LoadCurrentImageAsync(fitToWindow: true);
    }

    internal static bool IsDeletedImageStillCurrent(
        string deletedPath,
        int openGenerationBeforeDelete,
        string? currentPath,
        int currentOpenGeneration,
        bool isClosing) =>
        !isClosing &&
        openGenerationBeforeDelete == currentOpenGeneration &&
        string.Equals(deletedPath, currentPath, StringComparison.OrdinalIgnoreCase);

    private void UpdateViewport()
    {
        _viewerState.SetViewport(GetViewportPixelSize());
    }

    private PixelSize GetViewportPixelSize()
    {
        var dpi = VisualTreeHelper.GetDpi(ViewerSurfaceContainer);
        return PixelSize.FromDipsWithFallback(
            ViewerSurfaceContainer.ActualWidth,
            ViewerSurfaceContainer.ActualHeight,
            GetFallbackViewportWidthDips(),
            GetFallbackViewportHeightDips(),
            dpi.DpiScaleX,
            dpi.DpiScaleY);
    }

    private double GetFallbackViewportWidthDips()
    {
        if (ActualWidth > 1.0) return ActualWidth;
        if (!double.IsNaN(Width) && Width > 1.0) return Width;
        return MinWidth;
    }

    private double GetFallbackViewportHeightDips()
    {
        var menuHeight = TopChrome is { ActualHeight: > 1.0 }
            ? TopChrome.ActualHeight
            : DefaultTopChromeHeightDips;
        var toolbarHeight = ToolbarHost is { ActualHeight: > 1.0 }
            ? ToolbarHost.ActualHeight
            : DefaultToolbarHeightDips;
        var chromeHeight = menuHeight + toolbarHeight;
        if (ActualHeight > chromeHeight + 1.0) return ActualHeight - chromeHeight;
        if (!double.IsNaN(Height) && Height > chromeHeight + 1.0) return Height - chromeHeight;
        return Math.Max(1.0, MinHeight - chromeHeight);
    }

    private SKPoint ToPixelPoint(WpfPoint point)
    {
        var dpi = VisualTreeHelper.GetDpi(ImageSurface);
        return new SKPoint((float)(point.X * dpi.DpiScaleX), (float)(point.Y * dpi.DpiScaleY));
    }

    internal static readonly TimeSpan InteractivePaintWindow = TimeSpan.FromMilliseconds(150);

    /// <summary>
    /// Trilinear (blended) mipmap sampling costs ~55 ms per CPU paint of a fitted 24 MP image,
    /// nearest-level sampling ~5 ms. Paints that follow each other quickly (pan, wheel zoom,
    /// resize, animation) use the fast mode; one full-quality paint follows when they stop.
    /// </summary>
    private SKSamplingOptions GetPaintSamplingOptions()
    {
        var sampling = GetRenderSamplingOptions();
        var now = Stopwatch.GetTimestamp();
        var isInteractive = Stopwatch.GetElapsedTime(_lastImagePaintTimestamp, now) < InteractivePaintWindow;
        _lastImagePaintTimestamp = now;
        if (!isInteractive || sampling.Mipmap != SKMipmapMode.Linear)
        {
            return sampling;
        }

        _qualityRepaintTimer ??= CreateQualityRepaintTimer();
        _qualityRepaintTimer.Stop();
        _qualityRepaintTimer.Start();
        return new SKSamplingOptions(sampling.Filter, SKMipmapMode.Nearest);
    }

    private DispatcherTimer CreateQualityRepaintTimer()
    {
        var timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = InteractivePaintWindow };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            // Reset so the refining paint is not itself treated as interactive.
            _lastImagePaintTimestamp = 0;
            if (_contentMode == ViewerContentMode.Image) ImageSurface.InvalidateVisual();
        };
        return timer;
    }

    private SKSamplingOptions GetRenderSamplingOptions()
    {
        return !_useSmoothSampling && _viewerState.Zoom > 1.0
            ? new SKSamplingOptions(SKFilterMode.Nearest, SKMipmapMode.None)
            : new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear);
    }

    private bool HasPendingRotation => _pendingRotationQuarterTurns != 0;

    private void RotatePreview(int quarterTurnDelta)
    {
        if (!CanRotateCurrentImage() || _image is null)
        {
            UpdateRotationControls();
            return;
        }

        StopPanning();
        _pendingRotationQuarterTurns = ImageRotation.NormalizeQuarterTurns(
            _pendingRotationQuarterTurns + quarterTurnDelta);
        var displaySize = ImageRotation.GetRotatedSize(
            _image.Width,
            _image.Height,
            _pendingRotationQuarterTurns);
        _viewerState.SetImage(displaySize.Width, displaySize.Height, fitToWindow: true);
        UpdateRotationControls();
        UpdateZoomText();
        InvalidateViewer();
    }

    private void DiscardPendingRotation(bool refitImage)
    {
        if (!HasPendingRotation)
        {
            UpdateRotationControls();
            return;
        }

        _pendingRotationQuarterTurns = 0;
        if (refitImage && _image is not null)
        {
            _viewerState.SetImage(_image.Width, _image.Height, fitToWindow: true);
            UpdateZoomText();
            InvalidateViewer();
        }

        UpdateRotationControls();
    }

    private void ResetModelView()
    {
        // Drag and wheel input waits until no more input is pending. Whatever was made before the
        // reset must not be applied after it, or the view ends up away from the starting position.
        (_pendingOrbitX, _pendingOrbitY, _pendingModelZoom) = (0, 0, 1);
        _modelRenderer?.ResetView();
        UpdateZoomText();
    }

    private void ToggleActualPixels()
    {
        if (_contentMode == ViewerContentMode.Model)
        {
            ResetModelView();
            return;
        }
        if (_image is null) return;
        if (!IsDisplayedImageCurrent())
        {
            return;
        }

        if (_contentMode == ViewerContentMode.GpuLargeImage)
        {
            if (Math.Abs(_viewerState.Zoom - _viewerState.FitZoom) < ActualPixelZoomTolerance)
            {
                _viewerState.SetActualPixels();
            }
            else
            {
                _viewerState.FitToWindow();
            }

            UpdateZoomText();
            InvalidateViewer();
            return;
        }

        if (_viewerState.FitsAtActualPixels)
        {
            if (_viewerState.Zoom > 1.0 + ActualPixelZoomTolerance)
            {
                _viewerState.SetActualPixels();
                UpdateZoomText();
                InvalidateViewer();
            }

            return;
        }

        if (!_image.IsFullResolution)
        {
            var path = _navigator.CurrentPath;
            if (path is not null && TryApplyCachedFullResolution(path, setActualPixels: true))
            {
                return;
            }

            _setActualPixelsAfterFullLoad = true;
            _viewerState.SetActualPixels();
            UpdateZoomText();
            InvalidateViewer();
            if (path is not null)
            {
                ShowCurrentPreviewFullResolutionLoading();
                StartBackgroundFullResolutionWarmup(path);
            }

            return;
        }

        if (Math.Abs(_viewerState.Zoom - _viewerState.FitZoom) < 0.0001)
        {
            _viewerState.SetActualPixels();
        }
        else
        {
            _viewerState.FitToWindow();
        }

        UpdateZoomText();
        InvalidateViewer();
    }

    private DecodedImage? TryTakePreload(string path)
    {
        if (_fullPreloadCache.TryTake(path, out var full))
        {
            return full;
        }

        return _previewPreloadCache.TryTake(path, out var preview) ? preview : null;
    }

    private void RemovePreloadedImage(string path)
    {
        _fullPreloadCache.Remove(path);
        _previewPreloadCache.Remove(path);
    }

    private bool TryApplyCachedFullResolution(string path, bool setActualPixels)
    {
        var currentPath = _navigator.CurrentPath;
        if (currentPath is null ||
            !currentPath.Equals(path, StringComparison.OrdinalIgnoreCase) ||
            _image is not { IsFullResolution: false } ||
            !_image.Metadata.Path.Equals(path, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (!_fullPreloadCache.TryTake(path, out var full) || full is null)
        {
            return false;
        }

        SetImage(full, fitToWindow: false);
        if (setActualPixels)
        {
            if (_viewerState.Mode != ViewerFitMode.ActualPixels)
            {
                _viewerState.SetActualPixels();
            }

            _setActualPixelsAfterFullLoad = false;
            UpdateZoomText();
            InvalidateViewer();
        }

        return true;
    }

    private bool IsCurrentPreviewAwaitingFullResolution =>
        _image is { IsFullResolution: false } && _isCurrentPreviewAwaitingFullResolution;

    private void ShowCurrentPreviewFullResolutionLoading()
    {
        if (_image is not { IsFullResolution: false })
        {
            return;
        }

        StopPanning();
        _isCurrentPreviewAwaitingFullResolution = true;
        ShowStatus(LocalizedText.Get(LocalizedText.Loading));
    }

    private LoadSession StartLoadSession(int generation)
    {
        _loadSession?.CancelAndDisposeWhenInactive();
        var session = new LoadSession(generation);
        _loadSession = session;
        return session;
    }

    private void StartFullResolutionLoad(string path, LoadSession session)
    {
        if (!session.TryAddReference())
        {
            return;
        }

        _ = LoadFullResolutionAsync(path, session);
    }

    private void StartBackgroundFullResolutionWarmup(string path)
    {
        if (_isClosing)
        {
            return;
        }

        if (_fullPreloadCache.ContainsFullResolution(path))
        {
            TryApplyCachedFullResolution(path, setActualPixels: _setActualPixelsAfterFullLoad);
            return;
        }

        var startGeneration = Volatile.Read(ref _loadGeneration);
        var maxDecodedBytes = GetInteractiveDecodedByteLimit();
        Task warmupTask;
        CancellationToken token;
        lock (_backgroundFullWarmupGate)
        {
            if (!_backgroundFullWarmups.Add(path))
            {
                return;
            }

            token = _backgroundFullWarmupCts.Token;
            warmupTask = Task.Run(
                async () =>
                {
                    DecodedImage? full = null;
                    try
                    {
                        full = await DecodeFullResolutionExclusiveAsync(
                            path,
                            token,
                            shouldContinue: () => IsCurrentWarmup(path, startGeneration, token),
                            schedulePreloadsWhenIdle: false,
                            maxDecodedBytes: maxDecodedBytes,
                            waitForGate: true,
                            decoderFilter: null);
                        if (full is null || token.IsCancellationRequested)
                        {
                            full?.Dispose();
                            return;
                        }

                        var handedOff = false;
                        await TryDispatchAsync(() =>
                        {
                            if (_isClosing)
                            {
                                return;
                            }

                            var currentPath = _navigator.CurrentPath;
                            if (currentPath is not null &&
                                startGeneration == Volatile.Read(ref _loadGeneration) &&
                                currentPath.Equals(path, StringComparison.OrdinalIgnoreCase) &&
                                _image is { IsFullResolution: false } &&
                                _image.Metadata.Path.Equals(path, StringComparison.OrdinalIgnoreCase))
                            {
                                SetImage(full, fitToWindow: false);
                                if (_setActualPixelsAfterFullLoad)
                                {
                                    _setActualPixelsAfterFullLoad = false;
                                    UpdateZoomText();
                                    InvalidateViewer();
                                }

                                handedOff = true;
                                full = null;
                            }
                        });

                        if (!handedOff && full is not null)
                        {
                            await TryDispatchAsync(() =>
                            {
                                if (_isClosing || token.IsCancellationRequested)
                                {
                                    return;
                                }

                                ApplyPreloadCacheBudget();
                                _fullPreloadCache.Store(path, full, evictionPriority: 0);
                                full = null;
                            });

                            full?.Dispose();
                            full = null;
                        }
                    }
                    catch (OperationCanceledException)
                    {
                        full?.Dispose();
                    }
                    catch (Exception ex)
                    {
                        full?.Dispose();
                        if (BackgroundExceptionPolicy.IsExpectedShutdownOrCancellation(ex, _isClosing, token))
                        {
                            return;
                        }

                        await TryDispatchAsync(() =>
                        {
                            var currentPath = _navigator.CurrentPath;
                            if (currentPath is not null &&
                                currentPath.Equals(path, StringComparison.OrdinalIgnoreCase) &&
                                _image is { IsFullResolution: false } &&
                                _image.Metadata.Path.Equals(path, StringComparison.OrdinalIgnoreCase))
                            {
                                _setActualPixelsAfterFullLoad = false;
                                _isCurrentPreviewAwaitingFullResolution = false;
                                HideStatus();
                                ShowPreviewOnlyBadge(ex.Message);
                            }
                        });
                        TraceBackgroundError($"Background full warmup failed for '{path}'", ex);
                    }
                    finally
                    {
                        lock (_backgroundFullWarmupGate)
                        {
                            _backgroundFullWarmups.Remove(path);
                        }
                    }
                },
                token);
            _backgroundFullWarmupTasks.Add(warmupTask);
        }

        _ = RemoveBackgroundWarmupTaskWhenDoneAsync(warmupTask);
    }

    private void CancelBackgroundFullWarmups(bool replaceToken = true)
    {
        CancellationTokenSource previousCts;
        Task[] previousTasks;
        lock (_backgroundFullWarmupGate)
        {
            previousCts = _backgroundFullWarmupCts;
            previousCts.Cancel();
            previousTasks = _backgroundFullWarmupTasks.ToArray();
            if (replaceToken)
            {
                _backgroundFullWarmupCts = new CancellationTokenSource();
            }

            _backgroundFullWarmups.Clear();
        }

        _ = DisposeCancellationSourceWhenDoneAsync(previousCts, Task.WhenAll(previousTasks));
    }

    private async Task RemoveBackgroundWarmupTaskWhenDoneAsync(Task task)
    {
        await IgnorePreloadCompletionAsync(task).ConfigureAwait(false);
        lock (_backgroundFullWarmupGate)
        {
            _backgroundFullWarmupTasks.Remove(task);
        }
    }

    private static bool ShouldDeferFullResolution(Mangosteen.Decoding.ImageMetadata metadata)
    {
        return IsRawLikePath(metadata.Path) ||
            ImageMemoryEstimator.EstimateFullDecodeBytes(metadata) >= AutoFullDecodeLimitBytes;
    }

    private static bool IsRawLikePath(string path)
    {
        return ImageFileExtensions.RawImageExtensions.Contains(ImageFileExtensions.NormalizeExtension(path));
    }

    private void ClearForMissingFile()
    {
        _rotationSaveCts?.Cancel();
        _printCts?.Cancel();
        StopCurrentImageInteraction();
        _loadGeneration++;
        _openGeneration++;
        _setActualPixelsAfterFullLoad = false;
        _loadSession?.CancelAndDisposeWhenInactive();
        _loadSession = null;
        CancelPreloadWorker();
        CancelFolderIndexing();
        CancelBackgroundFullWarmups();
        ClearPreloadCaches();
        _navigator.Clear();
        UpdateWindowTitle();
        ClearImage();
        UpdateNavigationButtons();
    }

    private bool RestartFullResolutionLoadForCurrentPreview(bool forceDeferred = false)
    {
        if (_isClosing || _image is not { IsFullResolution: false })
        {
            return false;
        }

        if (!forceDeferred && ShouldDeferFullResolution(_image.Metadata))
        {
            return false;
        }

        var path = _navigator.CurrentPath;
        if (path is null)
        {
            return false;
        }

        CancelBackgroundFullWarmups();
        var generation = ++_loadGeneration;
        var session = StartLoadSession(generation);
        ScheduleSmartPreloads(allowFullPreloads: false);
        StartFullResolutionLoad(path, session);
        session.Release();
        return true;
    }

    private async Task<bool> TryDispatchAsync(Action action)
    {
        if (Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished)
        {
            return false;
        }

        try
        {
            if (Dispatcher.CheckAccess())
            {
                action();
            }
            else
            {
                await Dispatcher.InvokeAsync(action);
            }

            return true;
        }
        catch (TaskCanceledException)
        {
            return false;
        }
        catch (InvalidOperationException) when (Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished)
        {
            return false;
        }
        catch (ObjectDisposedException) when (_isClosing || Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished)
        {
            return false;
        }
    }

    private async Task RunUiCommandAsync(Func<Task> command)
    {
        if (_isClosing)
        {
            return;
        }

        try
        {
            await command();
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            if (BackgroundExceptionPolicy.IsExpectedShutdownOrCancellation(ex, _isClosing))
            {
                return;
            }

            TraceBackgroundError("UI command failed", ex);
            if (!_isClosing)
            {
                ShowStatus(ex.Message);
            }
        }
    }

    private void UpdateAutoRefreshWatcher()
    {
        if (!_isAutoRefreshEnabled || _isClosing)
        {
            DisposeAutoRefreshWatcher();
            return;
        }

        var path = _navigator.CurrentPath;
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            DisposeAutoRefreshWatcher();
            return;
        }

        var fullPath = Path.GetFullPath(path);
        if (string.Equals(_autoRefreshPath, fullPath, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        DisposeAutoRefreshWatcher();

        var directory = Path.GetDirectoryName(fullPath);
        var fileName = Path.GetFileName(fullPath);
        if (string.IsNullOrWhiteSpace(directory) || string.IsNullOrWhiteSpace(fileName))
        {
            return;
        }

        try
        {
            var watcher = new FileSystemWatcher(directory, fileName)
            {
                IncludeSubdirectories = false,
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.Size
            };
            watcher.Changed += AutoRefreshWatcher_Changed;
            watcher.Created += AutoRefreshWatcher_Changed;
            watcher.Renamed += AutoRefreshWatcher_Renamed;
            watcher.Deleted += AutoRefreshWatcher_Changed;
            watcher.EnableRaisingEvents = true;

            _autoRefreshWatcher = watcher;
            _autoRefreshPath = fullPath;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            TraceBackgroundError($"Failed to watch '{fullPath}' for changes", ex);
            DisposeAutoRefreshWatcher();
        }
    }

    private void DisposeAutoRefreshWatcher()
    {
        _autoRefreshTimer.Stop();
        if (_autoRefreshWatcher is not null)
        {
            _autoRefreshWatcher.EnableRaisingEvents = false;
            _autoRefreshWatcher.Changed -= AutoRefreshWatcher_Changed;
            _autoRefreshWatcher.Created -= AutoRefreshWatcher_Changed;
            _autoRefreshWatcher.Renamed -= AutoRefreshWatcher_Renamed;
            _autoRefreshWatcher.Deleted -= AutoRefreshWatcher_Changed;
            _autoRefreshWatcher.Dispose();
        }

        _autoRefreshWatcher = null;
        _autoRefreshPath = null;
    }

    private void AutoRefreshWatcher_Changed(object sender, FileSystemEventArgs e)
    {
        if (IsAutoRefreshEventForCurrentPath(e.FullPath))
        {
            _ = TryDispatchAsync(ScheduleAutoRefreshReload);
        }
    }

    private void AutoRefreshWatcher_Renamed(object sender, RenamedEventArgs e)
    {
        if (IsAutoRefreshEventForCurrentPath(e.FullPath) ||
            IsAutoRefreshEventForCurrentPath(e.OldFullPath))
        {
            _ = TryDispatchAsync(ScheduleAutoRefreshReload);
        }
    }

    private bool IsAutoRefreshEventForCurrentPath(string path)
    {
        if (string.IsNullOrWhiteSpace(_autoRefreshPath) || string.IsNullOrWhiteSpace(path))
        {
            return false;
        }

        try
        {
            return Path.GetFullPath(path).Equals(_autoRefreshPath, StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }

    private void ScheduleAutoRefreshReload()
    {
        if (_isClosing || !_isAutoRefreshEnabled || _isApplyingRotation)
        {
            return;
        }

        _autoRefreshTimer.Stop();
        _autoRefreshTimer.Start();
    }

    private async void AutoRefreshTimer_Tick(object? sender, EventArgs e)
    {
        _autoRefreshTimer.Stop();
        if (_isClosing || !_isAutoRefreshEnabled || _isAutoRefreshReloading || _isApplyingRotation)
        {
            return;
        }

        var path = _navigator.CurrentPath;
        if (string.IsNullOrWhiteSpace(path) ||
            !File.Exists(path) ||
            !IsAutoRefreshEventForCurrentPath(path))
        {
            UpdateAutoRefreshWatcher();
            return;
        }

        _isAutoRefreshReloading = true;
        try
        {
            DiscardPendingRotation(refitImage: false);
            RemovePreloadedImage(path);
            await RunUiCommandAsync(() => LoadCurrentImageAsync(fitToWindow: false));
        }
        finally
        {
            _isAutoRefreshReloading = false;
        }
    }

    private void StartFolderIndexing(string path, int openGeneration)
    {
        if (_isClosing || IsNetworkPath(path))
        {
            return;
        }

        StartupDiagnostics.Mark("folder_index.start", Path.GetFileName(path));
        var cts = new CancellationTokenSource();
        _folderIndexCts = cts;
        _ = LoadFolderIndexAsync(path, openGeneration, cts);
    }

    private void QueueFolderIndexingAfterFirstPreview(string path, int openGeneration)
    {
        if (_isClosing || openGeneration != _openGeneration)
        {
            return;
        }

        _ = Dispatcher.BeginInvoke(
            () =>
            {
                if (!_isClosing && openGeneration == _openGeneration)
                {
                    StartFolderIndexing(path, openGeneration);
                }
            },
            DispatcherPriority.Background);
    }

    private async Task LoadFolderIndexAsync(string path, int openGeneration, CancellationTokenSource cts)
    {
        var token = cts.Token;
        var supportedExtensions = ImageFileExtensions.BuildFolderScanExtensions(GetSupportedContentExtensions(), path);

        try
        {
            var snapshot = await Task.Run(
                () => ImageNavigator.ScanFolderFor(path, supportedExtensions, token),
                token);

            if (token.IsCancellationRequested || openGeneration != _openGeneration)
            {
                return;
            }

            _navigator.Apply(snapshot);
            UpdateNavigationButtons();
            StartupDiagnostics.Mark("folder_index.applied", $"{Path.GetFileName(path)} count={snapshot.Files.Count}");
            if (_image is not null || _contentMode == ViewerContentMode.Model)
            {
                ScheduleSmartPreloads(allowFullPreloads: !IsFullDecodeInProgress);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            if (BackgroundExceptionPolicy.IsExpectedShutdownOrCancellation(ex, _isClosing, token))
            {
                return;
            }

            TraceBackgroundError("Folder indexing failed", ex);
            // Keep the opened file usable even if folder indexing fails.
        }
        finally
        {
            cts.Dispose();
            if (ReferenceEquals(_folderIndexCts, cts))
            {
                _folderIndexCts = null;
            }
        }
    }

    private void CancelFolderIndexing()
    {
        _folderIndexCts?.Cancel();
        _folderIndexCts = null;
    }

    private void CancelUpdateCheck()
    {
        _updateCheckCts?.Cancel();
        _updateCheckCts?.Dispose();
        _updateCheckCts = null;
    }

    private void ScheduleSmartPreloads(bool allowFullPreloads)
    {
        if (_isClosing) return;
        if (!_isPreloadEnabled) return;

        var budgetBytes = GetSelectedPreloadBudgetBytes();
        var profile = GetSelectedPreloadProfile();
        var largeFullLimit = Math.Max(
            0,
            DecodeMemoryPolicy.GetLargeFullPreloadLimit(budgetBytes) + profile.LargeFullPreloadLimitAdjustment);
        var previewDecodeLimit = DecodeMemoryPolicy.GetPreloadDecodeLimit(budgetBytes);
        var fullDecodeLimit = DecodeMemoryPolicy.GetFullPreloadDecodeLimit(budgetBytes);
        ApplyPreloadCacheBudget(budgetBytes);

        var previewSize = GetViewportPixelSize();
        var currentPath = _navigator.CurrentPath;
        var scheduledLoadGeneration = _loadGeneration;
        var paths = _navigator.GetLookaroundPaths(profile.ForwardCount, profile.BackwardCount)
            .Where(path => currentPath is null || !path.Equals(currentPath, StringComparison.OrdinalIgnoreCase))
            .ToArray();
        if (paths.Length == 0) return;

        CancellationToken token;
        Task previousWorker;
        lock (_preloadWorkerGate)
        {
            if (_isClosing)
            {
                return;
            }

            var previousCts = _preloadCts;
            previousCts.Cancel();
            previousWorker = _preloadWorkerTask;
            _preloadCts = new CancellationTokenSource();
            token = _preloadCts.Token;
            _ = DisposeCancellationSourceWhenDoneAsync(previousCts, previousWorker);

            _preloadWorkerTask = Task.Run(async () =>
            {
                await IgnorePreloadCompletionAsync(previousWorker);
                if (token.IsCancellationRequested) return;

                try
                {
                    await PreloadLookaroundAsync(
                        paths.Where(path => !ModelFileExtensions.IsSupported(path)).ToArray(),
                        previewSize,
                        allowFullPreloads,
                        largeFullLimit,
                        previewDecodeLimit,
                        fullDecodeLimit,
                        profile.FullPreloadLikelyPathLimit,
                        profile.SmallFullPreloadCount,
                        profile.FullPreloadIdleDelayMilliseconds,
                        scheduledLoadGeneration,
                        token);
                    if (paths.Any(ModelFileExtensions.IsSupported))
                    {
                        await Task.Delay(profile.FullPreloadIdleDelayMilliseconds, token);
                        if (scheduledLoadGeneration != Volatile.Read(ref _loadGeneration)) return;
                        var bytes = await _modelFilePreloader.PrefetchAsync(paths, budgetBytes / 16, token);
                        StartupDiagnostics.Mark("model.preload.files", $"bytes={bytes}");
                    }
                }
                catch (OperationCanceledException)
                {
                }
            }, token);
        }
    }

    private static async Task IgnorePreloadCompletionAsync(Task task)
    {
        try
        {
            await task.ConfigureAwait(false);
        }
        catch
        {
        }
    }

    private static async Task DisposeCancellationSourceWhenDoneAsync(CancellationTokenSource source, Task task)
    {
        await IgnorePreloadCompletionAsync(task).ConfigureAwait(false);
        source.Dispose();
    }

    private async Task PreloadLookaroundAsync(
        IReadOnlyList<string> paths,
        PixelSize previewSize,
        bool allowFullPreloads,
        int largeFullLimit,
        long previewDecodeLimit,
        long fullDecodeLimit,
        int fullPreloadLikelyPathLimit,
        int smallFullPreloadCount,
        int fullPreloadIdleDelayMilliseconds,
        int scheduledLoadGeneration,
        CancellationToken token)
    {
        var smallFullPreloads = 0;
        var largeFullPreloads = 0;

        for (var priority = 0; priority < paths.Count; priority++)
        {
            var path = paths[priority];
            token.ThrowIfCancellationRequested();
            if (scheduledLoadGeneration != Volatile.Read(ref _loadGeneration)) return;
            if (_fullPreloadCache.ContainsFullResolution(path)) continue;

            // Each navigation step reschedules this loop over up to 60-120 neighbours; reading
            // every header again (a RAW decoder per RAW file) delayed reaching uncached files.
            var mayPreloadFull = allowFullPreloads && priority < fullPreloadLikelyPathLimit;
            if (_previewPreloadCache.Contains(path) && !mayPreloadFull) continue;

            Mangosteen.Decoding.ImageMetadata metadata;
            try
            {
                if (_previewPreloadCache.TryGetMetadata(path, out var cachedMetadata) && cachedMetadata is not null)
                {
                    metadata = cachedMetadata;
                }
                else if (!PreloadDecoderPolicy.HasPreloadCandidate(Decoders, path, _isClosing, token))
                {
                    continue;
                }
                else
                {
                    metadata = await Decoders.LoadMetadataAsync(path, token, PreloadDecoderPolicy.IsPreloadDecoder);
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                if (BackgroundExceptionPolicy.IsExpectedShutdownOrCancellation(ex, _isClosing, token))
                {
                    return;
                }

                TraceBackgroundError($"Preload metadata failed for '{path}'", ex);
                continue;
            }

            var previewBytes = ImageMemoryEstimator.EstimatePreviewBytes(metadata, previewSize);
            if (!_previewPreloadCache.Contains(path) &&
                !_fullPreloadCache.ContainsFullResolution(path) &&
                _previewPreloadCache.CanStore(path, previewBytes, priority))
            {
                var perPreviewDecodeLimit = DecodeMemoryPolicy.GetPreloadPreviewDecodeLimit(previewBytes, previewDecodeLimit);
                await PreloadPreviewAsync(path, previewSize, perPreviewDecodeLimit, priority, token);
            }
            if (_fullPreloadCache.ContainsFullResolution(path)) continue;

            if (!allowFullPreloads ||
                IsFullDecodeInProgress ||
                scheduledLoadGeneration != Volatile.Read(ref _loadGeneration) ||
                priority >= fullPreloadLikelyPathLimit)
            {
                continue;
            }

            var fullBytes = ImageMemoryEstimator.EstimateFullDecodeBytes(metadata);
            var isSmall = fullBytes <= SmallFullPreloadLimitBytes;
            var isLarge = fullBytes >= LargeImageThresholdBytes;
            var shouldPreloadFull =
                (isSmall && smallFullPreloads < smallFullPreloadCount) ||
                (isLarge && largeFullPreloads < largeFullLimit);

            if (!shouldPreloadFull ||
                fullBytes > fullDecodeLimit ||
                !_fullPreloadCache.CanStore(path, fullBytes, priority))
            {
                continue;
            }

            if (!PreloadDecoderPolicy.HasFullPreloadCandidate(Decoders, path, _isClosing, token))
            {
                continue;
            }

            await Task.Delay(fullPreloadIdleDelayMilliseconds, token);
            if (scheduledLoadGeneration != Volatile.Read(ref _loadGeneration) ||
                IsFullDecodeInProgress ||
                _fullPreloadCache.ContainsFullResolution(path) ||
                !_fullPreloadCache.CanStore(path, fullBytes, priority) ||
                !PreloadDecoderPolicy.HasFullPreloadCandidate(Decoders, path, _isClosing, token))
            {
                continue;
            }

            try
            {
                var full = await DecodeFullResolutionExclusiveAsync(
                    path,
                    token,
                    shouldContinue: null,
                    schedulePreloadsWhenIdle: false,
                    maxDecodedBytes: fullDecodeLimit,
                    waitForGate: false,
                    decoderFilter: PreloadDecoderPolicy.IsFullPreloadDecoder);
                if (token.IsCancellationRequested)
                {
                    full?.Dispose();
                    return;
                }

                if (full is null)
                {
                    continue;
                }

                if (_fullPreloadCache.Store(path, full, priority))
                {
                    if (isSmall)
                    {
                        smallFullPreloads++;
                    }
                    else if (isLarge)
                    {
                        largeFullPreloads++;
                    }
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                if (BackgroundExceptionPolicy.IsExpectedShutdownOrCancellation(ex, _isClosing, token))
                {
                    return;
                }

                TraceBackgroundError($"Full preload failed for '{path}'", ex);
                // Preloading should never affect interactive navigation.
            }
        }
    }

    private async Task PreloadPreviewAsync(
        string path,
        PixelSize previewSize,
        long maxDecodedBytes,
        long priority,
        CancellationToken token)
    {
        if (_previewPreloadCache.Contains(path) || _fullPreloadCache.ContainsFullResolution(path)) return;

        try
        {
            var preview = await Decoders.DecodeAsync(
                new ImageDecodeRequest(path, previewSize, FullResolution: false, MaxDecodedBytes: maxDecodedBytes),
                token,
                PreloadDecoderPolicy.IsPreloadDecoder);
            if (token.IsCancellationRequested)
            {
                preview.Dispose();
                return;
            }

            _previewPreloadCache.Store(path, preview, priority);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            if (BackgroundExceptionPolicy.IsExpectedShutdownOrCancellation(ex, _isClosing, token))
            {
                return;
            }

            TraceBackgroundError($"Preview preload failed for '{path}'", ex);
            // Preloading is opportunistic; failed preview decodes are ignored.
        }
    }

    private void CancelPreloadWorker(bool replaceToken = true)
    {
        lock (_preloadWorkerGate)
        {
            var previousCts = _preloadCts;
            previousCts.Cancel();

            if (replaceToken)
            {
                _preloadCts = new CancellationTokenSource();
            }

            _ = DisposeCancellationSourceWhenDoneAsync(previousCts, _preloadWorkerTask);
        }
    }

    private long GetSelectedPreloadBudgetBytes()
    {
        return Math.Max(1, _preloadBudgetGigabytes) * ImageMemoryEstimator.Gigabyte;
    }

    private PreloadProfile GetSelectedPreloadProfile()
    {
        return _preloadAggressiveness switch
        {
            PreloadAggressiveness.Conservative => new(
                ForwardCount: 20,
                BackwardCount: 4,
                FullPreloadLikelyPathLimit: 2,
                SmallFullPreloadCount: 2,
                FullPreloadIdleDelayMilliseconds: 1_800,
                LargeFullPreloadLimitAdjustment: -1),
            PreloadAggressiveness.Aggressive => new(
                ForwardCount: 100,
                BackwardCount: 20,
                FullPreloadLikelyPathLimit: 8,
                SmallFullPreloadCount: 10,
                FullPreloadIdleDelayMilliseconds: 400,
                LargeFullPreloadLimitAdjustment: 2),
            _ => new(
                ForwardCount: BalancedForwardPreloadCount,
                BackwardCount: BalancedBackwardPreloadCount,
                FullPreloadLikelyPathLimit: BalancedFullPreloadLikelyPathLimit,
                SmallFullPreloadCount: BalancedSmallFullPreloadCount,
                FullPreloadIdleDelayMilliseconds: BalancedFullPreloadIdleDelayMilliseconds,
                LargeFullPreloadLimitAdjustment: 0)
        };
    }

    private void ApplyPreloadCacheBudget(long? selectedBudgetBytes = null)
    {
        var selected = selectedBudgetBytes ?? GetSelectedPreloadBudgetBytes();
        var activeImageBytes = _image?.EstimatedBytes ?? 0;
        var remaining = ImageMemoryEstimator.GetRemainingCacheBudget(selected, activeImageBytes);
        var previewBudget = GetPreviewCacheBudget(selected, remaining);
        _previewPreloadCache.BudgetBytes = previewBudget;
        _fullPreloadCache.BudgetBytes = Math.Max(0, remaining - previewBudget);
    }

    private static long GetPreviewCacheBudget(long selectedBudgetBytes, long remainingCacheBudgetBytes)
    {
        if (remainingCacheBudgetBytes <= 0)
        {
            return 0;
        }

        var desired = Math.Min(
            2L * ImageMemoryEstimator.Gigabyte,
            Math.Max(256L * ImageMemoryEstimator.Megabyte, selectedBudgetBytes / 4));
        return Math.Min(remainingCacheBudgetBytes, desired);
    }

    private void ClearPreloadCaches()
    {
        _fullPreloadCache.Clear();
        _previewPreloadCache.Clear();
        _modelFilePreloader.Clear();
    }

    private long GetInteractiveDecodedByteLimit()
    {
        return DecodeMemoryPolicy.GetInteractiveDecodeLimit(GetSelectedPreloadBudgetBytes());
    }

    private bool IsFullDecodeInProgress => Volatile.Read(ref _fullDecodeTaskCount) > 0;

    private bool IsCurrentLoad(int generation, CancellationToken token)
    {
        return generation == _loadGeneration && !token.IsCancellationRequested;
    }

    private bool IsCurrentWarmup(string path, int generation, CancellationToken token)
    {
        if (generation != Volatile.Read(ref _loadGeneration) || token.IsCancellationRequested)
        {
            return false;
        }

        var currentPath = _navigator.CurrentPath;
        return currentPath is not null && currentPath.Equals(path, StringComparison.OrdinalIgnoreCase);
    }

    private bool IsDisplayedImageCurrent()
    {
        var currentPath = _navigator.CurrentPath;
        return currentPath is not null &&
            _image is not null &&
            _image.Metadata.Path.Equals(currentPath, StringComparison.OrdinalIgnoreCase);
    }

    internal static bool ShouldSchedulePreloadsAfterFullDecode(CancellationToken token, Func<bool>? shouldContinue)
    {
        return !token.IsCancellationRequested && shouldContinue?.Invoke() != false;
    }

    internal static WindowPlacement CalculateInitialWindowPlacement(
        double workAreaLeft,
        double workAreaTop,
        double workAreaWidth,
        double workAreaHeight,
        double minWidth,
        double minHeight,
        double fallbackWidth,
        double fallbackHeight)
    {
        var width = GetInitialWindowDimension(workAreaWidth, minWidth, fallbackWidth);
        var height = GetInitialWindowDimension(workAreaHeight, minHeight, fallbackHeight);
        var left = GetCenteredPosition(workAreaLeft, workAreaWidth, width);
        var top = GetCenteredPosition(workAreaTop, workAreaHeight, height);

        return new WindowPlacement(left, top, width, height);
    }

    private static double GetInitialWindowDimension(double workAreaDimension, double minDimension, double fallbackDimension)
    {
        if (!IsUsableDimension(workAreaDimension))
        {
            return RoundDip(Math.Max(minDimension, fallbackDimension));
        }

        var target = workAreaDimension * InitialWorkAreaCoverage;
        target = Math.Max(target, minDimension);
        target = Math.Min(target, workAreaDimension);
        return RoundDip(target);
    }

    private static double GetCenteredPosition(double workAreaPosition, double workAreaDimension, double windowDimension)
    {
        if (!IsUsableDimension(workAreaDimension))
        {
            return double.IsFinite(workAreaPosition) ? RoundDip(workAreaPosition) : 0.0;
        }

        var position = workAreaPosition + (workAreaDimension - windowDimension) / 2.0;
        return RoundDip(position);
    }

    private static bool IsUsableDimension(double value)
    {
        return double.IsFinite(value) && value > 0.0;
    }

    private static double RoundDip(double value)
    {
        return double.IsFinite(value)
            ? Math.Round(value, MidpointRounding.AwayFromZero)
            : 0.0;
    }

    private static void RequestMemoryCleanup(long releasedBytes)
    {
        if (releasedBytes < CleanupThresholdBytes) return;

        _ = Task.Run(() =>
        {
            GC.Collect(2, GCCollectionMode.Optimized, blocking: false, compacting: false);
            GC.WaitForPendingFinalizers();
        });
    }

    private static void TraceBackgroundError(string context, Exception exception)
    {
        Trace.WriteLine($"{context}: {exception}");
    }

    private nint WindowProc(nint hwnd, int message, nint wParam, nint lParam, ref bool handled)
    {
        if (message == WmGetMinMaxInfo)
        {
            ApplyMaximizedWorkArea(hwnd, lParam);
            handled = true;
        }

        return nint.Zero;
    }

    private static void ApplyNativeRoundedCorners(nint hwnd)
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000))
        {
            return;
        }

        var preference = (int)DwmWindowCornerPreference.Round;
        _ = DwmSetWindowAttribute(
            hwnd,
            DwmWindowCornerPreferenceAttribute,
            ref preference,
            Marshal.SizeOf<int>());
    }

    private static void ApplyMaximizedWorkArea(nint hwnd, nint minMaxInfoPointer)
    {
        var monitor = MonitorFromWindow(hwnd, MonitorDefaultToNearest);
        if (monitor == nint.Zero)
        {
            return;
        }

        var monitorInfo = MonitorInfo.Create();
        if (!GetMonitorInfo(monitor, ref monitorInfo))
        {
            return;
        }

        var minMaxInfo = Marshal.PtrToStructure<MinMaxInfo>(minMaxInfoPointer);
        var workArea = monitorInfo.WorkArea;
        var monitorArea = monitorInfo.MonitorArea;

        minMaxInfo.MaxPosition.X = Math.Abs(workArea.Left - monitorArea.Left);
        minMaxInfo.MaxPosition.Y = Math.Abs(workArea.Top - monitorArea.Top);
        minMaxInfo.MaxSize.X = Math.Abs(workArea.Right - workArea.Left);
        minMaxInfo.MaxSize.Y = Math.Abs(workArea.Bottom - workArea.Top);

        Marshal.StructureToPtr(minMaxInfo, minMaxInfoPointer, fDeleteOld: true);
    }

    private static bool IsNetworkPath(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return false;
        }

        return path.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase) ||
            path.StartsWith(@"\\", StringComparison.Ordinal) &&
            !path.StartsWith(@"\\?\", StringComparison.Ordinal);
    }

    private void UpdateMaximizeRestoreButton()
    {
        var isMaximized = WindowState == WindowState.Maximized;
        MaximizeRestoreIcon.Text = isMaximized ? RestoreWindowIconGlyph : MaximizeWindowIconGlyph;
        MaximizeRestoreButton.ToolTip = LocalizedText.Get(
            isMaximized ? LocalizedText.RestoreWindow : LocalizedText.MaximizeWindow);
        AutomationProperties.SetName(MaximizeRestoreButton, (string)MaximizeRestoreButton.ToolTip);
    }

    private void UpdateActualPixelsIcon()
    {
        var isModel = _contentMode == ViewerContentMode.Model;
        var icon = isModel ? ToolbarIconKind.ResetView
            : _viewerState.Mode != ViewerFitMode.Fit ? ToolbarIconKind.FitToWindow : ToolbarIconKind.ActualPixels;
        var canToggle = !_isApplyingRotation && (isModel ? _modelRenderer?.IsOpen == true : CanToggleActualPixels());
        var brush = GetToolbarIconBrush();
        ActualPixelsButton.IsEnabled = canToggle;
        var label = LocalizedText.Get(isModel ? LocalizedText.ResetView : LocalizedText.ToggleActualPixels);
        ActualPixelsButton.ToolTip = _isApplyingRotation ? LocalizedText.Get(LocalizedText.ApplyingRotation)
            : !canToggle && _image is not null && IsDisplayedImageCurrent()
            ? LocalizedText.Get(LocalizedText.AlreadyActualPixels)
            : $"{label} (1 / F)";
        AutomationProperties.SetName(ActualPixelsButton, label);
        if (_actualPixelsIconKind == icon &&
            _actualPixelsIconEnabled == canToggle &&
            ReferenceEquals(_actualPixelsIconBrush, brush))
        {
            return;
        }

        ActualPixelsButton.Content = ToolbarIcon.Create(icon, brush);
        _actualPixelsIconKind = icon;
        _actualPixelsIconEnabled = canToggle;
        _actualPixelsIconBrush = brush;
    }

    private void UpdateToolbarIcons()
    {
        var iconBrush = GetToolbarIconBrush();
        PreviousButton.Content = ToolbarIcon.Create(ToolbarIconKind.Previous, iconBrush);
        NextButton.Content = ToolbarIcon.Create(ToolbarIconKind.Next, iconBrush);
        ZoomPopupButton.Content = ToolbarIcon.Create(ToolbarIconKind.Zoom, iconBrush);
        RotateLeftButton.Content = ToolbarIcon.Create(ToolbarIconKind.RotateLeft, iconBrush);
        RotateRightButton.Content = ToolbarIcon.Create(ToolbarIconKind.RotateRight, iconBrush);
        ShowInFolderButton.Content = ToolbarIcon.Create(ToolbarIconKind.Folder, iconBrush);
        DeleteButton.Content = ToolbarIcon.Create(ToolbarIconKind.Delete, GetToolbarDangerBrush());
        UpdateActualPixelsIcon();
    }

    private void ApplyTheme(bool isDarkMode)
    {
        _isDarkMode = isDarkMode;
        _viewerBackgroundColor = isDarkMode ? DarkViewerBackground : LightViewerBackground;
        DarkModeMenuItem.IsChecked = isDarkMode;
        DarkModeMenuItem.ToolTip = isDarkMode
            ? LocalizedText.Get(LocalizedText.UseLightMode)
            : LocalizedText.Get(LocalizedText.UseDarkMode);
        ApplyToolbarThemeResources(isDarkMode);

        Background = isDarkMode
            ? CreateBrush(33, 33, 33)
            : CreateBrush(244, 246, 248);

        _modelRenderer?.ApplyTheme(isDarkMode);
        NativeSurfaceMount.Background = Background;
        InvalidateViewer();
        UpdateToolbarIcons();
    }

    private void ApplyToolbarThemeResources(bool isDarkMode)
    {
        Resources["ChromeBackground"] = isDarkMode
            ? CreateBrush(33, 33, 33)
            : CreateBrush(244, 246, 248);
        Resources["ChromeSurfaceBackground"] = isDarkMode
            ? CreateBrush(39, 43, 50)
            : CreateBrush(238, 243, 247);
        Resources["ChromeSurfaceBorder"] = isDarkMode
            ? CreateBrush(62, 69, 80)
            : CreateBrush(215, 223, 231);
        Resources["ChromeButtonForeground"] = isDarkMode
            ? CreateBrush(236, 240, 245)
            : CreateBrush(36, 50, 64);
        Resources["ChromeButtonHoverBackground"] = isDarkMode
            ? CreateBrush(54, 61, 72)
            : CreateBrush(229, 236, 243);
        Resources["ChromeButtonPressedBackground"] = isDarkMode
            ? CreateBrush(64, 72, 84)
            : CreateBrush(215, 225, 234);
        Resources["ChromeCloseHoverBackground"] = CreateBrush(196, 43, 28);
        Resources["ChromeCloseHoverForeground"] = CreateBrush(255, 255, 255);
        Resources["EmptyStateBackground"] = isDarkMode
            ? CreateBrush(14, 255, 255, 255)
            : CreateBrush(12, 36, 50, 64);
        Resources["EmptyStateBorder"] = isDarkMode
            ? CreateBrush(96, 104, 114)
            : CreateBrush(148, 160, 172);
        Resources["EmptyStateIcon"] = isDarkMode
            ? CreateBrush(150, 157, 166)
            : CreateBrush(112, 126, 140);
        Resources["PanelBackground"] = isDarkMode
            ? CreateBrush(43, 47, 54)
            : CreateBrush(255, 255, 255);
        Resources["PanelBorder"] = isDarkMode
            ? CreateBrush(70, 76, 86)
            : CreateBrush(212, 219, 227);
        Resources["PanelSeparator"] = isDarkMode
            ? CreateBrush(62, 68, 78)
            : CreateBrush(226, 232, 238);
        Resources["DockBackground"] = isDarkMode
            ? CreateBrush(42, 44, 48)
            : CreateBrush(252, 252, 253);
        Resources["DockBorder"] = isDarkMode
            ? CreateBrush(78, 81, 87)
            : CreateBrush(203, 208, 215);
        Resources["DockCounterForeground"] = isDarkMode
            ? CreateBrush(196, 201, 208)
            : CreateBrush(79, 88, 100);
        Resources["ControlHoverBackground"] = isDarkMode
            ? CreateBrush(60, 67, 77)
            : CreateBrush(235, 241, 247);
        Resources["ControlPressedBackground"] = isDarkMode
            ? CreateBrush(72, 80, 92)
            : CreateBrush(221, 230, 239);
        Resources["TextPrimary"] = isDarkMode
            ? CreateBrush(236, 240, 245)
            : CreateBrush(36, 50, 64);
        Resources["TextSecondary"] = isDarkMode
            ? CreateBrush(160, 170, 182)
            : CreateBrush(94, 108, 122);
        Resources["TextDisabled"] = isDarkMode
            ? CreateBrush(122, 132, 144)
            : CreateBrush(147, 160, 173);
        Resources["TextDanger"] = isDarkMode
            ? CreateBrush(235, 135, 128)
            : CreateBrush(178, 55, 48);
        Resources["AccentCheckBackground"] = isDarkMode
            ? CreateBrush(52, 72, 94)
            : CreateBrush(232, 241, 251);
        Resources["AccentCheckBorder"] = isDarkMode
            ? CreateBrush(120, 170, 220)
            : CreateBrush(127, 168, 209);
        Resources["BadgeBackground"] = isDarkMode
            ? CreateBrush(58, 53, 38)
            : CreateBrush(255, 247, 228);
        Resources["BadgeBorder"] = isDarkMode
            ? CreateBrush(138, 109, 47)
            : CreateBrush(217, 160, 63);
        Resources["BadgeForeground"] = isDarkMode
            ? CreateBrush(232, 201, 122)
            : CreateBrush(107, 74, 0);
        ApplyContextMenuThemeResources();
    }

    private void ApplyContextMenuThemeResources()
    {
        foreach (var key in new[]
        {
            "PanelBackground",
            "PanelBorder",
            "PanelSeparator",
            "ControlHoverBackground",
            "ControlPressedBackground",
            "TextPrimary",
            "TextSecondary",
            "TextDisabled",
            "TextDanger",
            "AccentCheckBackground",
            "AccentCheckBorder"
        })
        {
            CopyResourceToContextMenu(key);
        }

        ImageContextMenu.Background = GetContextMenuBrush("PanelBackground", Brushes.White);
        ImageContextMenu.BorderBrush = GetContextMenuBrush("PanelBorder", Brushes.LightGray);
        ImageContextMenu.Foreground = GetContextMenuBrush("TextPrimary", Brushes.Black);
    }

    private void CopyResourceToContextMenu(string key)
    {
        if (Resources[key] is not null)
        {
            ImageContextMenu.Resources[key] = Resources[key];
        }
    }

    private Brush GetContextMenuBrush(string key, Brush fallback)
    {
        return ImageContextMenu.Resources[key] as Brush ??
            Resources[key] as Brush ??
            fallback;
    }

    private Brush GetToolbarIconBrush()
    {
        return Resources["TextPrimary"] as Brush ?? Brushes.Black;
    }

    private Brush GetToolbarDangerBrush()
    {
        return Resources["TextDanger"] as Brush ?? Brushes.Firebrick;
    }

    private enum DwmWindowCornerPreference
    {
        Default = 0,
        DoNotRound = 1,
        Round = 2,
        RoundSmall = 3
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Point
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MinMaxInfo
    {
        public Point Reserved;
        public Point MaxSize;
        public Point MaxPosition;
        public Point MinTrackSize;
        public Point MaxTrackSize;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorInfo
    {
        public int Size;
        public Rect MonitorArea;
        public Rect WorkArea;
        public int Flags;

        public static MonitorInfo Create()
        {
            return new MonitorInfo
            {
                Size = Marshal.SizeOf<MonitorInfo>()
            };
        }
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(
        nint hwnd,
        int attribute,
        ref int attributeValue,
        int attributeSize);

    [DllImport("user32.dll")]
    private static extern nint MonitorFromWindow(nint hwnd, int flags);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool GetMonitorInfo(nint monitor, ref MonitorInfo monitorInfo);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetForegroundWindow(nint windowHandle);

    [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool SystemParametersInfo(
        int action,
        int parameter,
        string value,
        int update);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SHObjectProperties(
        nint ownerWindow,
        uint objectType,
        string objectName,
        string? propertyPage);

    private static SolidColorBrush CreateBrush(byte red, byte green, byte blue)
    {
        return CreateBrush(255, red, green, blue);
    }

    private static SolidColorBrush CreateBrush(byte alpha, byte red, byte green, byte blue)
    {
        var brush = new SolidColorBrush(Color.FromArgb(alpha, red, green, blue));
        if (brush.CanFreeze)
        {
            brush.Freeze();
        }

        return brush;
    }

    private void UpdateNavigationButtons()
    {
        PreviousButton.IsEnabled = !_isApplyingRotation && _navigator.CanMovePrevious;
        NextButton.IsEnabled = !_isApplyingRotation && _navigator.CanMoveNext;
        UpdateActualPixelsIcon();
        ShowInFolderButton.IsEnabled = !_isApplyingRotation && CanShowCurrentImageInFolder();
        var canDelete = !_isApplyingRotation && CanDeleteCurrentImage();
        DeleteButton.IsEnabled = canDelete;
        DeleteMenuItem.IsEnabled = canDelete;
        PrintMenuItem.IsEnabled = !_isApplyingRotation && CanPrintCurrentImage();
        UpdateRotationControls();
        UpdateImageContextMenuItems();
        UpdateImagePositionText();
        UpdateAutoRefreshWatcher();
        UpdateZoomText();
        UpdateDisabledToolbarTooltips();
    }

    private void UpdateDisabledToolbarTooltips()
    {
        PreviousButton.ToolTip = PreviousButton.IsEnabled
            ? $"{LocalizedText.Get(LocalizedText.PreviousImage)} (←)"
            : LocalizedText.Get(LocalizedText.NoPreviousFile);
        NextButton.ToolTip = NextButton.IsEnabled
            ? $"{LocalizedText.Get(LocalizedText.NextImage)} (→)"
            : LocalizedText.Get(LocalizedText.NoNextFile);
        ShowInFolderButton.ToolTip = LocalizedText.Get(ShowInFolderButton.IsEnabled ? LocalizedText.ShowImageInFolder : LocalizedText.NoFileOpen);
        DeleteButton.ToolTip = DeleteButton.IsEnabled
            ? $"{LocalizedText.Get(LocalizedText.DeleteImage)} (Del)"
            : LocalizedText.Get(LocalizedText.NoFileOpen);
        RotateLeftButton.ToolTip = LocalizedText.Get(RotateLeftButton.IsEnabled ? LocalizedText.RotateLeft : LocalizedText.RotationUnavailable);
        RotateRightButton.ToolTip = LocalizedText.Get(RotateRightButton.IsEnabled ? LocalizedText.RotateRight : LocalizedText.RotationUnavailable);
        if (!ActualPixelsButton.IsEnabled && _image is null) ActualPixelsButton.ToolTip = LocalizedText.Get(LocalizedText.NoFileOpen);
        if (_isApplyingRotation)
        {
            foreach (var button in new[] { PreviousButton, NextButton, ShowInFolderButton, DeleteButton, RotateLeftButton, RotateRightButton, ActualPixelsButton })
                button.ToolTip = LocalizedText.Get(LocalizedText.ApplyingRotation);
        }
    }

    private void UpdateImagePositionText()
    {
        if (_navigator.CurrentIndex >= 0 && _navigator.Files.Count > 0)
        {
            ImagePositionText.Text = LocalizedText.Format(
                LocalizedText.ImagePositionFormat,
                _navigator.CurrentIndex + 1,
                _navigator.Files.Count);
            ImagePositionText.Visibility = Visibility.Visible;
            ImagePositionText.ToolTip = ImagePositionText.Text;
            return;
        }

        ImagePositionText.Text = string.Empty;
        ImagePositionText.Visibility = Visibility.Hidden;
        ImagePositionText.ToolTip = null;
    }

    private void UpdateZoomText()
    {
        var zoom = _contentMode == ViewerContentMode.Model ? _modelRenderer?.ZoomFactor ?? 1 : _viewerState.Zoom;
        _isUpdatingZoomText = true;
        try { ZoomText.Text = CanAdjustZoom ? $"{zoom * 100:0}%" : "-"; }
        finally { _isUpdatingZoomText = false; }
        _isZoomTextDirty = false;
        ZoomText.IsEnabled = CanAdjustZoom;
        UpdateZoomSlider();
        UpdateActualPixelsIcon();
        UpdateToolbarDensity();
    }

    private void UpdateZoomSlider()
    {
        if (ZoomSlider is null)
        {
            return;
        }

        _isUpdatingZoomSlider = true;
        try
        {
            ZoomSlider.Minimum = ZoomSliderMinimumValue;
            ZoomSlider.Maximum = ZoomSliderMaximumValue;
            ZoomSlider.IsEnabled = CanAdjustZoom;
            ZoomSlider.Opacity = CanAdjustZoom ? 1 : 0.42;
            ZoomSlider.Value = !CanAdjustZoom
                ? ZoomSliderMinimumValue
                : GetSliderValueFromZoom(_contentMode == ViewerContentMode.Model ? _modelRenderer?.ZoomFactor ?? 1 : _viewerState.Zoom);
        }
        finally
        {
            _isUpdatingZoomSlider = false;
        }
    }

    private double GetSliderValueFromZoom(double zoom)
    {
        var minimumZoom = GetSliderMinimumZoom();
        var maximumZoom = GetSliderMaximumZoom();
        if (maximumZoom <= minimumZoom)
        {
            return ZoomSliderMaximumValue;
        }

        var clampedZoom = Math.Clamp(zoom, minimumZoom, maximumZoom);
        var t = Math.Log(clampedZoom / minimumZoom) / Math.Log(maximumZoom / minimumZoom);
        return Math.Clamp(t, 0.0, 1.0) * ZoomSliderMaximumValue;
    }

    private double GetZoomFromSliderValue(double sliderValue)
    {
        var minimumZoom = GetSliderMinimumZoom();
        var maximumZoom = GetSliderMaximumZoom();
        if (maximumZoom <= minimumZoom)
        {
            return minimumZoom;
        }

        var t = Math.Clamp(sliderValue, ZoomSliderMinimumValue, ZoomSliderMaximumValue) / ZoomSliderMaximumValue;
        return minimumZoom * Math.Pow(maximumZoom / minimumZoom, t);
    }

    private double GetSliderMinimumZoom()
    {
        return _contentMode == ViewerContentMode.Model
            ? F3dModelRenderer.MinimumZoom
            : Math.Clamp(_viewerState.FitZoom, MinimumSliderZoom, ViewerState.MaximumZoom);
    }

    private double GetSliderMaximumZoom() => _contentMode == ViewerContentMode.Model
        ? F3dModelRenderer.MaximumZoom : ViewerState.MaximumZoom;

    private bool CanToggleActualPixels()
    {
        if (_contentMode == ViewerContentMode.Model)
        {
            return false;
        }

        return CanToggleActualPixelsForState(
            _image is not null,
            _contentMode == ViewerContentMode.GpuLargeImage || (_image?.IsFullResolution ?? false),
            _viewerState.FitsAtActualPixels,
            _viewerState.Zoom,
            _viewerState.Mode);
    }

    internal static bool CanToggleActualPixelsForState(
        bool hasImage,
        bool isFullResolution,
        bool fitsAtActualPixels,
        double zoom,
        ViewerFitMode mode)
    {
        if (!hasImage)
        {
            return false;
        }

        if (!isFullResolution)
        {
            return true;
        }

        if (!fitsAtActualPixels)
        {
            return true;
        }

        return mode != ViewerFitMode.Fit ||
            zoom < 1.0 - ActualPixelZoomTolerance ||
            zoom > 1.0 + ActualPixelZoomTolerance;
    }

    private bool CanDeleteCurrentImage()
    {
        var path = _navigator.CurrentPath;
        return !_isApplyingRotation && path is not null && File.Exists(path);
    }

    private bool CanUseCurrentImageFile()
    {
        return GetExistingCurrentImagePath() is not null;
    }

    private bool CanSetCurrentImageAsDesktopBackground()
    {
        return _contentMode != ViewerContentMode.Model && CanUseCurrentImageFile();
    }

    private bool CanCopyCurrentImage()
    {
        return _contentMode == ViewerContentMode.Image && _image is not null && IsDisplayedImageCurrent();
    }

    private bool CanPrintCurrentImage()
    {
        return !_isPrinting && !_isApplyingRotation &&
            _contentMode != ViewerContentMode.Model && _image is not null && IsDisplayedImageCurrent();
    }

    private bool CanShowCurrentImageInFolder()
    {
        var path = _navigator.CurrentPath;
        if (string.IsNullOrWhiteSpace(path))
        {
            return false;
        }

        if (File.Exists(path))
        {
            return true;
        }

        var directory = Path.GetDirectoryName(path);
        return !string.IsNullOrWhiteSpace(directory) && Directory.Exists(directory);
    }

    private string? GetExistingCurrentImagePath()
    {
        var path = _navigator.CurrentPath;
        return path is not null && File.Exists(path) ? path : null;
    }

    private void UpdateImageContextMenuItems()
    {
        var canUseFile = CanUseCurrentImageFile();
        ContextOpenWithMenuItem.IsEnabled = canUseFile;
        ContextSetDesktopBackgroundMenuItem.IsEnabled = CanSetCurrentImageAsDesktopBackground();
        ContextOpenFileLocationMenuItem.IsEnabled = CanShowCurrentImageInFolder();
        ContextCopyMenuItem.IsEnabled = CanCopyCurrentImage();
        ContextDeleteMenuItem.IsEnabled = CanDeleteCurrentImage();
        ContextPropertiesMenuItem.IsEnabled = canUseFile;
    }

    private static BitmapSource CreateBitmapSource(SKImage image)
    {
        return ImagePrintPreparation.CreateBitmapSource(image);
    }

    internal static int GetNavigationDeltaForMouseButton(MouseButton button)
    {
        return button switch
        {
            MouseButton.XButton1 => -1,
            MouseButton.XButton2 => 1,
            _ => 0
        };
    }

    private void UpdateToolbarDensity()
    {
        if (ZoomText is null || ZoomSlider is null)
        {
            return;
        }

        ZoomSlider.Visibility = Visibility.Visible;
        ZoomText.Visibility = Visibility.Visible;
    }

    private bool CanOpenFromStatusOverlay()
    {
        return _image is null &&
            _navigator.CurrentPath is null &&
            StatusOverlay.Visibility == Visibility.Visible &&
            EmptyStatePanel.Visibility == Visibility.Visible &&
            string.Equals(StatusText.Text, LocalizedText.Get(LocalizedText.NoImage), StringComparison.Ordinal);
    }

    private void UpdateStatusOverlayOpenState()
    {
        var canOpen = CanOpenFromStatusOverlay();
        StatusOverlay.Cursor = canOpen ? Cursors.Hand : Cursors.Arrow;
        StatusOverlay.ToolTip = canOpen ? LocalizedText.Get(LocalizedText.NoImage) : StatusText.ToolTip;
    }

    private void ShowStatus(string text)
    {
        _imageStatusText = text;
        HidePreviewOnlyBadge();
        RefreshStatusOverlay();
    }

    private void HideStatus()
    {
        _imageStatusText = null;
        RefreshStatusOverlay();
    }

    private void ShowUpdateStatus(string text)
    {
        _updateStatusText = text;
        HideUpdateDownloadProgress();
        RefreshStatusOverlay();
    }

    private void RestoreStatusAfterUpdateCheck()
    {
        _updateStatusText = null;
        HideUpdateDownloadProgress();
        RefreshStatusOverlay();
    }

    private void RefreshStatusOverlay()
    {
        // Updates own the overlay until they finish; navigation still records the latest image status.
        var text = _updateStatusText ?? _imageStatusText;
        if (text is null)
        {
            StatusOverlay.Visibility = Visibility.Collapsed;
            UpdateStatusOverlayOpenState();
            return;
        }

        UpdateStatusOverlayMaxWidth();
        ModelLoadProgressBar.Visibility = _isModelLoadProgressVisible && _updateStatusText is null
            ? Visibility.Visible
            : Visibility.Collapsed;
        var isEmptyState = _updateStatusText is null &&
            string.Equals(text, LocalizedText.Get(LocalizedText.NoImage), StringComparison.Ordinal);
        StatusText.ToolTip = text;
        StatusText.Text = text;
        StatusMessageText.ToolTip = text;
        StatusMessageText.Text = text;
        EmptyStatePanel.Visibility = isEmptyState ? Visibility.Visible : Visibility.Collapsed;
        StatusMessagePanel.Visibility = isEmptyState ? Visibility.Collapsed : Visibility.Visible;
        StatusOverlay.Visibility = Visibility.Visible;
        UpdateStatusOverlayOpenState();
    }

    private void ShowUpdateDownloadProgress(UpdateDownloadProgress progress)
    {
        if (_updateStatusText is null)
        {
            return;
        }

        var hasKnownTotal = progress.TotalBytes is > 0;
        UpdateProgressBar.IsIndeterminate = !hasKnownTotal;
        if (progress.TotalBytes is long totalBytes && totalBytes > 0)
        {
            UpdateProgressBar.Maximum = totalBytes;
            UpdateProgressBar.Value = Math.Clamp(progress.BytesDownloaded, 0, totalBytes);
        }
        else
        {
            UpdateProgressBar.Maximum = 1;
            UpdateProgressBar.Value = 0;
        }

        UpdateProgressDetailsText.Text = FormatUpdateProgressDetails(progress, CultureInfo.CurrentCulture);
        UpdateProgressPanel.Visibility = Visibility.Visible;
    }

    private void HideUpdateDownloadProgress()
    {
        UpdateProgressPanel.Visibility = Visibility.Collapsed;
        UpdateProgressBar.IsIndeterminate = false;
        UpdateProgressBar.Value = 0;
        UpdateProgressDetailsText.Text = string.Empty;
        CancelUpdateButton.IsEnabled = true;
    }

    internal static string FormatUpdateProgressDetails(UpdateDownloadProgress progress, CultureInfo culture)
    {
        ArgumentNullException.ThrowIfNull(culture);

        const double megabyte = 1024.0 * 1024.0;
        var downloadedMegabytes = Math.Max(0, progress.BytesDownloaded) / megabyte;
        if (progress.TotalBytes is long totalBytes && totalBytes > 0)
        {
            var totalMegabytes = totalBytes / megabyte;
            return string.Format(culture, "{0:0.0} MB / {1:0.0} MB", downloadedMegabytes, totalMegabytes);
        }

        return string.Format(culture, "{0:0.0} MB", downloadedMegabytes);
    }

    private void UpdateStatusOverlayMaxWidth()
    {
        var surfaceWidth = ImageSurface.ActualWidth;
        StatusOverlay.MaxWidth = Math.Max(160, surfaceWidth - 80);
        EmptyStatePanel.Width = Math.Clamp(
            surfaceWidth - EmptyStateHorizontalMargin,
            EmptyStateMinimumWidth,
            EmptyStateMaximumWidth);
    }

    private void ShowPreviewOnlyBadge(string details)
    {
        PreviewOnlyBadge.ToolTip = string.IsNullOrWhiteSpace(details)
            ? LocalizedText.Get(LocalizedText.FullResolutionDecodeFailed)
            : LocalizedText.Format(LocalizedText.FullResolutionDecodeFailedFormat, details);
        PreviewOnlyBadge.Visibility = Visibility.Visible;
    }

    private void HidePreviewOnlyBadge()
    {
        PreviewOnlyBadge.Visibility = Visibility.Collapsed;
        PreviewOnlyBadge.ClearValue(ToolTipProperty);
    }

}
