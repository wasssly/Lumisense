using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Lumisense;

// Дополнительные источники для подбора тегов: iTunes Search и Deezer (оба без ключа). Они подключаются, когда MusicBrainz
// ничего уверенного не дал или временно недоступен. Своей оценки у них нет, поэтому она считается по схожести названия и
// исполнителя с запросом.
public static partial class AutoMetadataService
{
    // Пока MusicBrainz отвечает «слишком много запросов», его не дёргают, чтобы не тратить на ожидание каждый трек папки.
    private static DateTime _musicBrainzPausedUntilUtc = DateTime.MinValue;

    private sealed class RateGate(TimeSpan interval)
    {
        private readonly SemaphoreSlim _lock = new(1, 1);
        private DateTime _lastUtc = DateTime.MinValue;

        public async Task WaitAsync(CancellationToken token)
        {
            await _lock.WaitAsync(token);
            try
            {
                TimeSpan wait = _lastUtc + interval - DateTime.UtcNow;
                if (wait > TimeSpan.Zero) await Task.Delay(wait, token);
                _lastUtc = DateTime.UtcNow;
            }
            finally
            {
                _lock.Release();
            }
        }
    }

    // iTunes просит не чаще примерно 20 запросов в минуту; у Deezer лимит мягче.
    private static readonly RateGate ItunesGate = new(TimeSpan.FromSeconds(3));
    private static readonly RateGate DeezerGate = new(TimeSpan.FromMilliseconds(400));

    [Flags]
    public enum SearchSources
    {
        None = 0,
        MusicBrainz = 1,
        Itunes = 2,
        Deezer = 4,
        // Неофициальные источники без ключей: в All не входят, включаются только явным выбором.
        Yandex = 8,
        YouTubeMusic = 16,
        NetEase = 32,
        All = MusicBrainz | Itunes | Deezer
    }

    // FailedSources — источники, которые не ответили: без этого «ничего не нашлось» неотличимо от сбоя.
    public readonly record struct SearchOutcome(
        List<Candidate> Candidates, bool MusicBrainzBusy, bool MusicBrainzFailed, IReadOnlyList<string> FailedSources);

    // Ищет по очереди: MusicBrainz, затем iTunes и Deezer. Без queryAll останавливается на первом уверенном совпадении,
    // с queryAll опрашивает все выбранные (MusicBrainz иногда уверенно ошибается). Бросает исключение, только если
    // ничего не нашлось и ни один источник не ответил.
    public static async Task<SearchOutcome> SearchAsync(string artist, string title, string album, CancellationToken token,
        SearchSources sources = SearchSources.All, bool queryAll = false)
    {
        // «Исполнитель / Исполнитель - Название» превращается в «Исполнитель / Название», как и при автоматическом поиске.
        var (cleanArtist, cleanTitle) = CleanQuery(artist, title);
        if (cleanTitle.Length == 0) (cleanArtist, cleanTitle) = (artist.Trim(), title.Trim());

        var artists = SplitArtists(cleanArtist);
        string primary = artists.Count > 0 ? artists[0] : cleanArtist;
        var outcome = await SearchCoreAsync(primary, cleanTitle, album, token, sources, queryAll);
        if (outcome.Candidates.Count > 0 || cleanArtist.Length == 0) return outcome;

        // Ничего не нашлось: пробуются остальные исполнители из тега, затем одно название (в каталогах исполнитель бывает записан иначе).
        foreach (string artistQuery in artists.Skip(1).Take(2).Append(string.Empty))
        {
            try
            {
                var retry = await SearchCoreAsync(artistQuery, cleanTitle, string.Empty, token, sources, queryAll);
                if (retry.Candidates.Count == 0) continue;
                if (artistQuery.Length > 0) return retry;

                // Без исполнителя совпасть мог чужой трек с тем же названием: такой вариант не отмечается сам.
                return retry with
                {
                    Candidates = retry.Candidates.Select(c => c with { Score = Math.Min(c.Score, ConfidentScore - 1) }).ToList()
                };
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !token.IsCancellationRequested)
            {
                break;
            }
        }

        return outcome;
    }

