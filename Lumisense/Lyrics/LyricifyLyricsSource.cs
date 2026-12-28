using System.Collections.Concurrent;
using System.Net.Http;
using System.Text.RegularExpressions;
using Lyricify.Lyrics.Helpers;
using Lyricify.Lyrics.Models;
using Lyricify.Lyrics.Searchers;

namespace Lumisense;

// Дополнительные источники текстов: NetEase и QQ Music через Lyricify.Lyrics.Helper (Apache-2.0), остальные подключены напрямую.
// Включается UseExtraLyricsSource (по умолчанию выключена), название и исполнитель уходят на серверы источников; сбой даёт пустой список.
internal static class LyricifyLyricsSource
{
    public const string SourceName = "NetEase";
    public const string QqSourceName = "QQ Music";

    private const int MaxResults = 4;

    // Китайские серверы иногда отвечают очень медленно; без предела один зависший источник тормозил бы весь поиск.
    private static readonly TimeSpan SourceTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan CacheLifetime = TimeSpan.FromMinutes(30);
    private const int CacheCapacity = 128;
    private static readonly Dictionary<string, CachedSearch> SearchCache = new();

    private sealed record CachedSearch(DateTime StoredAtUtc, IReadOnlyList<OnlineLyricsResult> Results);
    private static readonly Regex TimestampRegex = LyricsTextHygiene.Timestamp;
    private static readonly char[] ArtistSeparators = { ';', ',' };

    // NetEase и QQ Music опрашиваются параллельно: у них разные каталоги, и зарубежные треки чаще находятся хотя бы в одном.
    // Порядок результатов — сначала NetEase, затем QQ Music; сбой одного источника не мешает другому.
    private static readonly Task<IReadOnlyList<OnlineLyricsResult>> NoResults =
        Task.FromResult<IReadOnlyList<OnlineLyricsResult>>(Array.Empty<OnlineLyricsResult>());

