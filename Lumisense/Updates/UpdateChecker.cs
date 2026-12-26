using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Velopack;

namespace Lumisense;

public enum UpdateCheckStatus { UpdateAvailable, MsiMigrationAvailable, UpToDate, Error }

// Способ установки определяется фактической моделью, а не версией приложения: Inno Setup —
// полный EXE и SHA-256, Velopack — full/delta .nupkg через UpdateManager.
public enum UpdateDeliveryKind { LegacyInnoSetup, Velopack }

// Причина ошибки передаётся из сетевого слоя без локализованного текста. UI формирует
// понятное RU/EN-сообщение в UpdateFailureExperience, а TechnicalDetail остаётся для журнала.
public enum UpdateFailureKind { None, HttpStatus, InvalidResponse, MissingInstallerChecksum, Network, Unknown, MissingInstaller }

// Результат обращения к GitHub — см. UpdateChecker.CheckAsync
public sealed class UpdateCheckResult
{
    public UpdateCheckStatus Status { get; init; }
    public UpdateDeliveryKind DeliveryKind { get; init; } = UpdateDeliveryKind.LegacyInnoSetup;
    public string CurrentVersion { get; init; } = "";
    public string? LatestVersion { get; init; }

    // Прямая ссылка на versioned .exe-asset release (Inno Setup installer — см.
    // Installer/Lumisense.iss) — то, что реально скачивается и запускается.
    public string? DownloadUrl { get; init; }

    // SHA-256 из поля digest у GitHub Release asset. Установщик не запускается, пока
    // вычисленная при скачивании сумма не совпадёт с опубликованной.
    public string? InstallerSha256 { get; init; }

    // Доступно только в migration-релизах: legacy EXE-копия может по явному согласию
    // пользователя скачать этот MSI и перейти на Velopack. Никакой автозамены нет.
    public string? MsiDownloadUrl { get; init; }
    public string? MsiSha256 { get; init; }

    // Страница релиза на GitHub — на неё ведёт "Подробнее" в диалоге.
    public string? ReleaseNotesUrl { get; init; }

    // Текст описания релиза (Markdown как есть, без рендеринга) — короткая выжимка
    // показывается в диалоге, полностью — по ссылке ReleaseNotesUrl.
    public string? ReleaseNotes { get; init; }

    // Заполняется только для настоящей Velopack-установки. Не сериализуется и не используется
    // legacy Inno Setup-кодом, поэтому старые сценарии отката/переустановки остаются прежними.
    public UpdateInfo? VelopackUpdate { get; init; }

    public UpdateFailureKind FailureKind { get; init; }
    public int? HttpStatusCode { get; init; }
    public string? TechnicalDetail { get; init; }
}

// Результат загрузки списка опубликованных релизов для настроек и Changelog.
public sealed class ReleaseListResult
{
    public List<ReleaseListItem> Releases { get; init; } = new();
    public UpdateFailureKind FailureKind { get; init; }
    public int? HttpStatusCode { get; init; }
    public string? TechnicalDetail { get; init; }
    public bool IsSuccess => FailureKind == UpdateFailureKind.None;

    // Список взят из сохранённой копии, потому что обновить его не удалось (RefreshFailureKind/RefreshHttpStatusCode — почему).
    public bool IsFromCache { get; init; }
    public DateTimeOffset? CachedAt { get; init; }
    public UpdateFailureKind RefreshFailureKind { get; init; }
    public int? RefreshHttpStatusCode { get; init; }

    // Когда GitHub сбросит лимит запросов (из X-RateLimit-Reset), если сбой — это лимит.
    public DateTimeOffset? RateLimitResetAt { get; init; }
}

// Подробность скачивания установщика для отображения в окне обновления.
public sealed class DownloadProgressInfo
{
    public long BytesReceived { get; init; }
    public long? TotalBytes { get; init; }
    public double Fraction { get; init; }
    public double BytesPerSecond { get; init; }
}

// Пауза только на уровне чтения следующего блока: записанные байты остаются во временном
// файле и участвуют в той же SHA-256-проверке. Отмена прерывает ожидание сразу.
public sealed class DownloadPauseController : IDisposable
{
    private readonly object _sync = new();
    private TaskCompletionSource _resumeSignal = CreateCompletedSignal();
    private bool _isPaused;
    private bool _isDisposed;

    public bool IsPaused
    {
        get
        {
            lock (_sync) return _isPaused;
        }
    }

    public void Pause()
    {
        lock (_sync)
        {
            if (_isDisposed || _isPaused) return;
            _isPaused = true;
            _resumeSignal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        }
    }

    public void Resume()
    {
        TaskCompletionSource? signal = null;
        lock (_sync)
        {
            if (_isDisposed || !_isPaused) return;
            _isPaused = false;
            signal = _resumeSignal;
        }
        signal.TrySetResult();
    }

    internal async Task WaitIfPausedAsync(CancellationToken cancellationToken)
    {
        Task waitTask;
        lock (_sync)
        {
            if (_isDisposed || !_isPaused) return;
            waitTask = _resumeSignal.Task;
        }

        await waitTask.WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    public void Dispose()
    {
        TaskCompletionSource? signal = null;
        lock (_sync)
        {
            if (_isDisposed) return;
            _isDisposed = true;
            signal = _resumeSignal;
        }
        signal.TrySetResult();
    }

    private static TaskCompletionSource CreateCompletedSignal()
    {
        var signal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        signal.SetResult();
        return signal;
    }
}

public sealed class UpdateSourceProbeResult
{
    public string Key { get; init; } = "";
    public string DisplayName { get; init; } = "";
    public bool IsAvailable { get; init; }
    public long ResponseMilliseconds { get; init; }
    public double BytesPerSecond { get; init; }
    public int BytesReceived { get; init; }
    public string? ErrorDetail { get; init; }
}

// Диагностика не должна незаметно подменять неизвестный текущий asset старым MSI или EXE.
// SettingsWindow переводит это исключение в понятный статус без технического текста GitHub.
internal sealed class UpdateSourceProbeAssetResolutionException : Exception
{
    public UpdateSourceProbeAssetResolutionException(string message, Exception? innerException = null)
        : base(message, innerException) { }
}

// Одна запись из полного списка релизов для страницы «Все версии».
// В EXE-only схеме хранится только ссылка на Inno Setup установщик.
public sealed class ReleaseListItem
{
    public string Version { get; init; } = "";
    public string? ExeDownloadUrl { get; init; }
    public string? ExeSha256 { get; init; }
    public string? ReleaseNotesUrl { get; init; }
    public string? ReleaseNotes { get; init; }
    public System.DateTimeOffset? PublishedAt { get; init; }
    public bool IsPrerelease { get; init; }
}

// Проверка через GitHub Releases API без токена (хватает лимита 60/час); ждёт asset Lumisense-<version>-Setup.exe
// (для старых release — Lumisense_Setup.exe). ВАЖНО: RepoOwner/RepoName должны указывать на реальный репозиторий.
public static class UpdateChecker
{
    private const string RepoOwner = "wasssly";
    private const string RepoName = "Lumisense";

