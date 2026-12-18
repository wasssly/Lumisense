using System;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Sockets;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Velopack;
using Velopack.Locators;
using Velopack.Sources;

namespace Lumisense;

/// <summary>Транспорт обновлений для установки под Velopack (<see cref="IsManagedInstall"/> == true); у legacy Inno Setup
/// нет package store для delta, для EXE/MSI сохранён отдельный путь с SHA-256.</summary>
internal sealed class VelopackUpdateService
{
    internal const string PackId = "Wasssly.Lumisense";
    internal const string ReleaseChannel = "win";
    // Публичный latest/download ведёт на releases.win.json последнего релиза: SimpleWebSource читает feed напрямую,
    // без GitHub Releases API и его rate limit; workflow публикует feed рядом с full/delta в каждом tag release.
    internal const string PublicReleaseFeedUrl = "https://github.com/wasssly/Lumisense/releases/latest/download/";

#if VELOPACK_LOCAL_FEED_TEST
    // Этот override существует только в ручном test build. В обычном release код ниже
    // не компилируется и переменная среды не может перенаправить пользователей с GitHub.
    internal const string LocalTestFeedEnvironmentVariable = "LUMISENSE_VELOPACK_TEST_FEED";
#endif

    private const long BasePackageSafetyMarginBytes = 128L * 1024 * 1024;

    private readonly UpdateManager _manager;
    private readonly IUpdateSource _source;

    // Feed один — официальный GitHub Release; зеркал feed нет и не планируется (зеркала действуют только для EXE/MSI).
    public VelopackUpdateService()
    {
        _manager = CreateManager(out bool usesLocalTestFeed, out IUpdateSource source);
        _source = source;
        UsesLocalTestFeed = usesLocalTestFeed;
    }

    public bool IsManagedInstall => _manager.IsInstalled;
    public bool UsesLocalTestFeed { get; }

    private static UpdateManager CreateManager(out bool usesLocalTestFeed, out IUpdateSource source)
    {
        var options = new UpdateOptions { ExplicitChannel = ReleaseChannel };
        Program.EnsureVelopackLocator();

#if VELOPACK_LOCAL_FEED_TEST
        string? localFeedPath = Environment.GetEnvironmentVariable(LocalTestFeedEnvironmentVariable);
        if (!string.IsNullOrWhiteSpace(localFeedPath))
        {
            usesLocalTestFeed = true;
            source = new SimpleFileSource(new DirectoryInfo(localFeedPath));
            return new UpdateManager(source, options);
        }
#endif

        usesLocalTestFeed = false;
        // Бета: GithubSource читает список релизов (включая пререлизы) и feed самого нового; без беты feed последнего
        // стабильного релиза без обращений к GitHub API.
        source = UpdateChannel.IncludeBeta
            ? new GithubSource("https://github.com/wasssly/Lumisense", null, true)
            : new SimpleWebSource(PublicReleaseFeedUrl);
        return new UpdateManager(source, options);
    }

    /// <summary>Не обращается к GitHub для Inno Setup, portable и debug-запусков, чтобы не перейти на новую систему
    /// до миграционного релиза.</summary>
    public async Task<VelopackProbeResult> CheckAsync(CancellationToken cancellationToken = default)
    {
        if (!IsManagedInstall)
            return VelopackProbeResult.LegacyInstall();

        try
        {
            // CheckForUpdatesAsync не принимает токен: WaitAsync хотя бы освобождает вызывающего при отмене.
            UpdateInfo? update = await _manager.CheckForUpdatesAsync().WaitAsync(cancellationToken);
            return update is null
                ? VelopackProbeResult.UpToDate()
                : VelopackProbeResult.UpdateAvailable(update);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return VelopackProbeResult.Failed("Проверка отменена.", UpdateFailureKind.Unknown);
        }
        catch (Exception ex)
        {
            Logger.Warn($"Velopack не смог проверить обновление: {ex.Message}");
            return VelopackProbeResult.Failed(ex.Message, ClassifyFailure(ex));
        }
    }

    internal static UpdateFailureKind ClassifyFailure(Exception exception)
    {
        for (Exception? current = exception; current is not null; current = current.InnerException)
        {
            if (current is HttpRequestException or SocketException or TimeoutException or TaskCanceledException)
                return UpdateFailureKind.Network;
            if (current is JsonException or FormatException or InvalidDataException)
                return UpdateFailureKind.InvalidResponse;
        }

        return UpdateFailureKind.Unknown;
    }

    public async Task DownloadAsync(
        UpdateInfo update,
        IProgress<int>? progress = null,
        CancellationToken cancellationToken = default)
    {
        if (!IsManagedInstall)
            throw new InvalidOperationException("Delta-обновление доступно только для установки, созданной Velopack.");

        await _manager.DownloadUpdatesAsync(update, progress is null ? null : progress.Report, cancellationToken);
    }