    // onlySource — опросить только этот источник (null — все); failures собирает имена источников, которые не ответили,
    // чтобы окно поиска отличало «не ответил» от «ничего не найдено».
    public static async Task<IReadOnlyList<OnlineLyricsResult>> SearchAsync(
        string title, string artist, CancellationToken token, string? onlySource = null, ConcurrentBag<string>? failures = null)
    {
        if (string.IsNullOrWhiteSpace(title)) return Array.Empty<OnlineLyricsResult>();

        // Сервис опрашивается, только если он включён в настройках: отключённый не получает название и исполнителя трека.
        // Источник на паузе после серии сбоев пропускается, но явный выбор его в окне поиска пауза не отменяет.
        bool Wants(string name) => LyricsService.IsExtraSourceEnabled(name)
            && (onlySource is null ? !LyricsSourceHealth.IsPaused(name) : string.Equals(onlySource, name, StringComparison.OrdinalIgnoreCase));

        var metadata = new TrackMultiArtistMetadata { Title = title.Trim() };
        if (!string.IsNullOrWhiteSpace(artist) && artist != "—")
        {
            metadata.Artists = artist.Split(ArtistSeparators, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();
        }

        Task<IReadOnlyList<OnlineLyricsResult>> neteaseSearch = !Wants(SourceName) ? NoResults : SearchSourceAsync(
            SourceName, new NeteaseSearcher(), metadata,
            (result, sourceToken) => result is NeteaseSearchResult neteaseResult ? LoadNeteaseAsync(neteaseResult, sourceToken) : Task.FromResult<OnlineLyricsResult?>(null),
            failures, token);
        Task<IReadOnlyList<OnlineLyricsResult>> qqSearch = !Wants(QqSourceName) ? NoResults : SearchSourceAsync(
            QqSourceName, new QQMusicSearcher(), metadata,
            (result, sourceToken) => result is QQMusicSearchResult qqResult ? LoadQqAsync(qqResult, sourceToken) : Task.FromResult<OnlineLyricsResult?>(null),
            failures, token);

        // Kugou и Paxsenix сами обрабатывают сбои и таймауты; их результаты идут после NetEase и QQ Music.
        Task<IReadOnlyList<OnlineLyricsResult>> kugouSearch = Wants(KugouLyricsSource.SourceName)
            ? KugouLyricsSource.SearchAsync(title, artist, token) : NoResults;
        Task<IReadOnlyList<OnlineLyricsResult>> paxsenixSearch = Wants(PaxsenixLyricsSource.SourceName)
            ? PaxsenixLyricsSource.SearchAsync(title, artist, token) : NoResults;

        // Better Lyrics, Binimum, LyricsPlus, Deezer, LRCMUX и Unison тоже обрабатывают сбои сами; их результаты идут последними.
        Task<IReadOnlyList<OnlineLyricsResult>> betterSearch = Wants(BetterLyricsSource.SourceName)
            ? BetterLyricsSource.SearchAsync(title, artist, token) : NoResults;
        Task<IReadOnlyList<OnlineLyricsResult>> binimumSearch = Wants(BinimumLyricsSource.SourceName)
            ? BinimumLyricsSource.SearchAsync(title, artist, token) : NoResults;
        Task<IReadOnlyList<OnlineLyricsResult>> lyricsPlusSearch = Wants(LyricsPlusSource.SourceName)
            ? LyricsPlusSource.SearchAsync(title, artist, token) : NoResults;
        Task<IReadOnlyList<OnlineLyricsResult>> deezerSearch = Wants(DeezerLyricsSource.SourceName)
            ? DeezerLyricsSource.SearchAsync(title, artist, token) : NoResults;
        Task<IReadOnlyList<OnlineLyricsResult>> lrcMuxSearch = Wants(LrcMuxLyricsSource.SourceName)
            ? LrcMuxLyricsSource.SearchAsync(title, artist, token) : NoResults;
        Task<IReadOnlyList<OnlineLyricsResult>> unisonSearch = Wants(UnisonLyricsSource.SourceName)
            ? UnisonLyricsSource.SearchAsync(title, artist, onlySource is not null, token) : NoResults;

        IReadOnlyList<OnlineLyricsResult>[] groups = await Task.WhenAll(
            neteaseSearch, qqSearch, kugouSearch, paxsenixSearch, betterSearch, binimumSearch, lyricsPlusSearch, deezerSearch, lrcMuxSearch, unisonSearch).ConfigureAwait(false);
        return groups.SelectMany(group => group).ToList();
    }

    private static async Task<IReadOnlyList<OnlineLyricsResult>> SearchSourceAsync(
        string sourceName,
        ISearcher searcher,
        TrackMultiArtistMetadata metadata,
        Func<ISearchResult, CancellationToken, Task<OnlineLyricsResult?>> load,
        ConcurrentBag<string>? failures,
        CancellationToken token)
    {
        // Удачный ответ запоминается: китайские серверы отвечают нестабильно (лимиты на частые запросы, таймауты), и повторный
        // поиск того же трека раньше мог ничего не найти, хотя минуту назад текст нашёлся.
        string cacheKey = $"{sourceName}|{metadata.Title}|{string.Join(';', metadata.Artists ?? [])}".ToLowerInvariant();
        lock (SearchCache)
        {
            if (SearchCache.TryGetValue(cacheKey, out var cached) && DateTime.UtcNow - cached.StoredAtUtc < CacheLifetime)
                return cached.Results;
        }

        // Две попытки: сбой или таймаут источника часто временные. Пустой ответ без ошибки — «действительно не найдено»,
        // его не повторяем.
        for (int attempt = 1; attempt <= 2; attempt++)
        {
            // Общий предел времени на попытку (поиск и загрузка текстов); отмена пользователем отличается от таймаута.
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(SourceTimeout);
            CancellationToken sourceToken = timeout.Token;

            try
            {
                List<ISearchResult> found = await searcher.SearchForResults(metadata).WaitAsync(sourceToken).ConfigureAwait(false);
                if (found.Count == 0)
                {
                    LyricsSourceHealth.Success(sourceName);
                    return Array.Empty<OnlineLyricsResult>();
                }

                var results = await LoadCandidatesAsync(sourceName, found, load, sourceToken, token).ConfigureAwait(false);
                LyricsSourceHealth.Success(sourceName);
                if (results.Count == 0) return Array.Empty<OnlineLyricsResult>();

                lock (SearchCache)
                {
                    if (SearchCache.Count >= CacheCapacity && !SearchCache.ContainsKey(cacheKey))
                        SearchCache.Remove(SearchCache.MinBy(pair => pair.Value.StoredAtUtc).Key);
                    SearchCache[cacheKey] = new CachedSearch(DateTime.UtcNow, results);
                }
                return results;
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                throw;
            }
            catch (OperationCanceledException)
            {
                Logger.Info($"Источник текстов {sourceName}: истекло время ожидания (попытка {attempt})");
            }
            catch (Exception ex)
            {
                Logger.Warn($"Источник текстов {sourceName} недоступен (попытка {attempt}): {ex.Message}");
            }

            if (attempt == 1) await Task.Delay(400, token).ConfigureAwait(false);
        }

        failures?.Add(sourceName);
        LyricsSourceHealth.Failure(sourceName);
        return Array.Empty<OnlineLyricsResult>();
    }

    internal static async Task<List<OnlineLyricsResult>> LoadCandidatesAsync(
        string sourceName, IEnumerable<ISearchResult> found,
        Func<ISearchResult, CancellationToken, Task<OnlineLyricsResult?>> load,
        CancellationToken sourceToken, CancellationToken token)
    {
        int failures = 0, timeouts = 0;
        var retry = new ConcurrentQueue<ISearchResult>();
        async Task<OnlineLyricsResult?> LoadSafeAsync(ISearchResult result)
        {
            try
            {
                return await load(result, sourceToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                throw;
            }
            catch (OperationCanceledException)
            {
                Interlocked.Increment(ref timeouts);
                return null;
            }
            catch (Exception ex)
            {
                if (sourceName == SourceName && ex is HttpRequestException { StatusCode: null })
                    retry.Enqueue(result);
                Interlocked.Increment(ref failures);
                Logger.Info($"Текст {sourceName} не получен: {ex.Message}");
                return null;
            }
        }

        var loaded = await Task.WhenAll(found.Take(MaxResults).Select(LoadSafeAsync)).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        var results = loaded.OfType<OnlineLyricsResult>().ToList();
        // Таймаут отдельного варианта не отменяет тексты, которые уже успели загрузиться.
        if (results.Count > 0) return results;
        // При обрыве соединения повторяем только загрузку текста, сохраняя уже найденные ID.
        if (timeouts == 0 && !retry.IsEmpty)
        {
            await Task.Delay(250, sourceToken).ConfigureAwait(false);
            var pending = retry.ToArray();
            failures -= pending.Length;
            var recovered = await Task.WhenAll(pending.Select(LoadSafeAsync)).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            results.AddRange(recovered.OfType<OnlineLyricsResult>());
            if (results.Count > 0) return results;
        }
        if (timeouts > 0) throw new OperationCanceledException(sourceToken);
        if (failures > 0) throw new InvalidOperationException("тексты найденных вариантов не загрузились");
        return results;
    }

    private static async Task<OnlineLyricsResult?> LoadNeteaseAsync(NeteaseSearchResult result, CancellationToken token)
    {
        try
        {
            var lyric = await ProviderHelper.NeteaseApi.GetLyric(result.Id).WaitAsync(token).ConfigureAwait(false);
            string? text = lyric?.Lrc?.Lyric;
            if (lyric is null || lyric.Nolyric || string.IsNullOrWhiteSpace(text)) return null;

            long id = long.TryParse(result.Id, out long parsed) ? -Math.Abs(parsed) : -1;
            return CreateResult(id, result, text, SourceName);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            throw;
        }
    }

    private static async Task<OnlineLyricsResult?> LoadQqAsync(QQMusicSearchResult result, CancellationToken token)
    {
        try
        {
            var lyric = await ProviderHelper.QQMusicApi.GetLyric(result.Mid).WaitAsync(token).ConfigureAwait(false);
            string? text = lyric?.Lyric;
            if (string.IsNullOrWhiteSpace(text)) return null;

            // У QQ Music нет числового идентификатора, пригодного как ключ: берём стабильный хеш mid (string.GetHashCode
            // в .NET меняется от запуска к запуску) и уводим его в отдельный диапазон, чтобы он не пересёкся с NetEase.
            long id = -(1_000_000_000_000L + StableHash(result.Mid));
            return CreateResult(id, result, text, QqSourceName);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            throw;
        }
    }

    // FNV-1a, 32 бита: детерминированный хеш строки.
    internal static long StableHash(string value)
    {
        uint hash = 2166136261;
        foreach (char symbol in value)
        {
            hash ^= symbol;
            hash *= 16777619;
        }

        return hash;
    }

    // null, если в тексте одни служебные строки (авторы, композитор): такой «результат» не нужен ни в списке, ни на экране.
    private static OnlineLyricsResult? CreateResult(long id, ISearchResult result, string lyricText, string source)
    {
        string text = lyricText.Trim();
        bool synced = TimestampRegex.IsMatch(text);
        if (!LyricsTextHygiene.HasRealLyrics(synced ? text : null, synced ? null : text)) return null;

        return new OnlineLyricsResult(
            id,
            result.Title,
            // Artist — член интерфейса по умолчанию, у конкретного класса его нет: собираем строку из списка исполнителей.
            string.Join(", ", result.Artists),
            result.Album ?? string.Empty,
            (result.DurationMs ?? 0) / 1000.0,
            synced ? null : text,
            synced ? text : null,
            source);
    }
}