    private const long MaxInstallerBytes = 250L * 1024 * 1024;
    private const int SourceProbeBytes = 256 * 1024;
    // Без проверки в этой сессии URL замера нельзя собрать как /releases/latest/download/{asset}: имя EXE
    // содержит версию, поэтому ResolveProbeAssetUrlAsync берёт latest release через API (raw-файл не измеряет CDN).
    private const int DownloadAttemptCount = 3;
    // Медленное зеркало допустимо, пока передаёт данные: ограничиваем только период полного отсутствия байтов,
    // чтобы не обрывать рабочую загрузку на медленном соединении, но выходить из зависшего запроса.
    private static readonly System.TimeSpan DownloadReadIdleTimeout = System.TimeSpan.FromSeconds(90);
    private static readonly HashSet<string> TrustedDownloadHosts = new(StringComparer.OrdinalIgnoreCase)
    {
        "github.com", "gh-proxy.org", "v4.gh-proxy.org",
        "v6.gh-proxy.org", "cdn.gh-proxy.org", "gh-proxy.com", "ghfast.top"
    };

    private static readonly HttpClient Http = CreateClient();

    private static HttpClient CreateClient()
    {
        // Этот лимит относится к установлению HTTP-ответа и API-запросам. Для тела большого
        // установщика используется ResponseHeadersRead и отдельный read-idle timeout ниже.
        var client = new HttpClient { Timeout = System.TimeSpan.FromSeconds(30) };
        // GitHub API требует User-Agent; при нестандартной строке версии остаёмся на запасном значении.
        if (!client.DefaultRequestHeaders.UserAgent.TryParseAdd($"Lumisense/{GetCurrentVersion()}"))
            client.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("Lumisense", "1.0"));
        client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        return client;
    }

    public static async Task<UpdateCheckResult> CheckAsync(CancellationToken ct = default)
    {
        string currentVersion = GetCurrentVersion();

        // Никакой эвристики по номеру версии: delta-путь допустим лишь если UpdateManager
        // подтверждает реальную Velopack-установку с package store и Update.exe.
        var velopack = new VelopackUpdateService();
        if (velopack.IsManagedInstall)
        {
            // Feed только один: официальный GitHub Release (VelopackUpdateService.PublicReleaseFeedUrl).
            VelopackProbeResult probe = await velopack.CheckAsync(ct);
            return probe.Status switch
            {
                VelopackProbeStatus.UpdateAvailable when probe.Update is not null => new UpdateCheckResult
                {
                    Status = UpdateCheckStatus.UpdateAvailable,
                    DeliveryKind = UpdateDeliveryKind.Velopack,
                    CurrentVersion = currentVersion,
                    LatestVersion = probe.Update.TargetFullRelease.Version.ToString(),
                    ReleaseNotes = probe.Update.TargetFullRelease.NotesMarkdown,
                    ReleaseNotesUrl = $"https://github.com/{RepoOwner}/{RepoName}/releases/tag/v{probe.Update.TargetFullRelease.Version}",
                    VelopackUpdate = probe.Update
                },
                VelopackProbeStatus.UpToDate => new UpdateCheckResult
                {
                    Status = UpdateCheckStatus.UpToDate,
                    DeliveryKind = UpdateDeliveryKind.Velopack,
                    CurrentVersion = currentVersion
                },
                _ => new UpdateCheckResult
                {
                    Status = UpdateCheckStatus.Error,
                    DeliveryKind = UpdateDeliveryKind.Velopack,
                    CurrentVersion = currentVersion,
                    FailureKind = probe.FailureKind,
                    TechnicalDetail = probe.TechnicalDetail
                }
            };
        }

        return await CheckLegacyAsync(Http, currentVersion, UpdateChannel.IncludeBeta, ct);
    }