    /// <summary>Состояние подготовки full package текущей версии: он нужен Velopack как локальная база для delta,
    /// но метод не ищет и не скачивает более новую версию.</summary>
    public async Task<VelopackBasePackagePlan> GetBasePackagePlanAsync(CancellationToken cancellationToken = default)
    {
        Velopack.SemanticVersion? currentVersion = _manager.CurrentVersion;
        if (!IsManagedInstall || currentVersion is null || !VelopackLocator.IsCurrentSet)
            return VelopackBasePackagePlan.Unavailable(VelopackBasePackageStatus.NotManagedInstall);

        IVelopackLocator locator = VelopackLocator.Current;
        VelopackAsset? localPackage = VelopackBasePackagePlan.FindCurrentFullPackage(
            locator.GetLocalPackages(), currentVersion);
        if (localPackage is not null)
            return VelopackBasePackagePlan.Prepared(currentVersion, localPackage);

        VelopackAssetFeed feed = await _source.GetReleaseFeed(
            locator.Log,
            _manager.AppId,
            ReleaseChannel,
            locator.GetOrCreateStagedUserId(),
            latestLocalRelease: null);
        cancellationToken.ThrowIfCancellationRequested();

        VelopackAsset? remotePackage = VelopackBasePackagePlan.FindCurrentFullPackage(
            feed.Assets, currentVersion);
        if (remotePackage is null)
            return VelopackBasePackagePlan.Unavailable(VelopackBasePackageStatus.CurrentPackageUnavailable, currentVersion);

        long requiredBytes = checked(remotePackage.Size + BasePackageSafetyMarginBytes);
        if (!HasSufficientDiskSpace(locator.PackagesDir, requiredBytes))
            return VelopackBasePackagePlan.InsufficientSpace(currentVersion, remotePackage, requiredBytes);

        return VelopackBasePackagePlan.Available(currentVersion, remotePackage, requiredBytes);
    }

    /// <summary>Скачивает и проверяет full package текущей версии в папку Velopack без применения обновления:
    /// TargetFullRelease == CurrentVersion, поэтому pending newer update не возникает.</summary>
    public async Task PrepareBasePackageAsync(
        VelopackBasePackagePlan plan,
        IProgress<int>? progress = null,
        CancellationToken cancellationToken = default)
    {
        if (plan.Status != VelopackBasePackageStatus.Available || plan.FullPackage is null)
            throw new InvalidOperationException("Текущий full package недоступен для подготовки локальной базы.");
        Velopack.SemanticVersion? currentVersion = _manager.CurrentVersion;
        if (!IsManagedInstall || currentVersion is null || plan.CurrentVersion is null ||
            !plan.CurrentVersion.Equals(currentVersion))
            throw new InvalidOperationException("Состояние установки изменилось; обновите информацию о подготовке базы.");

        Logger.Info($"Пользователь начал добровольную подготовку full package {plan.FullPackage.Version} для будущих delta-обновлений.");
        var currentPackage = new UpdateInfo(plan.FullPackage, isDowngrade: false);
        await _manager.DownloadUpdatesAsync(currentPackage, progress is null ? null : progress.Report, cancellationToken);
        Logger.Info($"Добровольная подготовка full package {plan.FullPackage.Version} завершена.");
    }

    public void ApplyAndRestart(UpdateInfo update)
    {
        if (!IsManagedInstall)
            throw new InvalidOperationException("Нельзя применить Velopack-обновление к старой Inno Setup-установке.");

        _manager.ApplyUpdatesAndRestart(update);
    }

    // Если свободное место определить нельзя (сетевой путь и т.п.), не блокируем загрузку: настоящая ошибка
    // диска лучше, чем ложное «недостаточно места».
    internal static bool HasSufficientDiskSpace(string? packagesDirectory, long requiredBytes)
    {
        try
        {
            string? root = string.IsNullOrWhiteSpace(packagesDirectory) ? null : Path.GetPathRoot(packagesDirectory);
            if (string.IsNullOrWhiteSpace(root)) return true;

            return new DriveInfo(root).AvailableFreeSpace >= requiredBytes;
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or UnauthorizedAccessException)
        {
            Logger.Warn($"Не удалось определить свободное место для базового пакета: {ex.Message}");
            return true;
        }
    }
}

internal enum VelopackProbeStatus
{
    LegacyInstall,
    UpToDate,
    UpdateAvailable,
    Error,
}

internal sealed class VelopackProbeResult
{
    private VelopackProbeResult(
        VelopackProbeStatus status,
        UpdateInfo? update = null,
        string? technicalDetail = null,
        UpdateFailureKind failureKind = UpdateFailureKind.None)
    {
        Status = status;
        Update = update;
        TechnicalDetail = technicalDetail;
        FailureKind = failureKind;
    }

    public VelopackProbeStatus Status { get; }
    public UpdateInfo? Update { get; }
    public string? TechnicalDetail { get; }
    public UpdateFailureKind FailureKind { get; }

