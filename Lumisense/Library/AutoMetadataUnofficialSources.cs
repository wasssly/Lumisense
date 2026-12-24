using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Lumisense;

// Неофициальные источники без ключей: Яндекс Музыка, YouTube Music (внутренний youtubei) и NetEase Cloud Music. Формат ответа может
// измениться, поэтому они выключены по умолчанию (SearchSources.All их не включает), а разбор терпим к пустым полям.
// Оценка считается так же, как у iTunes и Deezer.
public static partial class AutoMetadataService
{
    private static readonly RateGate YandexGate = new(TimeSpan.FromMilliseconds(800));
    private static readonly RateGate YouTubeMusicGate = new(TimeSpan.FromSeconds(1.5));

    private static readonly RateGate NetEaseGate = new(TimeSpan.FromSeconds(1));

    // Фильтр «Песни» в поиске YouTube Music (тот же, что использует ytmusicapi).
    private const string YouTubeMusicSongsFilter = "EgWKAQIIAWoMEA4QChADEAQQCRAF";

    // ----- Яндекс Музыка -----

    public static async Task<List<Candidate>> SearchYandexAsync(string artist, string title, string album, CancellationToken token)
    {
        title = title.Trim();
        artist = artist.Trim();
        if (title.Length == 0) return new List<Candidate>();

        await YandexGate.WaitAsync(token);
        string text = Uri.EscapeDataString($"{artist} {title}".Trim());
        using var response = await CoverArtProviders.Http.GetAsync($"https://api.music.yandex.net/search?text={text}&type=track&page=0&pageSize=12", token);
        response.EnsureSuccessStatusCode();
        string json = Encoding.UTF8.GetString(await CoverArtProviders.ReadBytesWithLimitAsync(response.Content, CoverArtProviders.MaxApiJsonBytes, token));
        return ParseYandex(json, artist, title);
    }

    // Ответ вида {"result":{"tracks":{"results":[{"title","durationMs","artists":[{"name"}],"albums":[{"title","year","trackPosition":{"index"}}]}]}}}.
    internal static List<Candidate> ParseYandex(string json, string queryArtist, string queryTitle)
    {
        var result = new List<Candidate>();
        using var doc = JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty("result", out var r) || !r.TryGetProperty("tracks", out var tracks)
            || !tracks.TryGetProperty("results", out var items) || items.ValueKind != JsonValueKind.Array) return result;

        foreach (var item in items.EnumerateArray())
        {
            string title = item.TryGetProperty("title", out var t) && t.ValueKind == JsonValueKind.String ? t.GetString() ?? "" : "";
            if (title.Length == 0) continue;

            var names = new List<string>();
            if (item.TryGetProperty("artists", out var artists) && artists.ValueKind == JsonValueKind.Array)
                foreach (var a in artists.EnumerateArray())
                    if (a.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String && n.GetString() is { Length: > 0 } name) names.Add(name);
            string artist = string.Join(", ", names);

            string album = "";
            int year = 0, number = 0;
            string? coverUri = item.TryGetProperty("coverUri", out var coverEl) && coverEl.ValueKind == JsonValueKind.String ? coverEl.GetString() : null;
            if (item.TryGetProperty("albums", out var albums) && albums.ValueKind == JsonValueKind.Array && albums.GetArrayLength() > 0)
            {
                var first = albums[0];
                if (string.IsNullOrEmpty(coverUri))
                    coverUri = first.TryGetProperty("coverUri", out var albumCover) && albumCover.ValueKind == JsonValueKind.String ? albumCover.GetString() : null;
                album = first.TryGetProperty("title", out var at) && at.ValueKind == JsonValueKind.String ? at.GetString() ?? "" : "";
                year = first.TryGetProperty("year", out var y) && y.TryGetInt32(out int yy) ? yy : 0;
                if (first.TryGetProperty("trackPosition", out var pos) && pos.TryGetProperty("index", out var idx) && idx.TryGetInt32(out int index))
                    number = index;
            }

            int seconds = item.TryGetProperty("durationMs", out var dm) && dm.TryGetInt32(out int ms) ? ms / 1000 : 0;
            // coverUri приходит без схемы и с маркером размера «%%».
            string? coverUrl = coverUri is { Length: > 0 } && coverUri.Contains("%%") ? "https://" + coverUri.Replace("%%", "1000x1000") : null;
            int score = MatchScore(queryArtist, queryTitle, artist, title);
            if (score >= MinSecondarySourceScore)
                result.Add(new Candidate(title, artist, album, year, number, null, score, "Yandex Music", seconds, coverUrl));
        }