    // «A;B», «A feat. B» — несколько исполнителей: каталоги по такой строке целиком ничего не находят. Запятая и «&» не
    // разделители: они часто входят в название группы.
    internal static List<string> SplitArtists(string artist) =>
        ArtistSeparator.Split(artist).Select(part => part.Trim()).Where(part => part.Length > 0).ToList();

    private static string PrimaryArtist(string artist) => SplitArtists(artist) is [var first, ..] ? first : artist;

    private static readonly Regex ArtistSeparator = new(@"\s*;\s*|\s+(?:feat\.?|ft\.|featuring)\s+", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static async Task<SearchOutcome> SearchCoreAsync(string artist, string title, string album, CancellationToken token,
        SearchSources sources, bool queryAll)
    {
        var all = new List<Candidate>();
        bool busy = false;
        bool failed = false;
        Exception? firstFailure = null;
        bool anySourceAnswered = false;
        var failedSources = new List<string>();

        if (!sources.HasFlag(SearchSources.MusicBrainz))
        {
            // MusicBrainz не выбран: его недоступность ни при чём.
        }
        else if (DateTime.UtcNow >= _musicBrainzPausedUntilUtc)
        {
            try
            {
                all.AddRange(await SearchByTagsAsync(artist, title, album, token));
                anySourceAnswered = true;
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                throw;
            }
            catch (CoverArtProviders.MusicBrainzBusyException ex)
            {
                busy = true;
                firstFailure = ex;
                failedSources.Add("MusicBrainz");
                Logger.Warn($"Подбор тегов, MusicBrainz: {ex.Message}");
                _musicBrainzPausedUntilUtc = DateTime.UtcNow.AddSeconds(60);
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
            {
                failed = true;
                firstFailure = ex;
                failedSources.Add("MusicBrainz");
                Logger.Warn($"Подбор тегов, MusicBrainz: {ex.Message}");
            }
        }
        else
        {
            busy = true;
            failedSources.Add("MusicBrainz");
        }

        if (queryAll || !all.Any(IsConfident))
        {
            var secondary = new List<(string Name, Func<string, string, string, CancellationToken, Task<List<Candidate>>> Search)>();
            if (sources.HasFlag(SearchSources.Itunes)) secondary.Add(("iTunes", SearchItunesAsync));
            if (sources.HasFlag(SearchSources.Deezer)) secondary.Add(("Deezer", SearchDeezerAsync));
            if (sources.HasFlag(SearchSources.Yandex)) secondary.Add(("Yandex Music", SearchYandexAsync));
            if (sources.HasFlag(SearchSources.YouTubeMusic)) secondary.Add(("YouTube Music", SearchYouTubeMusicAsync));
            if (sources.HasFlag(SearchSources.NetEase)) secondary.Add(("NetEase", SearchNetEaseAsync));

            foreach (var (name, search) in secondary)
            {
                try
                {
                    all.AddRange(await search(artist, title, album, token));
                    anySourceAnswered = true;
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
                {
                    firstFailure ??= ex;
                    failedSources.Add(name);
                    Logger.Warn($"Подбор тегов, {name}: {ex.Message}");
                }

                if (!queryAll && all.Any(IsConfident)) break;
            }
        }

        if (!anySourceAnswered && firstFailure is not null)
        {
            if (firstFailure is CoverArtProviders.MusicBrainzBusyException) throw firstFailure;
            throw new HttpRequestException(firstFailure.Message, firstFailure);
        }

        var unique = new List<Candidate>();
        foreach (var c in all.OrderByDescending(c => c.Score).ThenByDescending(c => c.ReleaseId is not null))
        {
            bool dup = unique.Any(u => Normalize(u.Title) == Normalize(c.Title) && Normalize(u.Artist) == Normalize(c.Artist)
                                        && Normalize(u.Album) == Normalize(c.Album) && u.Year == c.Year);
            if (!dup) unique.Add(c);
            if (unique.Count == 8) break;
        }

        return new SearchOutcome(unique, busy, failed, failedSources);
    }

    // ----- iTunes -----

    private static void CheckItunesAvailability()
    {
        if (LyricsSourceHealth.IsPaused(LyricsSourceHealth.Itunes))
            throw new HttpRequestException("iTunes Search temporarily paused");
    }

    public static async Task<List<Candidate>> SearchItunesAsync(string artist, string title, string album, CancellationToken token)
    {
        title = title.Trim();
        artist = artist.Trim();
        if (title.Length == 0) return new List<Candidate>();

        token.ThrowIfCancellationRequested();
        CheckItunesAvailability();

        await ItunesGate.WaitAsync(token);
        CheckItunesAvailability();
        string term = Uri.EscapeDataString($"{artist} {title}".Trim());
        using var response = await CoverArtProviders.Http.GetAsync($"https://itunes.apple.com/search?term={term}&entity=song&limit=12", token);
        if (response.StatusCode is System.Net.HttpStatusCode.Forbidden or System.Net.HttpStatusCode.TooManyRequests)
            LyricsSourceHealth.Failure(LyricsSourceHealth.Itunes, pauseImmediately: true);
        response.EnsureSuccessStatusCode();
        string json = Encoding.UTF8.GetString(await CoverArtProviders.ReadBytesWithLimitAsync(response.Content, CoverArtProviders.MaxApiJsonBytes, token));
        var candidates = ParseItunes(json, artist, title);
        LyricsSourceHealth.Success(LyricsSourceHealth.Itunes);
        return candidates;
    }

    internal static List<Candidate> ParseItunes(string json, string queryArtist, string queryTitle)
    {
        var result = new List<Candidate>();
        using var doc = JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty("results", out var items) || items.ValueKind != JsonValueKind.Array) return result;

        foreach (var item in items.EnumerateArray())
        {
            string title = item.TryGetProperty("trackName", out var t) ? t.GetString() ?? "" : "";
            string artist = item.TryGetProperty("artistName", out var a) ? a.GetString() ?? "" : "";
            if (title.Length == 0) continue;

            string album = item.TryGetProperty("collectionName", out var c) ? c.GetString() ?? "" : "";
            int year = 0;
            if (item.TryGetProperty("releaseDate", out var d) && d.GetString() is { Length: >= 4 } date)
                int.TryParse(date.AsSpan(0, 4), out year);
            int number = item.TryGetProperty("trackNumber", out var n) && n.TryGetInt32(out int num) ? num : 0;
            int seconds = item.TryGetProperty("trackTimeMillis", out var tm) && tm.TryGetInt32(out int ms) ? ms / 1000 : 0;

            string? artwork = item.TryGetProperty("artworkUrl100", out var art) ? art.GetString() : null;
            string? coverUrl = artwork is { Length: > 0 } ? Regex.Replace(artwork, @"\d+x\d+bb(?=\.\w+$)", "1200x1200bb") : null;
            int score = MatchScore(queryArtist, queryTitle, artist, title);
            if (score >= MinSecondarySourceScore)
                result.Add(new Candidate(title, artist, album, year, number, null, score, "iTunes", seconds, coverUrl));
        }

        return result.OrderByDescending(x => x.Score).Take(6).ToList();
    }

    // ----- Deezer -----

    public static async Task<List<Candidate>> SearchDeezerAsync(string artist, string title, string album, CancellationToken token)
    {
        title = title.Trim();
        artist = artist.Trim();
        if (title.Length == 0) return new List<Candidate>();

        string query = artist.Length > 0 ? $"artist:\"{Sanitize(artist)}\" track:\"{Sanitize(title)}\"" : Sanitize(title);
        await DeezerGate.WaitAsync(token);
        using var response = await CoverArtProviders.Http.GetAsync($"https://api.deezer.com/search/track?q={Uri.EscapeDataString(query)}&limit=10", token);
        response.EnsureSuccessStatusCode();
        string json = Encoding.UTF8.GetString(await CoverArtProviders.ReadBytesWithLimitAsync(response.Content, CoverArtProviders.MaxApiJsonBytes, token));
        return ParseDeezer(json, artist, title);
    }

    private static string Sanitize(string value) => value.Replace("\"", " ").Trim();

    internal static List<Candidate> ParseDeezer(string json, string queryArtist, string queryTitle)
    {
        var result = new List<Candidate>();
        using var doc = JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty("data", out var items) || items.ValueKind != JsonValueKind.Array) return result;

        foreach (var item in items.EnumerateArray())
        {
            string title = item.TryGetProperty("title", out var t) ? t.GetString() ?? "" : "";
            string artist = item.TryGetProperty("artist", out var a) && a.TryGetProperty("name", out var an) ? an.GetString() ?? "" : "";
            string album = item.TryGetProperty("album", out var al) && al.TryGetProperty("title", out var at) ? at.GetString() ?? "" : "";
            if (title.Length == 0) continue;

            // В ответе поиска Deezer нет года и номера трека, поэтому они остаются пустыми и в файле не меняются.
            int seconds = item.TryGetProperty("duration", out var du) && du.TryGetInt32(out int dur) ? dur : 0;
            string? coverUrl = null;
            if (item.TryGetProperty("album", out var albumObject))
                coverUrl = albumObject.TryGetProperty("cover_xl", out var xl) && xl.ValueKind == JsonValueKind.String ? xl.GetString()
                    : albumObject.TryGetProperty("cover_big", out var big) && big.ValueKind == JsonValueKind.String ? big.GetString() : null;
            int score = MatchScore(queryArtist, queryTitle, artist, title);
            if (score >= MinSecondarySourceScore)
                result.Add(new Candidate(title, artist, album, 0, 0, null, score, "Deezer", seconds, coverUrl));
        }

        return result.OrderByDescending(x => x.Score).Take(6).ToList();
    }

    // ----- Оценка схожести -----

    private const int MinSecondarySourceScore = 50;

    // Название и исполнитель без скобок, «feat.» и знаков препинания, в нижнем регистре.
    internal static string Normalize(string value)
    {
        string text = Regex.Replace(value ?? string.Empty, @"[\(\[][^\)\]]*[\)\]]", " ");
        text = Regex.Replace(text, @"\b(feat|ft|featuring)\b.*$", " ", RegexOptions.IgnoreCase);
        var sb = new StringBuilder();
        foreach (char ch in text.ToLowerInvariant())
            if (char.IsLetterOrDigit(ch)) sb.Append(ch);
        return sb.ToString();
    }

    // 100 — название и исполнитель совпали; без известного исполнителя не больше 80, чтобы галочка не ставилась сама.
    // Разная длительность (радио-версия, ремикс) снижает оценку; если длительность неизвестна, оценка не меняется.
    internal static int AdjustScoreByDuration(int score, int candidateSeconds, int fileSeconds)
    {
        if (score <= 0 || candidateSeconds <= 0 || fileSeconds <= 0) return score;

        int diff = Math.Abs(candidateSeconds - fileSeconds);
        int penalty = diff <= 4 ? 0 : diff <= 10 ? 5 : diff <= 30 ? 20 : 40;
        return Math.Max(1, score - penalty);
    }

    internal static int MatchScore(string queryArtist, string queryTitle, string artist, string title)
    {
        string qt = Normalize(queryTitle), ct = Normalize(title);
        if (qt.Length == 0 || ct.Length == 0) return 0;

        int score;
        if (qt == ct) score = 100;
        else if (qt.Length >= 3 && ct.Length >= 3 && (qt.Contains(ct) || ct.Contains(qt))) score = 70;
        else return 0;

        string qa = Normalize(queryArtist), ca = Normalize(artist);
        if (qa.Length == 0) return Math.Min(score, 80);
        if (qa == ca) return score;
        if (ca.Length > 0 && (qa.Contains(ca) || ca.Contains(qa))) return score - 8;
        return score - 45;
    }
}
