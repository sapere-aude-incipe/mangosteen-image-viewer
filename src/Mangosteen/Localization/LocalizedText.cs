using System.Globalization;
using System.Reflection;
using System.Resources;

namespace Mangosteen.Localization;

internal static class LocalizedText
{
    public const string Performance = nameof(Performance);
    public const string ModelLoadingProgressFormat = nameof(ModelLoadingProgressFormat);
    public const string PreparingModel = nameof(PreparingModel);
    public const string GpuLargeImages = nameof(GpuLargeImages);
    public const string GpuLargeImagesTooltip = nameof(GpuLargeImagesTooltip);
    public const string ResetView = nameof(ResetView);
    public const string ModelView = nameof(ModelView);
    public const string ModelGridAtWorldOrigin = nameof(ModelGridAtWorldOrigin);
    public const string ModelGridAtWorldOriginTooltip = nameof(ModelGridAtWorldOriginTooltip);
    public const string ModelViewerNotInstalled = nameof(ModelViewerNotInstalled);
    public const string LoadingLargeModel = nameof(LoadingLargeModel);
    public const string ModelStatisticsFormat = nameof(ModelStatisticsFormat);
    public const string ModelFacesFormat = nameof(ModelFacesFormat);
    public const string RotationUnavailable = nameof(RotationUnavailable);
    public const string NoFileOpen = nameof(NoFileOpen);
    public const string MinimizeWindow = nameof(MinimizeWindow);
    public const string MaximizeWindow = nameof(MaximizeWindow);
    public const string RestoreWindow = nameof(RestoreWindow);
    public const string CloseWindow = nameof(CloseWindow);
    public const string AlreadyActualPixels = nameof(AlreadyActualPixels);
    public const string NoPreviousFile = nameof(NoPreviousFile);
    public const string NoNextFile = nameof(NoNextFile);
    public const string AllFiles = nameof(AllFiles);
    public const string Aggressive = nameof(Aggressive);
    public const string AppTitle = nameof(AppTitle);
    public const string ApplyRotation = nameof(ApplyRotation);
    public const string ApplyRotationConfirmationFormat = nameof(ApplyRotationConfirmationFormat);
    public const string ApplyingRotation = nameof(ApplyingRotation);
    public const string AutoRefreshCurrentImage = nameof(AutoRefreshCurrentImage);
    public const string AutoRefreshCurrentImageTooltip = nameof(AutoRefreshCurrentImageTooltip);
    public const string Balanced = nameof(Balanced);
    public const string BalancedPreloadTooltip = nameof(BalancedPreloadTooltip);
    public const string CancelUpdate = nameof(CancelUpdate);
    public const string CheckForUpdates = nameof(CheckForUpdates);
    public const string CheckForUpdatesTooltip = nameof(CheckForUpdatesTooltip);
    public const string CheckingForUpdates = nameof(CheckingForUpdates);
    public const string Conservative = nameof(Conservative);
    public const string ConservativePreloadTooltip = nameof(ConservativePreloadTooltip);
    public const string DeleteImage = nameof(DeleteImage);
    public const string DeleteImageConfirmationFormat = nameof(DeleteImageConfirmationFormat);
    public const string DownloadingUpdate = nameof(DownloadingUpdate);
    public const string Exit = nameof(Exit);
    public const string FileNotFoundFormat = nameof(FileNotFoundFormat);
    public const string FileMenu = nameof(FileMenu);
    public const string FullResolutionDecodeFailed = nameof(FullResolutionDecodeFailed);
    public const string FullResolutionDecodeFailedFormat = nameof(FullResolutionDecodeFailedFormat);
    public const string AggressivePreloadTooltip = nameof(AggressivePreloadTooltip);
    public const string HelpMenu = nameof(HelpMenu);
    public const string ImageFiles = nameof(ImageFiles);
    public const string ImagePositionFormat = nameof(ImagePositionFormat);
    public const string KeepReadyInBackground = nameof(KeepReadyInBackground);
    public const string KeepReadyInBackgroundTooltip = nameof(KeepReadyInBackgroundTooltip);
    public const string Loading = nameof(Loading);
    public const string LossyRotationWarning = nameof(LossyRotationWarning);
    public const string Manual = nameof(Manual);
    public const string Nearest = nameof(Nearest);
    public const string NearestUpscalingTooltip = nameof(NearestUpscalingTooltip);
    public const string NextImage = nameof(NextImage);
    public const string No = nameof(No);
    public const string NoImage = nameof(NoImage);
    public const string NoUpdatesAvailableFormat = nameof(NoUpdatesAvailableFormat);
    public const string OpenCommand = nameof(OpenCommand);
    public const string OpenImage = nameof(OpenImage);
    public const string OptionsHelp = nameof(OptionsHelp);
    public const string OptionsHelpDialogText = nameof(OptionsHelpDialogText);
    public const string OptionsHelpDialogTitle = nameof(OptionsHelpDialogTitle);
    public const string OptionsHelpTooltip = nameof(OptionsHelpTooltip);
    public const string OptionsMenu = nameof(OptionsMenu);
    public const string OpenFileLocation = nameof(OpenFileLocation);
    public const string OpenWith = nameof(OpenWith);
    public const string Preload = nameof(Preload);
    public const string PreloadAggressiveness = nameof(PreloadAggressiveness);
    public const string PreloadAggressivenessTooltip = nameof(PreloadAggressivenessTooltip);
    public const string PreloadMemoryBudget = nameof(PreloadMemoryBudget);
    public const string PreloadMemoryBudgetOptionTooltip = nameof(PreloadMemoryBudgetOptionTooltip);
    public const string PreloadMemoryBudgetTooltip = nameof(PreloadMemoryBudgetTooltip);
    public const string PreloadNearbyImages = nameof(PreloadNearbyImages);
    public const string PreloadNearbyImagesTooltip = nameof(PreloadNearbyImagesTooltip);
    public const string PreviewOnly = nameof(PreviewOnly);
    public const string PreviousImage = nameof(PreviousImage);
    public const string PrintCommand = nameof(PrintCommand);
    public const string PngCopyOnlyWarning = nameof(PngCopyOnlyWarning);
    public const string ResetRotation = nameof(ResetRotation);
    public const string RunningInstanceUnavailable = nameof(RunningInstanceUnavailable);
    public const string RotateLeft = nameof(RotateLeft);
    public const string RotateRight = nameof(RotateRight);
    public const string RotatedCopyExistsFormat = nameof(RotatedCopyExistsFormat);
    public const string RotationDialogTitle = nameof(RotationDialogTitle);
    public const string RotationFailedFormat = nameof(RotationFailedFormat);
    public const string SaveAsPng = nameof(SaveAsPng);
    public const string Smooth = nameof(Smooth);
    public const string SmoothUpscalingTooltip = nameof(SmoothUpscalingTooltip);
    public const string ShowImageInFolder = nameof(ShowImageInFolder);
    public const string StartingInstaller = nameof(StartingInstaller);
    public const string StartupRegistrationFailedFormat = nameof(StartupRegistrationFailedFormat);
    public const string Copy = nameof(Copy);
    public const string Properties = nameof(Properties);
    public const string SetAsDesktopBackground = nameof(SetAsDesktopBackground);
    public const string ToggleActualPixels = nameof(ToggleActualPixels);
    public const string ToggleDarkMode = nameof(ToggleDarkMode);
    public const string ToggleSmoothNearestUpscaling = nameof(ToggleSmoothNearestUpscaling);
    public const string UnexpectedError = nameof(UnexpectedError);
    public const string UpdateAvailableInstalledFormat = nameof(UpdateAvailableInstalledFormat);
    public const string UpdateAvailablePortableFormat = nameof(UpdateAvailablePortableFormat);
    public const string UpdateCheckFailedFormat = nameof(UpdateCheckFailedFormat);
    public const string UpdateInstallerMissing = nameof(UpdateInstallerMissing);
    public const string UpdatesDialogTitle = nameof(UpdatesDialogTitle);
    public const string Upscaling = nameof(Upscaling);
    public const string UpscalingTooltip = nameof(UpscalingTooltip);
    public const string UseDarkMode = nameof(UseDarkMode);
    public const string UseLightMode = nameof(UseLightMode);
    public const string Yes = nameof(Yes);
    public const string Zoom = nameof(Zoom);

