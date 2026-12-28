using System.Collections.Concurrent;

namespace Lumisense;

// Ищет обложку по артисту/названию (см. CoverArtProviders) и отдаёт HTTPS-ссылку — Discord
// показывает внешний URL напрямую. Кэшируется в памяти, чтобы не бить по API на каждый трек.
public static class DiscordCoverArtLookupService
{
    private const string UnknownTitle = "Неизвестная композиция";
    private const int CacheCapacity = 300;
    private static readonly TimeSpan CacheTtl = TimeSpan.FromHours(12);
    private static readonly TimeSpan LookupTimeout = TimeSpan.FromSeconds(8);
    // Пустой результат поиска и сорванный по таймауту поиск живут в кэше недолго: сетевой сбой не должен лишать трек обложки на часы.
    private static readonly TimeSpan NotFoundCacheTtl = TimeSpan.FromMinutes(30);
    private static readonly TimeSpan FailureCacheTtl = TimeSpan.FromMinutes(2);

    private sealed record CacheEntry(string? Url, DateTime ExpiresAtUtc);

    private static readonly ConcurrentDictionary<string, CacheEntry> Cache = new(StringComparer.OrdinalIgnoreCase);

    // null означает и "точно нет обложки", и "не удалось найти за отведённое время" — в обоих
    // случаях Rich Presence просто не показывает Assets, а не блокируется в ожидании ответа.
    public static async Task<string?> TryGetCoverUrlAsync(string artist, string title, CancellationToken token)
    {
        var query = string.Join(" ", new[] { artist, title }.Where(s => !string.IsNullOrWhiteSpace(s)));
        if (query.Length == 0) return null;

        var cacheKey = query.Trim().ToLowerInvariant();
        if (Cache.TryGetValue(cacheKey, out var cached) && cached.ExpiresAtUtc > DateTime.UtcNow)
            return cached.Url;

        string? url = null;
        bool lookupCompleted = false;
        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeoutCts.CancelAfter(LookupTimeout);

            // Поиск Genius оставляем для явного запроса в окне обложек: фоновый поиск получает 403.
            // Берётся первый результат того же исполнителя И того же трека: поиск нечёткий, и иначе подставилась бы обложка другого трека исполнителя.
            var itunesResults = await CoverArtProviders.SearchItunesAsync(query, timeoutCts.Token);
            CoverArtProviders.ArtResult? found = FirstByArtistAndTitle(itunesResults, artist, title);

            if (found is null)
            {
                var deezerResults = await CoverArtProviders.SearchDeezerAsync(query, timeoutCts.Token);
                found = FirstByArtistAndTitle(deezerResults, artist, title);
            }

            if (found is null && !LyricsSourceHealth.IsPaused(CoverArtProviders.YandexHealthKey))
            {
                var yandexResults = await CoverArtProviders.SearchYandexMusicAsync(query, timeoutCts.Token);
                found = FirstByArtistAndTitle(yandexResults, artist, title);
            }

            url = found?.FullUrl;
            if (url is null && CanSearchMusicBrainz(artist, title))
            {
                var recordings = await AutoMetadataService.SearchByTagsAsync(artist, title, "", timeoutCts.Token);
                url = await FindArchiveCoverAsync(artist, title, recordings,
                    CoverArtProviders.TryGetCoverArtArchiveFrontAsync, timeoutCts.Token);
            }
            token.ThrowIfCancellationRequested();
            lookupCompleted = !LyricsSourceHealth.IsPaused(LyricsSourceHealth.Itunes)
                && !LyricsSourceHealth.IsPaused(CoverArtProviders.YandexHealthKey);
        }
        catch (OperationCanceledException)
        {
            // Трек сменился до завершения поиска: результата нет, и запоминать «нет обложки» нельзя — при возврате к треку поиск нужен снова.
            if (token.IsCancellationRequested) return null;
            // Иначе это таймаут лукапа — Rich Presence обновится без обложки, не критично для остальной функциональности.
        }
        catch
        {
            // Сетевые сбои не должны ломать Rich Presence.
        }