    public static VelopackProbeResult LegacyInstall() => new(VelopackProbeStatus.LegacyInstall);
    public static VelopackProbeResult UpToDate() => new(VelopackProbeStatus.UpToDate);
    public static VelopackProbeResult UpdateAvailable(UpdateInfo update) => new(VelopackProbeStatus.UpdateAvailable, update);
    public static VelopackProbeResult Failed(string technicalDetail, UpdateFailureKind failureKind) =>
        new(VelopackProbeStatus.Error, technicalDetail: technicalDetail, failureKind: failureKind);
}

internal enum VelopackBasePackageStatus
{
    NotManagedInstall,
    Available,
    Prepared,
    CurrentPackageUnavailable,
    InsufficientDiskSpace,
}

internal sealed class VelopackBasePackagePlan
{
    private VelopackBasePackagePlan(
        VelopackBasePackageStatus status,
        Velopack.SemanticVersion? currentVersion = null,
        VelopackAsset? fullPackage = null,
        long requiredFreeBytes = 0)
    {
        Status = status;
        CurrentVersion = currentVersion;
        FullPackage = fullPackage;
        RequiredFreeBytes = requiredFreeBytes;
    }

    public VelopackBasePackageStatus Status { get; }
    public Velopack.SemanticVersion? CurrentVersion { get; }
    public VelopackAsset? FullPackage { get; }
    public long RequiredFreeBytes { get; }

    public static VelopackBasePackagePlan Available(Velopack.SemanticVersion currentVersion, VelopackAsset fullPackage, long requiredFreeBytes)
        => new(VelopackBasePackageStatus.Available, currentVersion, fullPackage, requiredFreeBytes);

    public static VelopackBasePackagePlan Prepared(Velopack.SemanticVersion currentVersion, VelopackAsset fullPackage)
        => new(VelopackBasePackageStatus.Prepared, currentVersion, fullPackage);

    public static VelopackBasePackagePlan Unavailable(VelopackBasePackageStatus status, Velopack.SemanticVersion? currentVersion = null)
        => new(status, currentVersion);

    public static VelopackBasePackagePlan InsufficientSpace(Velopack.SemanticVersion currentVersion, VelopackAsset fullPackage, long requiredFreeBytes)
        => new(VelopackBasePackageStatus.InsufficientDiskSpace, currentVersion, fullPackage, requiredFreeBytes);

    internal static VelopackAsset? FindCurrentFullPackage(System.Collections.Generic.IEnumerable<VelopackAsset> assets, Velopack.SemanticVersion currentVersion)
        => assets.FirstOrDefault(asset => asset.Type == VelopackAssetType.Full && asset.Version.Equals(currentVersion));
}

/// <summary>Граница миграции: пока приложение запущено из Inno Setup, действует прежняя проверка SHA-256;
/// delta включаются лишь после осознанной установки Velopack MSI в переходном релизе.</summary>
internal static class UpdateMigrationGuard
{
    public static bool IsVelopackManagedInstall()
    {
        try
        {
            return new VelopackUpdateService().IsManagedInstall;
        }
        catch
        {
            return false;
        }
    }

    public static void LogCurrentMode()
    {
        try
        {
            var service = new VelopackUpdateService();
            if (service.IsManagedInstall)
            {
                Logger.Info(service.UsesLocalTestFeed
                    ? "Режим обновлений: Velopack test build (локальный update feed)."
                    : "Режим обновлений: Velopack (доступны full/delta пакеты)."
                );
                return;
            }
        }
        catch
        {
            // Ниже безопасный legacy log, если UpdateManager недоступен вне установки.
        }

        Logger.Info("Режим обновлений: legacy Inno Setup (сохраняется проверенный SHA-256 установщик).");
    }

    /// <summary>Вызывается один раз при первом запуске MSI/Velopack после создания главного окна. Cleanup legacy EXE
    /// отсюда не запускается: карточка Settings → Updates остаётся доступной, единственный шанс не теряется.</summary>
    public static void TryShowFirstRunNotice()
    {
        if (!IsVelopackManagedInstall())
            return;

        // Выбор ярлыка сохраняется до MSI/Velopack-перезапуска и применяется до уведомления; вызывается и после
        // обычного обновления, когда first-run marker уже нет, чтобы предпочтение не терялось между версиями.
        VelopackMigrationLifecycle.TryApplyPendingDesktopShortcutPreference();
        if (!VelopackMigrationLifecycle.TryConsumeFirstRunMarker())
            return;

        try
        {
            string message = LocalizationService.Get(LocalizationKey.UpdateVelopackFirstRunMessage);
            if (LegacyInnoCleanupService.TryFind(out _))
                message += Environment.NewLine + Environment.NewLine +
                           LocalizationService.Get(LocalizationKey.UpdateLegacyCleanupSettingsHint);

            LocalizedMessageBox.Show(
                message,
                LocalizationService.Get(LocalizationKey.UpdateVelopackFirstRunTitle),
                System.Windows.MessageBoxButton.OK,
                System.Windows.MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            Logger.Warn($"Не удалось показать уведомление первого запуска Velopack: {ex.Message}");
        }
    }
}