    private static readonly ResourceManager Resources = new(
        "Mangosteen.Localization.Strings",
        Assembly.GetExecutingAssembly());

    public static readonly string[] SupportedCultureNames =
    [
        "en",
        "nb-NO",
        "de",
        "fr",
        "es",
        "pt-BR",
        "pl",
        "tr",
        "ja",
        "ko",
        "zh-Hans",
        "zh-Hant",
        "ru"
    ];

    public static readonly string[] Keys =
    [
        ModelView,
        MinimizeWindow,
        MaximizeWindow,
        RestoreWindow,
        CloseWindow,
        ModelGridAtWorldOrigin,
        ModelGridAtWorldOriginTooltip,
        ModelViewerNotInstalled,
        LoadingLargeModel,
        ModelStatisticsFormat,
        ModelFacesFormat,
        AllFiles,
        Aggressive,
        AggressivePreloadTooltip,
        AppTitle,
        ApplyRotation,
        ApplyRotationConfirmationFormat,
        ApplyingRotation,
        AutoRefreshCurrentImage,
        AutoRefreshCurrentImageTooltip,
        Balanced,
        BalancedPreloadTooltip,
        CancelUpdate,
        CheckForUpdates,
        CheckForUpdatesTooltip,
        CheckingForUpdates,
        Conservative,
        ConservativePreloadTooltip,
        DeleteImage,
        DeleteImageConfirmationFormat,
        DownloadingUpdate,
        Exit,
        FileNotFoundFormat,
        FileMenu,
        FullResolutionDecodeFailed,
        FullResolutionDecodeFailedFormat,
        HelpMenu,
        ImageFiles,
        ImagePositionFormat,
        KeepReadyInBackground,
        KeepReadyInBackgroundTooltip,
        Loading,
        LossyRotationWarning,
        Manual,
        Nearest,
        NearestUpscalingTooltip,
        NextImage,
        No,
        NoImage,
        NoUpdatesAvailableFormat,
        OpenCommand,
        OpenImage,
        OptionsHelp,
        OptionsHelpDialogText,
        OptionsHelpDialogTitle,
        OptionsHelpTooltip,
        OptionsMenu,
        OpenFileLocation,
        OpenWith,
        Preload,
        PreloadAggressiveness,
        PreloadAggressivenessTooltip,
        PreloadMemoryBudget,
        PreloadMemoryBudgetOptionTooltip,
        PreloadMemoryBudgetTooltip,
        PreloadNearbyImages,
        PreloadNearbyImagesTooltip,
        PreviewOnly,
        PreviousImage,
        PrintCommand,
        PngCopyOnlyWarning,
        ResetRotation,
        RunningInstanceUnavailable,
        RotateLeft,
        RotateRight,
        RotatedCopyExistsFormat,
        RotationDialogTitle,
        RotationFailedFormat,
        SaveAsPng,
        Smooth,
        SmoothUpscalingTooltip,
        ShowImageInFolder,
        StartingInstaller,
        StartupRegistrationFailedFormat,
        Copy,
        Properties,
        SetAsDesktopBackground,
        ToggleActualPixels,
        ToggleDarkMode,
        ToggleSmoothNearestUpscaling,
        UnexpectedError,
        UpdateAvailableInstalledFormat,
        UpdateAvailablePortableFormat,
        UpdateCheckFailedFormat,
        UpdateInstallerMissing,
        UpdatesDialogTitle,
        Upscaling,
        UpscalingTooltip,
        UseDarkMode,
        UseLightMode,
        Yes,
        GpuLargeImages,
        GpuLargeImagesTooltip,
        ModelLoadingProgressFormat,
        PreparingModel,
        Zoom
    ];