        TrimExpiredEntries();
        TimeSpan ttl = url is not null ? CacheTtl : lookupCompleted ? NotFoundCacheTtl : FailureCacheTtl;
        Cache[cacheKey] = new CacheEntry(url, DateTime.UtcNow.Add(ttl));
        return url;
    }

    internal static bool CanSearchMusicBrainz(string artist, string title) =>
        LyricsMatcher.NormalizeKey(artist).Length > 0 && !string.IsNullOrWhiteSpace(title)
        && title != UnknownTitle && title != "Unknown track" && LyricsMatcher.NormalizeKey(title).Length > 0;

    internal static async Task<string?> FindArchiveCoverAsync(string artist, string title,
        IEnumerable<AutoMetadataService.Candidate> recordings,
        Func<string, string, CancellationToken, Task<CoverArtProviders.ArtResult?>> lookup, CancellationToken token)
    {
        string wanted = LyricsMatcher.NormalizeKey(LyricsMatcher.CleanTitle(title));
        var releases = recordings.Where(c => AutoMetadataService.IsConfident(c) && Guid.TryParseExact(c.ReleaseId, "D", out _)
                && ArtistMatches(artist, c.Artist) && LyricsMatcher.NormalizeKey(LyricsMatcher.CleanTitle(c.Title)) == wanted)
            .Select(c => c.ReleaseId!).Distinct(StringComparer.OrdinalIgnoreCase).Take(2);

        foreach (string id in releases)
        {
            token.ThrowIfCancellationRequested();
            var cover = await lookup(id, artist, token);
            if (Uri.TryCreate(cover?.FullUrl, UriKind.Absolute, out var url) && url.Scheme == Uri.UriSchemeHttps)
                return url.AbsoluteUri;
        }
        return null;
    }

    private static CoverArtProviders.ArtResult? FirstByArtistAndTitle(IReadOnlyList<CoverArtProviders.ArtResult> results, string requestedArtist, string requestedTitle)
    {
        foreach (var result in results)
        {
            if (ArtistMatches(requestedArtist, result.Label) && TitleMatches(requestedTitle, result.Tracks)) return result;
        }

        return null;
    }

    // Название трека совпало, если ключ (без «feat.», «Remastered» и т. п.) равен или один содержит другой (от 4 знаков, чтобы «a» не
    // подходило всем). Без названия трека сверять не с чем; если источник не отдал названия треков, обложка не берётся.
    internal static bool TitleMatches(string requestedTitle, string? tracks)
    {
        string wanted = LyricsMatcher.NormalizeKey(LyricsMatcher.CleanTitle(requestedTitle));
        if (wanted.Length == 0 || wanted == LyricsMatcher.NormalizeKey(UnknownTitle)) return true;
        if (string.IsNullOrEmpty(tracks)) return false;

        foreach (string track in tracks.Split('\n'))
        {
            string found = LyricsMatcher.NormalizeKey(LyricsMatcher.CleanTitle(track));
            if (found.Length == 0) continue;
            if (found == wanted) return true;
            if (Math.Min(found.Length, wanted.Length) >= 4
                && (found.Contains(wanted, StringComparison.Ordinal) || wanted.Contains(found, StringComparison.Ordinal)))
                return true;
        }

        return false;
    }

    // Label у iTunes и Deezer — «исполнитель — альбом». Исполнитель считается совпавшим, если один ключ содержит другой
    // (учитывает «A & B» и «A feat. B»); если исполнитель трека неизвестен, сверять не с чем.
    internal static bool ArtistMatches(string requestedArtist, string label)
    {
        string wanted = LyricsMatcher.NormalizeKey(requestedArtist);
        if (wanted.Length == 0) return true;

        int separator = label.IndexOf(" — ", StringComparison.Ordinal);
        string found = LyricsMatcher.NormalizeKey(separator >= 0 ? label[..separator] : label);
        return found.Length > 0 && (found.Contains(wanted, StringComparison.Ordinal) || wanted.Contains(found, StringComparison.Ordinal));
    }

    private static void TrimExpiredEntries()
    {
        if (Cache.Count < CacheCapacity) return;

        var now = DateTime.UtcNow;
        foreach (var pair in Cache)
        {
            if (pair.Value.ExpiresAtUtc <= now)
                Cache.TryRemove(pair.Key, out _);
        }

        // Если истёкших нет, кэш рос бы без предела: освобождаем место, убирая записи с ближайшим сроком.
        if (Cache.Count < CacheCapacity) return;
        foreach (var pair in Cache.OrderBy(p => p.Value.ExpiresAtUtc).Take(Cache.Count - CacheCapacity + 1).ToList())
            Cache.TryRemove(pair.Key, out _);
    }
}