        return result.OrderByDescending(x => x.Score).Take(6).ToList();
    }

    // ----- NetEase Cloud Music -----

    public static async Task<List<Candidate>> SearchNetEaseAsync(string artist, string title, string album, CancellationToken token)
    {
        title = title.Trim();
        artist = artist.Trim();
        if (title.Length == 0) return new List<Candidate>();

        await NetEaseGate.WaitAsync(token);
        string text = Uri.EscapeDataString($"{artist} {title}".Trim());
        using var response = await CoverArtProviders.Http.GetAsync($"https://music.163.com/api/cloudsearch/pc?s={text}&type=1&limit=12", token);
        response.EnsureSuccessStatusCode();
        string json = Encoding.UTF8.GetString(await CoverArtProviders.ReadBytesWithLimitAsync(response.Content, CoverArtProviders.MaxApiJsonBytes, token));
        return ParseNetEase(json, artist, title);
    }

    // Ответ вида {"result":{"songs":[{"name","dt","no","publishTime","ar":[{"name"}],"al":{"name","picUrl"}}]}}.
    // Иногда вместо объекта result приходит зашифрованная строка: такой ответ считается пустым.
    internal static List<Candidate> ParseNetEase(string json, string queryArtist, string queryTitle)
    {
        var result = new List<Candidate>();
        using var doc = JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty("result", out var r) || r.ValueKind != JsonValueKind.Object
            || !r.TryGetProperty("songs", out var items) || items.ValueKind != JsonValueKind.Array) return result;

        foreach (var item in items.EnumerateArray())
        {
            string title = item.TryGetProperty("name", out var t) && t.ValueKind == JsonValueKind.String ? t.GetString() ?? "" : "";
            if (title.Length == 0) continue;

            var names = new List<string>();
            if (item.TryGetProperty("ar", out var artists) && artists.ValueKind == JsonValueKind.Array)
                foreach (var a in artists.EnumerateArray())
                    if (a.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String && n.GetString() is { Length: > 0 } name) names.Add(name);
            string artist = string.Join(", ", names);

            string album = "";
            string? coverUrl = null;
            if (item.TryGetProperty("al", out var al) && al.ValueKind == JsonValueKind.Object)
            {
                album = al.TryGetProperty("name", out var an) && an.ValueKind == JsonValueKind.String ? an.GetString() ?? "" : "";
                // Ссылки приходят по http, а обложки качаются только по https.
                if (al.TryGetProperty("picUrl", out var pic) && pic.ValueKind == JsonValueKind.String && pic.GetString() is { Length: > 0 } picUrl)
                    coverUrl = Regex.Replace(picUrl, "^http://", "https://") + "?param=1000y1000";
            }

            int year = item.TryGetProperty("publishTime", out var p) && p.ValueKind == JsonValueKind.Number && p.TryGetInt64(out long published)
                       && published > 0 && published < 4_102_444_800_000
                ? DateTimeOffset.FromUnixTimeMilliseconds(published).Year : 0;
            int number = item.TryGetProperty("no", out var no) && no.ValueKind == JsonValueKind.Number && no.TryGetInt32(out int num) ? num : 0;
            int seconds = item.TryGetProperty("dt", out var dt) && dt.ValueKind == JsonValueKind.Number && dt.TryGetInt32(out int ms) ? ms / 1000 : 0;

            // Запрос обычно называет одного исполнителя, а каталог перечисляет всех участников.
            int score = Math.Max(MatchScore(queryArtist, queryTitle, artist, title),
                names.Count > 1 ? MatchScore(queryArtist, queryTitle, names[0], title) : 0);
            if (score >= MinSecondarySourceScore)
                result.Add(new Candidate(title, artist, album, year, number, null, score, "NetEase", seconds, coverUrl));
        }

        return result.OrderByDescending(x => x.Score).Take(6).ToList();
    }

    // ----- YouTube Music -----

    public static async Task<List<Candidate>> SearchYouTubeMusicAsync(string artist, string title, string album, CancellationToken token)
    {
        title = title.Trim();
        artist = artist.Trim();
        if (title.Length == 0) return new List<Candidate>();

        string body = JsonSerializer.Serialize(new
        {
            context = new { client = new { clientName = "WEB_REMIX", clientVersion = "1.20250101.01.00", hl = "en", gl = "US" } },
            query = $"{artist} {title}".Trim(),
            @params = YouTubeMusicSongsFilter
        });

        await YouTubeMusicGate.WaitAsync(token);
        using var request = new HttpRequestMessage(HttpMethod.Post, "https://music.youtube.com/youtubei/v1/search?prettyPrint=false")
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json")
        };
        request.Headers.TryAddWithoutValidation("Origin", "https://music.youtube.com");
        request.Headers.TryAddWithoutValidation("Cookie", "SOCS=CAI");
        request.Headers.TryAddWithoutValidation("Accept-Language", "en-US,en;q=0.9");
        using var response = await CoverArtProviders.Http.SendAsync(request, token);
        response.EnsureSuccessStatusCode();
        string json = Encoding.UTF8.GetString(await CoverArtProviders.ReadBytesWithLimitAsync(response.Content, CoverArtProviders.MaxApiJsonBytes, token));
        return ParseYouTubeMusic(json, artist, title);
    }

    // Ответ — глубокое дерево; строки результатов ищутся по имени musicResponsiveListItemRenderer на любой глубине, чтобы небольшие
    // изменения вёрстки ответа не ломали разбор. В строке песни первая колонка — название, вторая — «Исполнитель • Альбом • 3:45».
    // Года и номера трека в поиске нет.
    internal static List<Candidate> ParseYouTubeMusic(string json, string queryArtist, string queryTitle)
    {
        var result = new List<Candidate>();
        using var doc = JsonDocument.Parse(json);
        foreach (var row in FindProperties(doc.RootElement, "musicResponsiveListItemRenderer").Take(20))
        {
            if (!row.TryGetProperty("flexColumns", out var columns) || columns.ValueKind != JsonValueKind.Array || columns.GetArrayLength() < 2) continue;

            var titleRuns = RunsOfColumn(columns[0]);
            string title = titleRuns.Count > 0 ? titleRuns[0] : "";
            if (title.Length == 0) continue;

            // Группы второй колонки между разделителями « • »; внутри группы исполнители идут через « & » или «, ».
            var groups = new List<string>();
            var current = new StringBuilder();
            foreach (string run in RunsOfColumn(columns[1]))
            {
                if (run.Trim() == "•")
                {
                    groups.Add(current.ToString().Trim());
                    current.Clear();
                }
                else current.Append(run);
            }

            groups.Add(current.ToString().Trim());
            groups.RemoveAll(g => g.Length == 0);
            if (groups.Count > 0 && groups[0].Equals("Song", StringComparison.OrdinalIgnoreCase)) groups.RemoveAt(0);

            int seconds = 0;
            if (groups.Count > 0 && ParseClock(groups[^1]) is { } parsed)
            {
                seconds = parsed;
                groups.RemoveAt(groups.Count - 1);
            }

            // Без длительности это скорее видео или подкаст, чем песня.
            if (seconds == 0 || groups.Count == 0) continue;

            string artist = groups[0].Replace(" & ", ", ");
            string album = groups.Count > 1 ? groups[1] : "";
            int score = MatchScore(queryArtist, queryTitle, groups[0].Split([" & ", ", "], StringSplitOptions.None)[0], title);
            if (score < MinSecondarySourceScore) score = MatchScore(queryArtist, queryTitle, artist, title);
            if (score >= MinSecondarySourceScore)
                result.Add(new Candidate(title, artist, album, 0, 0, null, score, "YouTube Music", seconds, YouTubeCoverUrl(row)));
        }

        return result.OrderByDescending(x => x.Score).Take(6).ToList();
    }

    // Квадратная обложка из ответа: берётся самая крупная миниатюра и растягивается до 1200 px (размер зашит в конец ссылки).
    private static string? YouTubeCoverUrl(JsonElement row)
    {
        foreach (var thumbnails in FindProperties(row, "thumbnails").Take(1))
        {
            if (thumbnails.ValueKind != JsonValueKind.Array || thumbnails.GetArrayLength() == 0) continue;

            var last = thumbnails[thumbnails.GetArrayLength() - 1];
            if (!last.TryGetProperty("url", out var urlElement) || urlElement.ValueKind != JsonValueKind.String) continue;

            string url = urlElement.GetString() ?? "";
            return url.Contains("googleusercontent.com") || url.Contains("ggpht.com")
                ? Regex.Replace(url, @"=w\d+-h\d+[^/]*$", "=w1200-h1200-l90-rj")
                : null;
        }

        return null;
    }

    private static List<string> RunsOfColumn(JsonElement column)
    {
        var runs = new List<string>();
        if (column.TryGetProperty("musicResponsiveListItemFlexColumnRenderer", out var renderer)
            && renderer.TryGetProperty("text", out var text) && text.TryGetProperty("runs", out var array) && array.ValueKind == JsonValueKind.Array)
            foreach (var run in array.EnumerateArray())
                if (run.TryGetProperty("text", out var t) && t.ValueKind == JsonValueKind.String) runs.Add(t.GetString() ?? "");
        return runs;
    }

    private static int? ParseClock(string value)
    {
        var match = Regex.Match(value.Trim(), @"^(?:(\d+):)?(\d{1,2}):(\d{2})$");
        if (!match.Success) return null;

        int hours = match.Groups[1].Success ? int.Parse(match.Groups[1].Value) : 0;
        return hours * 3600 + int.Parse(match.Groups[2].Value) * 60 + int.Parse(match.Groups[3].Value);
    }

    private static IEnumerable<JsonElement> FindProperties(JsonElement element, string name)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            foreach (var property in element.EnumerateObject())
            {
                if (property.Name == name) yield return property.Value;
                else
                    foreach (var inner in FindProperties(property.Value, name)) yield return inner;
            }
        }
        else if (element.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in element.EnumerateArray())
                foreach (var inner in FindProperties(item, name)) yield return inner;
        }
    }
}