    public static string Get(string key)
    {
        return Get(key, CultureInfo.CurrentUICulture);
    }

    public static string Get(string key, CultureInfo culture)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        ArgumentNullException.ThrowIfNull(culture);

        return Resources.GetString(key, ResolveCulture(culture))
            ?? Resources.GetString(key, CultureInfo.InvariantCulture)
            ?? key;
    }

    public static string Format(string key, params object?[] args)
    {
        return string.Format(CultureInfo.CurrentUICulture, Get(key), args);
    }

    internal static bool HasDefinedValue(string key, CultureInfo culture)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        ArgumentNullException.ThrowIfNull(culture);

        culture = ResolveCulture(culture);
        var resourceCulture = culture.Name.Equals("en", StringComparison.OrdinalIgnoreCase)
            ? CultureInfo.InvariantCulture
            : culture;
        return Resources.GetResourceSet(resourceCulture, createIfNotExists: true, tryParents: false)
            ?.GetString(key) is { Length: > 0 };
    }

    private static CultureInfo ResolveCulture(CultureInfo culture)
    {
        if (culture.Name.Equals("nb", StringComparison.OrdinalIgnoreCase) ||
            culture.Name.Equals("no", StringComparison.OrdinalIgnoreCase))
        {
            return CultureInfo.GetCultureInfo("nb-NO");
        }

        return culture;
    }
}