    internal static async Task<UpdateCheckResult> CheckLegacyAsync(
        HttpClient client, string currentVersion, bool includeBeta, CancellationToken ct)
    {
        try
        {
            // /releases/latest не возвращает пререлизы.
            string url = includeBeta
                ? $"https://api.github.com/repos/{RepoOwner}/{RepoName}/releases?per_page=20"
                : $"https://api.github.com/repos/{RepoOwner}/{RepoName}/releases/latest";
            using var response = await client.GetAsync(url, ct);

            if (!response.IsSuccessStatusCode)
            {
                return new UpdateCheckResult
                {
                    Status = UpdateCheckStatus.Error,
                    CurrentVersion = currentVersion,
                    FailureKind = UpdateFailureKind.HttpStatus,
                    HttpStatusCode = (int)response.StatusCode
                };
            }

            await using var stream = await response.Content.ReadAsStreamAsync(ct);
            using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct);
            var root = doc.RootElement;
            if (includeBeta && !TryPickNewestRelease(root, out root))
                throw new JsonException("No valid release in the GitHub response.");

            string tagName = root.TryGetProperty("tag_name", out var tagEl) ? tagEl.GetString() ?? "" : "";
            string latestVersion = tagName.TrimStart('v', 'V');
            if (!SemanticVersion.TryParse(latestVersion, out _) ||
                (root.TryGetProperty("assets", out var assets) && assets.ValueKind != JsonValueKind.Array))
                throw new JsonException("Invalid GitHub release version or assets.");

            var installer = FindInstallerAsset(root, latestVersion);
            var msi = FindMsiAsset(root, latestVersion);
            string? downloadUrl = installer.DownloadUrl;
            string? installerSha256 = installer.Sha256;

            string? notes = root.TryGetProperty("body", out var bodyEl) ? bodyEl.GetString() : null;
            string? htmlUrl = root.TryGetProperty("html_url", out var htmlEl) ? htmlEl.GetString() : null;

            bool hasNewer = IsNewer(latestVersion, currentVersion);
            bool isCurrentRelease = string.Equals(latestVersion, currentVersion, StringComparison.OrdinalIgnoreCase);
            bool hasVerifiedMsiMigration = isCurrentRelease &&
                                           downloadUrl != null && installerSha256 != null &&
                                           msi.DownloadUrl != null && msi.Sha256 != null;

            bool hasInstaller = !string.IsNullOrWhiteSpace(downloadUrl) && TryValidateDownloadUrl(downloadUrl, out _);
            if (hasNewer && (!hasInstaller || installerSha256 == null))
            {
                return new UpdateCheckResult
                {
                    Status = UpdateCheckStatus.Error,
                    CurrentVersion = currentVersion,
                    LatestVersion = latestVersion,
                    FailureKind = hasInstaller ? UpdateFailureKind.MissingInstallerChecksum : UpdateFailureKind.MissingInstaller
                };
            }

            return new UpdateCheckResult
            {
                Status = hasNewer
                    ? UpdateCheckStatus.UpdateAvailable
                    : hasVerifiedMsiMigration
                        ? UpdateCheckStatus.MsiMigrationAvailable
                        : UpdateCheckStatus.UpToDate,
                CurrentVersion = currentVersion,
                LatestVersion = string.IsNullOrEmpty(latestVersion) ? null : latestVersion,
                DownloadUrl = downloadUrl,
                InstallerSha256 = installerSha256,
                MsiDownloadUrl = msi.DownloadUrl,
                MsiSha256 = msi.Sha256,
                ReleaseNotesUrl = htmlUrl,
                ReleaseNotes = notes
            };
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            Logger.Warn($"Не удалось проверить обновление: {ex.Message}");
            return new UpdateCheckResult
            {
                Status = UpdateCheckStatus.Error,
                CurrentVersion = currentVersion,
                FailureKind = ClassifyResponseFailure(ex),
                TechnicalDetail = ex.Message
            };
        }
    }

    private static UpdateFailureKind ClassifyResponseFailure(Exception ex) => ex switch
    {
        InvalidOperationException or KeyNotFoundException => UpdateFailureKind.InvalidResponse,
        IOException or OperationCanceledException => UpdateFailureKind.Network,
        _ => VelopackUpdateService.ClassifyFailure(ex)
    };

    // Самая новая по номеру версии из списка релизов GitHub (черновики пропускаются, пререлизы учитываются).
    private static bool TryPickNewestRelease(JsonElement list, out JsonElement newest)
    {
        newest = default;
        if (list.ValueKind != JsonValueKind.Array) return false;

        SemanticVersion? best = null;
        foreach (JsonElement release in list.EnumerateArray())
        {
            if (release.ValueKind != JsonValueKind.Object ||
                (release.TryGetProperty("draft", out var draftEl) && draftEl.ValueKind == JsonValueKind.True)) continue;
            string tag = release.TryGetProperty("tag_name", out var tagEl) ? tagEl.GetString() ?? "" : "";
            if (!SemanticVersion.TryParse(tag.TrimStart('v', 'V'), out SemanticVersion version)) continue;
            if (best is not null && version.CompareTo(best.Value) <= 0) continue;

            best = version;
            newest = release;
        }

        return best is not null;
    }

    // Полный список опубликованных релизов для выбора версии и отката. Сбой (лимит GitHub 403/429, сеть, 5xx) повторяется
    // с короткой паузой (ReleaseListRetryPolicy), а если не прошло, возвращается сохранённая копия прошлого удачного списка
    // с пометкой IsFromCache: так откат на старую версию доступен, даже когда API отвечает 403.
    // Один запрос ждёт начало ответа ReleaseListHeadersTimeout, тело — ReleaseListBodyTimeout (общий таймаут 30 с слишком долгий: три попытки подряд
    // выглядели как зависание, особенно за VPN, где GitHub API режется или упирается в лимит общего адреса).
    // attemptProgress получает номер текущей попытки, чтобы окно настроек показывало, что загрузка идёт.
    // Ответ на 100 релизов весит сотни килобайт: 8 с на весь запрос не хватало за VPN, поэтому начало ответа и тело ждём отдельно.
    private static readonly System.TimeSpan ReleaseListHeadersTimeout = System.TimeSpan.FromSeconds(12);
    private static readonly System.TimeSpan ReleaseListBodyTimeout = System.TimeSpan.FromSeconds(40);

    public static async Task<ReleaseListResult> GetAllReleasesAsync(CancellationToken ct = default, IProgress<int>? attemptProgress = null)
    {
        ReleaseListCacheData? cache = ReleaseListCache.TryLoad();
        ReleaseListResult? failure = null;

        for (int attempt = 0; attempt < ReleaseListRetryPolicy.MaxAttempts; attempt++)
        {
            if (attempt > 0)
                await Task.Delay(ReleaseListRetryPolicy.DelayBeforeAttempt(attempt), ct);

            attemptProgress?.Report(attempt + 1);

            (ReleaseListResult result, bool retry) = await FetchReleaseListOnceAsync(cache, ct);
            if (result.IsSuccess) return result;

            failure = result;
            if (!retry) break;
        }

        failure ??= new ReleaseListResult { FailureKind = UpdateFailureKind.Unknown };
        if (cache is null) return failure;

        return new ReleaseListResult
        {
            Releases = cache.Releases,
            IsFromCache = true,
            CachedAt = cache.FetchedAt,
            RefreshFailureKind = failure.FailureKind,
            RefreshHttpStatusCode = failure.HttpStatusCode,
            RateLimitResetAt = failure.RateLimitResetAt
        };
    }

    // Сохранённая копия списка для мгновенного показа, пока идёт запрос к GitHub; null, если копии нет.
    public static ReleaseListResult? GetCachedReleases()
    {
        ReleaseListCacheData? cache = ReleaseListCache.TryLoad();
        return cache is null
            ? null
            : new ReleaseListResult { Releases = cache.Releases, IsFromCache = true, CachedAt = cache.FetchedAt };
    }

    // Один запрос. retry — имеет ли смысл повторить (см. ReleaseListRetryPolicy). С кэшем запрос условный (If-None-Match):
    // ответ 304 не расходует лимит GitHub.
    private static async Task<(ReleaseListResult Result, bool Retry)> FetchReleaseListOnceAsync(
        ReleaseListCacheData? cache, CancellationToken ct)
    {
        // Таймаут запроса — отменой связанного токена: настоящая отмена пользователем (ct) по-прежнему прерывает всё.
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(ReleaseListHeadersTimeout);
        CancellationToken requestToken = timeoutCts.Token;

        try
        {
            string url = $"https://api.github.com/repos/{RepoOwner}/{RepoName}/releases?per_page=100";
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            if (cache is { ETag: { Length: > 0 } cachedEtag })
                request.Headers.TryAddWithoutValidation("If-None-Match", cachedEtag);

            var stopwatch = System.Diagnostics.Stopwatch.StartNew();
            using var response = await Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, requestToken);
            timeoutCts.CancelAfter(ReleaseListBodyTimeout); // начало ответа получено: тело читаем с отдельным запасом времени
            if (response.StatusCode == System.Net.HttpStatusCode.NotModified && cache is not null)
            {
                cache.FetchedAt = DateTimeOffset.UtcNow;
                ReleaseListCache.TrySave(cache);
                return (new ReleaseListResult { Releases = cache.Releases }, false);
            }

            if (!response.IsSuccessStatusCode)
            {
                int status = (int)response.StatusCode;
                TimeSpan? retryAfter = response.Headers.RetryAfter?.Delta;
                int? remaining = response.Headers.TryGetValues("X-RateLimit-Remaining", out var remainingValues)
                                 && int.TryParse(remainingValues.FirstOrDefault(), out int parsedRemaining)
                    ? parsedRemaining
                    : null;
                DateTimeOffset? resetAt = response.Headers.TryGetValues("X-RateLimit-Reset", out var resetValues)
                    ? ReleaseListRetryPolicy.ParseRateLimitReset(resetValues.FirstOrDefault())
                    : null;

                return (new ReleaseListResult
                {
                    FailureKind = UpdateFailureKind.HttpStatus,
                    HttpStatusCode = status,
                    RateLimitResetAt = resetAt
                }, ReleaseListRetryPolicy.ShouldRetry(status, retryAfter, remaining));
            }

            string? etag = response.Headers.ETag?.ToString();
            await using var stream = await response.Content.ReadAsStreamAsync(requestToken);
            using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: requestToken);
            if (doc.RootElement.ValueKind != JsonValueKind.Array)
                return (new ReleaseListResult { FailureKind = UpdateFailureKind.InvalidResponse }, false);

            var releases = new List<ReleaseListItem>();
            foreach (var releaseEl in doc.RootElement.EnumerateArray())
            {
                // Один релиз с необычными полями не должен ронять весь список: он пропускается, а причина пишется в журнал.
                try
                {
                if (releaseEl.TryGetProperty("draft", out var draftEl) && draftEl.ValueKind == JsonValueKind.True) continue;
                string tagName = releaseEl.TryGetProperty("tag_name", out var tagEl) ? tagEl.GetString() ?? "" : "";
                string version = tagName.TrimStart('v', 'V');
                if (string.IsNullOrEmpty(version)) continue;

                System.DateTimeOffset? publishedAt = null;
                if (releaseEl.TryGetProperty("published_at", out var pubEl) && pubEl.ValueKind == JsonValueKind.String
                    && System.DateTimeOffset.TryParse(pubEl.GetString(), out var parsedDate))
                    publishedAt = parsedDate;

                var installer = FindInstallerAsset(releaseEl, version);
                releases.Add(new ReleaseListItem
                {
                    Version = version,
                    ExeDownloadUrl = installer.DownloadUrl,
                    ExeSha256 = installer.Sha256,
                    ReleaseNotesUrl = releaseEl.TryGetProperty("html_url", out var htmlEl) ? htmlEl.GetString() : null,
                    ReleaseNotes = releaseEl.TryGetProperty("body", out var bodyEl) ? bodyEl.GetString() : null,
                    PublishedAt = publishedAt,
                    IsPrerelease = releaseEl.TryGetProperty("prerelease", out var preEl) && preEl.ValueKind == JsonValueKind.True,
                });
                }
                catch (System.Exception ex) when (ex is InvalidOperationException or FormatException or KeyNotFoundException)
                {
                    Logger.Warn($"Релиз пропущен при разборе списка версий: {ex.GetType().Name}: {ex.Message}");
                }
            }

            Logger.Info($"Список релизов получен: {releases.Count} шт., {stopwatch.ElapsedMilliseconds} мс.");

            if (releases.Count > 0)
                ReleaseListCache.TrySave(new ReleaseListCacheData { ETag = etag, FetchedAt = DateTimeOffset.UtcNow, Releases = releases });

            return (new ReleaseListResult { Releases = releases }, false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (System.Exception ex)
        {
            Logger.Warn($"Не удалось загрузить список релизов: {ex.GetType().Name}: {ex.Message}");
            var failure = ClassifyResponseFailure(ex);
            return (new ReleaseListResult
            {
                FailureKind = failure,
                TechnicalDetail = ex.Message
            }, failure == UpdateFailureKind.Network);
        }
    }

    // Диалог обновления показывает изменения всех пропущенных версий, а не только последней: берём релизы между
    // установленной (не включая её) и последней (включая), новые сверху.
    public static async Task<IReadOnlyList<ReleaseListItem>> GetSkippedReleasesAsync(
        string currentVersion, string latestVersion, CancellationToken ct = default)
    {
        ReleaseListResult list = await GetAllReleasesAsync(ct);
        return list.IsSuccess ? SelectSkippedReleases(list.Releases, currentVersion, latestVersion) : [];
    }

    internal static IReadOnlyList<ReleaseListItem> SelectSkippedReleases(
        IEnumerable<ReleaseListItem> releases, string currentVersion, string latestVersion)
    {
        if (!SemanticVersion.TryParse(currentVersion, out SemanticVersion current) ||
            !SemanticVersion.TryParse(latestVersion, out SemanticVersion latest))
            return [];

        return releases
            .Where(release => !release.IsPrerelease && !string.IsNullOrWhiteSpace(release.ReleaseNotes))
            .Select(release => (Release: release, Parsed: SemanticVersion.TryParse(release.Version, out SemanticVersion v) ? v : (SemanticVersion?)null))
            .Where(item => item.Parsed is { } v && v.CompareTo(current) > 0 && v.CompareTo(latest) <= 0)
            .OrderByDescending(item => item.Parsed!.Value)
            .Select(item => item.Release)
            .ToList();
    }

    // Выбор привязан к версии release, который вернул GitHub API: исключает произвольный EXE/MSI и позволяет
    // переименовать публичные файлы без изменения Inno AppId и Velopack package identity.
    internal static (string? DownloadUrl, string? Sha256) FindInstallerAsset(JsonElement releaseRoot, string releaseVersion) =>
        FindAssetByPreferredExactNames(
            releaseRoot,
            $"Lumisense-{releaseVersion}-Setup.exe",
            "Lumisense_Setup.exe");

    // Versioned MSI — публичное имя нового workflow. Internal Wasssly-имя остаётся только
    // fallback для уже опубликованных migration-релизов и не расширяет выбор до любого .msi.
    internal static (string? DownloadUrl, string? Sha256) FindMsiAsset(JsonElement releaseRoot, string releaseVersion) =>
        FindAssetByPreferredExactNames(
            releaseRoot,
            $"Lumisense-{releaseVersion}-win-x64.msi",
            "Wasssly.Lumisense-win.msi");

    internal static (string? DownloadUrl, string? Sha256) FindVelopackFullPackageAsset(
        JsonElement releaseRoot,
        string releaseVersion)
    {
        return FindAssetByPreferredExactNames(
            releaseRoot,
            $"Lumisense-{releaseVersion}-full.nupkg",
            $"{VelopackUpdateService.PackId}-{releaseVersion}-full.nupkg");
    }

    private static (string? DownloadUrl, string? Sha256) FindAssetByPreferredExactNames(
        JsonElement releaseRoot,
        params string[] expectedNames)
    {
        if (!releaseRoot.TryGetProperty("assets", out var assetsEl) || assetsEl.ValueKind != JsonValueKind.Array)
            return (null, null);

        foreach (string expectedName in expectedNames)
        {
            JsonElement asset = assetsEl.EnumerateArray().FirstOrDefault(candidate =>
                candidate.TryGetProperty("name", out var nameEl) &&
                string.Equals(nameEl.GetString(), expectedName, StringComparison.OrdinalIgnoreCase));
            if (asset.ValueKind == JsonValueKind.Object)
                return GetAssetDownload(asset);
        }

        return (null, null);
    }

    private static (string? DownloadUrl, string? Sha256) GetAssetDownload(JsonElement asset)
    {
        string? downloadUrl = asset.TryGetProperty("browser_download_url", out var urlEl) ? urlEl.GetString() : null;
        return (downloadUrl, GetAssetSha256(asset));
    }

    private static string? GetAssetSha256(JsonElement asset)
    {
        if (!asset.TryGetProperty("digest", out var digestEl) || digestEl.ValueKind != JsonValueKind.String ||
            !TryParseSha256(digestEl.GetString(), out var hash))
            return null;

        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    // Версия берётся из assembly metadata, которую CI сверяет с тегом релиза. Это устраняет
    // прежнюю зависимость update-механизма от эвристически вычисляемой версии changelog.
    public static string GetCurrentVersion()
    {
        var assembly = typeof(UpdateChecker).Assembly;
        string? informationalVersion = assembly
            .GetCustomAttributes(typeof(System.Reflection.AssemblyInformationalVersionAttribute), inherit: false)
            .OfType<System.Reflection.AssemblyInformationalVersionAttribute>()
            .FirstOrDefault()
            ?.InformationalVersion;

        if (SemanticVersion.TryParse(informationalVersion, out var semanticVersion))
            return semanticVersion.ToString();

        var assemblyVersion = assembly.GetName().Version;
        if (assemblyVersion != null && assemblyVersion.Major >= 0 && assemblyVersion.Minor >= 0)
        {
            int patch = assemblyVersion.Build >= 0 ? assemblyVersion.Build : 0;
            return $"{assemblyVersion.Major}.{assemblyVersion.Minor}.{patch}";
        }

        // Fallback нужен только для локального запуска устаревшей/самодельной сборки без
        // assembly version; он не участвует в опубликованных CI-релизах.
        var entries = ChangelogLoader.Load();
        var current = entries.FirstOrDefault(e => e.IsCurrent) ?? entries.FirstOrDefault();
        return current?.Version ?? "0.0.0";
    }

    internal static bool IsNewer(string latest, string current)
    {
        if (!SemanticVersion.TryParse(latest, out var latestVersion) ||
            !SemanticVersion.TryParse(current, out var currentVersion))
        {
            Logger.Warn($"Пропущена проверка обновления с недопустимой SemVer-версией: latest='{latest}', current='{current}'.");
            return false;
        }

        return latestVersion.CompareTo(currentVersion) > 0;
    }

    // gh-proxy — сторонний прокси github.com/githubusercontent.com на случай недоступности или медленной загрузки
    // напрямую; домены — разные точки входа одного сервиса, какая быстрее — зависит от провайдера и региона.
    public static readonly (string Key, string DisplayName)[] DownloadSources =
    {
        ("GitHub", "GitHub (напрямую)"),
        ("GhProxy", "gh-proxy.org (зеркало)"),
        ("GhProxyV4", "v4.gh-proxy.org (зеркало, IPv4)"),
        ("GhProxyV6", "v6.gh-proxy.org (зеркало, IPv6)"),
        ("GhProxyCdn", "cdn.gh-proxy.org (зеркало, CDN)"),
        ("GhProxyCom", "gh-proxy.com (зеркало)"),
        ("GhFast", "ghfast.top (зеркало)"),
    };

    // Подменяем ссылку на зеркало только перед скачиванием — CheckAsync (api.github.com) всегда
    // идёт напрямую, эти прокси обычно рассчитаны на github.com/codeload, а не на api.*
    public static string ApplyDownloadSource(string githubUrl, string source) => source switch
    {
        "GhProxy" => $"https://gh-proxy.org/{githubUrl}",
        "GhProxyV4" => $"https://v4.gh-proxy.org/{githubUrl}",
        "GhProxyV6" => $"https://v6.gh-proxy.org/{githubUrl}",
        "GhProxyCdn" => $"https://cdn.gh-proxy.org/{githubUrl}",
        "GhProxyCom" => $"https://gh-proxy.com/{githubUrl}",
        "GhFast" => $"https://ghfast.top/{githubUrl}",
        _ => githubUrl
    };

    // Установщик не загружается и не запускается: у каждого source запрашиваются первые 256 KiB release-asset;
    // принимается только HTTP 206 и бинарный Content-Type, чтобы HTML/error-page не стал «работающим зеркалом».
    public static async Task<IReadOnlyList<UpdateSourceProbeResult>> ProbeDownloadSourcesAsync(
        string? legacyInstallerAssetUrl = null, CancellationToken ct = default)
    {
        string probeAssetUrl = await ResolveProbeAssetUrlAsync(legacyInstallerAssetUrl, ct).ConfigureAwait(false);
        Task<UpdateSourceProbeResult>[] probes = DownloadSources
            .Select(source => ProbeDownloadSourceAsync(source.Key, source.DisplayName, probeAssetUrl, ct))
            .ToArray();
        return await Task.WhenAll(probes);
    }

    private static async Task<string> ResolveProbeAssetUrlAsync(string? legacyInstallerAssetUrl, CancellationToken ct)
    {
        // Legacy Inno Setup качает полный EXE: берём browser_download_url из ручной проверки, иначе (versioned имя
        // без API не вычислить) выбираем точный asset из latest release.
        if (!UpdateMigrationGuard.IsVelopackManagedInstall())
        {
            if (!string.IsNullOrWhiteSpace(legacyInstallerAssetUrl))
                return legacyInstallerAssetUrl;

            return await ResolveLatestReleaseAssetUrlAsync(
                "Inno Setup installer",
                FindInstallerAsset,
                ct).ConfigureAwait(false);
        }

        // Velopack обновляется через feed и .nupkg, а не через MSI: берём full package последнего release через API,
        // т.к. его имя содержит версию и постоянного latest-download URL нет.
        return await ResolveLatestReleaseAssetUrlAsync(
            "Velopack full package",
            FindVelopackFullPackageAsset,
            ct).ConfigureAwait(false);
    }

    private static async Task<string> ResolveLatestReleaseAssetUrlAsync(
        string assetDescription,
        Func<JsonElement, string, (string? DownloadUrl, string? Sha256)> findAsset,
        CancellationToken ct)
    {
        try
        {
            string latestReleaseUrl = $"https://api.github.com/repos/{RepoOwner}/{RepoName}/releases/latest";
            using var response = await Http.GetAsync(latestReleaseUrl, ct).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
                throw new UpdateSourceProbeAssetResolutionException($"GitHub API вернул HTTP {(int)response.StatusCode}.");

            await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            using var document = await JsonDocument.ParseAsync(stream, cancellationToken: ct).ConfigureAwait(false);
            string tagName = document.RootElement.TryGetProperty("tag_name", out var tagElement)
                ? tagElement.GetString() ?? string.Empty
                : string.Empty;
            string releaseVersion = tagName.TrimStart('v', 'V');
            string? assetUrl = findAsset(document.RootElement, releaseVersion).DownloadUrl;
            if (string.IsNullOrWhiteSpace(assetUrl))
                throw new UpdateSourceProbeAssetResolutionException(
                    $"В последнем GitHub Release отсутствует ожидаемый {assetDescription}.");

            return assetUrl;
        }
        catch (UpdateSourceProbeAssetResolutionException)
        {
            throw;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            throw new UpdateSourceProbeAssetResolutionException(
                $"Не удалось определить {assetDescription} из последнего GitHub Release.", ex);
        }
    }

    private static async Task<UpdateSourceProbeResult> ProbeDownloadSourceAsync(
        string sourceKey,
        string displayName,
        string probeAssetUrl,
        CancellationToken ct)
    {
        var totalStopwatch = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            string probeUrl = ApplyDownloadSource(probeAssetUrl, sourceKey);
            if (!TryValidateDownloadUrl(probeUrl, out var uri))
                throw new InvalidOperationException("Недоверенный адрес источника.");

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(System.TimeSpan.FromSeconds(12));
            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            request.Headers.Range = new RangeHeaderValue(0, SourceProbeBytes - 1);
            using var response = await Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            // «Пинг» в интерфейсе — время до получения HTTP-ответа (TTFB), а не время
            // скачивания всего тестового диапазона. Скорость измеряется отдельно ниже.
            long responseMilliseconds = Math.Max(1, totalStopwatch.ElapsedMilliseconds);

            if (response.StatusCode != System.Net.HttpStatusCode.PartialContent)
                throw new HttpRequestException($"HTTP {(int)response.StatusCode}");
            if (response.Content.Headers.ContentType?.MediaType?.StartsWith("text/", StringComparison.OrdinalIgnoreCase) == true)
                throw new InvalidDataException("Получена HTML-страница вместо release-файла.");

            await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token);
            var transferStopwatch = System.Diagnostics.Stopwatch.StartNew();
            byte[] buffer = new byte[81920];
            int total = 0;
            while (total < SourceProbeBytes)
            {
                int read = await stream.ReadAsync(buffer.AsMemory(0, Math.Min(buffer.Length, SourceProbeBytes - total)), timeout.Token);
                if (read == 0) break;
                total += read;
            }

            if (total != SourceProbeBytes)
                throw new IOException($"Получено только {total} из {SourceProbeBytes} байт тестового диапазона.");

            transferStopwatch.Stop();
            totalStopwatch.Stop();
            return new UpdateSourceProbeResult
            {
                Key = sourceKey,
                DisplayName = displayName,
                IsAvailable = true,
                ResponseMilliseconds = responseMilliseconds,
                BytesPerSecond = total / Math.Max(0.001, transferStopwatch.Elapsed.TotalSeconds),
                BytesReceived = total
            };
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            totalStopwatch.Stop();
            return new UpdateSourceProbeResult
            {
                Key = sourceKey,
                DisplayName = displayName,
                IsAvailable = false,
                ResponseMilliseconds = Math.Max(1, totalStopwatch.ElapsedMilliseconds),
                ErrorDetail = ex.Message
            };
        }
    }

    // Скачивает установщик во временную папку и сообщает размер, процент и скорость.
    public static Task<string> DownloadInstallerAsync(
        string downloadUrl,
        string expectedSha256,
        System.IProgress<DownloadProgressInfo>? progress,
        DownloadPauseController? pauseController,
        CancellationToken ct) =>
        DownloadReleaseAssetAsync(downloadUrl, expectedSha256, ".exe", progress, pauseController, ct);

    public static Task<string> DownloadMsiAsync(
        string downloadUrl,
        string expectedSha256,
        System.IProgress<DownloadProgressInfo>? progress,
        DownloadPauseController? pauseController,
        CancellationToken ct) =>
        DownloadReleaseAssetAsync(downloadUrl, expectedSha256, ".msi", progress, pauseController, ct);

    // client нужен тестам, чтобы подставить HttpMessageHandler; в приложении всегда используется общий Http.
    internal static async Task<string> DownloadReleaseAssetAsync(
        string downloadUrl,
        string expectedSha256,
        string extension,
        System.IProgress<DownloadProgressInfo>? progress,
        DownloadPauseController? pauseController,
        CancellationToken ct,
        HttpClient? client = null)
    {
        if (!TryValidateDownloadUrl(downloadUrl, out var uri))
            throw new InvalidOperationException("Источник обновления не входит в список доверенных HTTPS-адресов.");
        if (!TryParseSha256(expectedSha256, out var expectedHash))
            throw new InvalidDataException("Контрольная сумма SHA-256 установщика отсутствует или имеет недопустимый формат.");

        // CDN или proxy могут оборвать ответ после заголовка Content-Length: частичный файл удаляем и повторяем
        // полную загрузку ограниченное число раз; только целиком скачанный asset проходит SHA-256 и запускается.
        Exception? lastRetryableFailure = null;
        for (int attempt = 1; attempt <= DownloadAttemptCount; attempt++)
        {
            try
            {
                return await DownloadReleaseAssetOnceAsync(client ?? Http, uri, expectedHash, extension, progress, pauseController, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (IsRetryableDownloadFailure(ex))
            {
                lastRetryableFailure = ex;
                if (attempt == DownloadAttemptCount) break;

                Logger.Warn($"Скачивание установщика оборвалось (попытка {attempt}/{DownloadAttemptCount}): {ex.Message}. Повторяем загрузку.");
                progress?.Report(new DownloadProgressInfo { BytesReceived = 0, TotalBytes = null, Fraction = 0, BytesPerSecond = 0 });
                await Task.Delay(System.TimeSpan.FromMilliseconds(750 * attempt), ct);
            }
        }

        throw new IOException($"Не удалось скачать установщик после {DownloadAttemptCount} попыток.", lastRetryableFailure);
    }

    private static async Task<string> DownloadReleaseAssetOnceAsync(
        HttpClient client,
        Uri uri,
        byte[] expectedHash,
        string extension,
        System.IProgress<DownloadProgressInfo>? progress,
        DownloadPauseController? pauseController,
        CancellationToken ct)
    {
        string tempPath = Path.Combine(Path.GetTempPath(), $"Lumisense_Update_{Guid.NewGuid():N}.part");
        bool completed = false;
        try
        {
            using var sha256 = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            using var response = await client.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, ct);
            response.EnsureSuccessStatusCode();

            long? totalBytes = response.Content.Headers.ContentLength;
            if (totalBytes is > MaxInstallerBytes)
                throw new InvalidDataException("Размер установщика превышает допустимый лимит.");

            await using var httpStream = await response.Content.ReadAsStreamAsync(ct);
            await using (var fileStream = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                var buffer = new byte[81920];
                var stopwatch = System.Diagnostics.Stopwatch.StartNew();
                long readTotal = 0;
                long lastReportBytes = 0;
                var lastReportAt = stopwatch.Elapsed;
                int read;

                while (true)
                {
                    if (pauseController?.IsPaused == true)
                    {
                        stopwatch.Stop();
                        await pauseController.WaitIfPausedAsync(ct).ConfigureAwait(false);
                        stopwatch.Start();
                    }

                    using var readIdleCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    readIdleCts.CancelAfter(DownloadReadIdleTimeout);
                    try
                    {
                        read = await httpStream.ReadAsync(buffer, readIdleCts.Token);
                    }
                    catch (OperationCanceledException) when (!ct.IsCancellationRequested && readIdleCts.IsCancellationRequested &&
                                                              pauseController?.IsPaused == true)
                    {
                        // Пользователь мог нажать паузу во время ожидающего ReadAsync. Не считаем
                        // это сетевым timeout: ждём Resume и продолжаем этот же безопасный поток.
                        stopwatch.Stop();
                        await pauseController.WaitIfPausedAsync(ct).ConfigureAwait(false);
                        stopwatch.Start();
                        continue;
                    }
                    catch (OperationCanceledException ex) when (!ct.IsCancellationRequested && readIdleCts.IsCancellationRequested)
                    {
                        throw new IOException($"Скачивание не получало данных более {DownloadReadIdleTimeout.TotalSeconds:F0} секунд.", ex);
                    }

                    if (read == 0) break;
                    readTotal += read;
                    sha256.AppendData(buffer, 0, read);
                    if (readTotal > MaxInstallerBytes)
                        throw new InvalidDataException("Размер установщика превышает допустимый лимит.");

                    await fileStream.WriteAsync(buffer.AsMemory(0, read), ct);

                    var now = stopwatch.Elapsed;
                    if ((now - lastReportAt).TotalMilliseconds >= 150 || (totalBytes is > 0 && readTotal == totalBytes.Value))
                    {
                        double seconds = (now - lastReportAt).TotalSeconds;
                        double speed = seconds > 0 ? (readTotal - lastReportBytes) / seconds : 0;
                        progress?.Report(new DownloadProgressInfo
                        {
                            BytesReceived = readTotal,
                            TotalBytes = totalBytes,
                            Fraction = totalBytes is > 0 ? (double)readTotal / totalBytes.Value : 0,
                            BytesPerSecond = speed
                        });
                        lastReportBytes = readTotal;
                        lastReportAt = now;
                    }
                }

                progress?.Report(new DownloadProgressInfo
                {
                    BytesReceived = readTotal,
                    TotalBytes = totalBytes,
                    Fraction = totalBytes is > 0 ? 1 : 0,
                    BytesPerSecond = 0
                });
            }

            if (!CryptographicOperations.FixedTimeEquals(sha256.GetHashAndReset(), expectedHash))
                throw new InvalidDataException("Контрольная сумма скачанного установщика не совпадает с опубликованной в GitHub Release.");

            string finalPath = Path.ChangeExtension(tempPath, extension);
            File.Move(tempPath, finalPath);
            completed = true;
            return finalPath;
        }
        finally
        {
            if (!completed)
                TryDelete(tempPath);
        }
    }

    private static bool IsRetryableDownloadFailure(Exception exception) =>
        exception is IOException ||
        exception is OperationCanceledException ||
        exception is HttpRequestException requestException &&
        (requestException.StatusCode is null or System.Net.HttpStatusCode.RequestTimeout or
         System.Net.HttpStatusCode.TooManyRequests or >= System.Net.HttpStatusCode.InternalServerError);

    internal static bool IsTrustedReleaseNotesUrl(string value)
    {
        return Uri.TryCreate(value, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps &&
               uri.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase) &&
               uri.AbsolutePath.StartsWith("/wasssly/Lumisense/", StringComparison.OrdinalIgnoreCase);
    }

    internal static bool TryValidateDownloadUrl(string value, out Uri uri)
    {
        if (!Uri.TryCreate(value, UriKind.Absolute, out uri!) || uri.Scheme != Uri.UriSchemeHttps ||
            !TrustedDownloadHosts.Contains(uri.Host))
            return false;

        if (uri.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase))
            return uri.AbsolutePath.StartsWith("/wasssly/Lumisense/releases/download/", StringComparison.OrdinalIgnoreCase);

        // Остальные хосты из TrustedDownloadHosts — зеркала. Адрес зеркала всегда имеет вид
        // https://<зеркало>/<исходный адрес GitHub> (см. ApplyDownloadSource), поэтому исходный адрес обязан указывать
        // на release-файлы этого репозитория: иначе через доверенное зеркало открывался бы любой чужой файл.
        // Дополнительно целостность гарантирует SHA-256 установщика. Сравнение идёт по строке, а не по Uri.AbsolutePath:
        // Uri может сжимать «//» внутри пути, и вложенный «https://» перестал бы совпадать.
        return value.StartsWith(
            $"https://{uri.Host}/https://github.com/wasssly/Lumisense/releases/download/",
            StringComparison.OrdinalIgnoreCase);
    }

    internal static bool TryParseSha256(string? value, out byte[] hash)
    {
        hash = Array.Empty<byte>();
        const string prefix = "sha256:";
        if (string.IsNullOrWhiteSpace(value)) return false;

        string hex = value.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ? value[prefix.Length..] : value;
        if (hex.Length != 64) return false;

        try
        {
            hash = Convert.FromHexString(hex);
            return hash.Length == 32;
        }
        catch (FormatException)
        {
            return false;
        }
    }

    internal static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); }
        catch { /* cleanup is best-effort after cancellation/failure */ }
    }

    // Запускает установщик через оболочку (Inno Setup сам запросит права администратора) и завершает процесс,
    // чтобы установщик мог перезаписать файлы; файл перепроверяется — путь мог измениться после скачивания.
    public static void LaunchInstallerAndExit(string installerPath, string expectedSha256)
    {
        VerifyDownloadedAssetHash(installerPath, expectedSha256);
        System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(installerPath)
        {
            UseShellExecute = true
        });

        System.Windows.Application.Current.Shutdown();
    }

    // MSI PerMachine всегда требует явного подтверждения Windows/UAC. Запускаем его только
    // после нажатия пользователя в диалоге migration и повторной SHA-256-проверки файла.
    public static void LaunchMsiAndExit(string msiPath, string expectedSha256)
    {
        VerifyDownloadedAssetHash(msiPath, expectedSha256);
        System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("msiexec.exe", $"/i \"{msiPath}\"")
        {
            UseShellExecute = true,
            Verb = "runas"
        });

        System.Windows.Application.Current.Shutdown();
    }

    private static void VerifyDownloadedAssetHash(string assetPath, string expectedSha256)
    {
        if (!File.Exists(assetPath) || !TryParseSha256(expectedSha256, out var expectedHash))
            throw new InvalidDataException("Загруженный установщик не прошёл проверку SHA-256.");

        using var stream = File.OpenRead(assetPath);
        byte[] actualHash = SHA256.HashData(stream);
        if (!CryptographicOperations.FixedTimeEquals(actualHash, expectedHash))
            throw new InvalidDataException("Загруженный установщик не прошёл проверку SHA-256.");
    }
}
