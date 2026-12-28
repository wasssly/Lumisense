using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Net.Http;

namespace Lumisense;

// Unison (unison.betterlyrics.org): краудсорс-база текстов Better Lyrics. Поиск по названию и исполнителю отдаёт варианты, лучший первым;
// текст приходит в самом ответе как TTML, LRC или простой текст. Условие сервиса: «Lyrics from Unison» (подпись есть в настройках и
// в названии источника). Работает только при включённых UseExtraLyricsSource и UseUnisonLyrics: данные уходят на сервер сервиса.
internal static partial class UnisonLyricsSource
{
    public const string SourceName = "Unison";

    // Второй адрес — прежний домен сервиса, он отвечает тем же.
    internal static readonly string[] Servers =
    {
        "https://unison.betterlyrics.org",
        "https://unison.boidu.dev",
    };

    private const int MaxResults = 4;

    private static readonly HttpClient Http = ExtraLyricsHttp.CreateClient();

    [GeneratedRegex(@"^\s*\[\d{1,3}:\d{2}", RegexOptions.Multiline)]
    private static partial Regex LrcTimestamp();

    internal static TimeSpan SearchTimeout(bool explicitlySelected) =>
        explicitlySelected ? ExtraLyricsHttp.SourceTimeout : TimeSpan.FromSeconds(3);

    public static Task<IReadOnlyList<OnlineLyricsResult>> SearchAsync(string title, string artist, bool explicitlySelected, CancellationToken token)
    {
        if (string.IsNullOrWhiteSpace(title)) return Task.FromResult<IReadOnlyList<OnlineLyricsResult>>(Array.Empty<OnlineLyricsResult>());
        return ExtraLyricsHttp.GuardAsync(SourceName, sourceToken => LoadAsync(Http, title.Trim(), artist, sourceToken), token, SearchTimeout(explicitlySelected));
    }

    internal static async Task<IReadOnlyList<OnlineLyricsResult>> LoadAsync(HttpClient http, string title, string artist, CancellationToken token)
    {
        foreach (string server in Servers)
        {
            try
            {
                // Строгий поиск по названию и исполнителю; если он пуст, мягкий по строке запроса (сервис ищет и по тексту, и по метаданным).
                foreach (string url in new[] { BuildUrl(server, title, artist), BuildQueryUrl(server, title, artist) })
                {
                    string? json = await ExtraLyricsHttp.GetTextAsync(http, url, SourceName, token).ConfigureAwait(false);
                    if (json is null) continue;

                    IReadOnlyList<OnlineLyricsResult> results = ParseResponse(json);
                    if (results.Count > 0) return results;
                }

                // Сервер ответил, но вариантов нет: второй адрес — то же самое, повторять не нужно.
                return Array.Empty<OnlineLyricsResult>();
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (ex is HttpRequestException or JsonException)
            {
                // Последний сбой должен дойти до счётчика пауз источника.
                if (server == Servers[^1]) throw;
                Logger.Info($"Unison ({server}) не ответил: {ex.Message}");
            }
        }

        return Array.Empty<OnlineLyricsResult>();
    }

    internal static string BuildUrl(string server, string title, string artist)
    {
        var builder = new StringBuilder(server.TrimEnd('/')).Append("/lyrics/search?song=").Append(Uri.EscapeDataString(title));
        string? cleanArtist = ExtraLyricsHttp.CleanArtist(artist);
        if (cleanArtist is not null) builder.Append("&artist=").Append(Uri.EscapeDataString(cleanArtist));
        return builder.ToString();
    }

    internal static string BuildQueryUrl(string server, string title, string artist) =>
        $"{server.TrimEnd('/')}/lyrics/search?q={Uri.EscapeDataString(ExtraLyricsHttp.BuildTitleQuery(title, artist))}";

    // Ответ: {"success":true,"data":[{id, song, artist, lyrics, format: "ttml"|"lrc"|"plain", hidden, ...}]}; один объект тоже допустим.
    internal static IReadOnlyList<OnlineLyricsResult> ParseResponse(string json)
    {
        var results = new List<OnlineLyricsResult>();
        try
        {
            using JsonDocument document = JsonDocument.Parse(json);
            JsonElement root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("data", out JsonElement data)) return results;

            IEnumerable<JsonElement> items = data.ValueKind switch
            {
                JsonValueKind.Array => data.EnumerateArray().ToList(),
                JsonValueKind.Object => new[] { data },
                _ => Array.Empty<JsonElement>(),
            };

            foreach (JsonElement item in items)
            {
                if (results.Count >= MaxResults) break;
                if (item.ValueKind != JsonValueKind.Object || OnlineLyricsJson.GetBool(item, "hidden")) continue;

                (string? synced, string? plain) = ReadLyrics(OnlineLyricsJson.GetString(item, "lyrics"), OnlineLyricsJson.GetString(item, "format"));
                if (synced is null && plain is null) continue;

                string title = OnlineLyricsJson.GetString(item, "song")?.Trim() ?? string.Empty;
                if (title.Length == 0) continue;

                string artist = OnlineLyricsJson.GetString(item, "artist")?.Trim() ?? string.Empty;
                string album = OnlineLyricsJson.GetString(item, "album")?.Trim() ?? string.Empty;
                long sourceId = long.TryParse(OnlineLyricsJson.GetString(item, "id"), out long parsedId) && parsedId > 0
                    ? parsedId
                    : LyricifyLyricsSource.StableHash($"{title}|{artist}");

                results.Add(new OnlineLyricsResult(-(9_000_000_000_000L + sourceId), title, artist, album,
                    OnlineLyricsJson.GetDouble(item, "duration"), plain, synced, SourceName));
            }
        }
        catch (JsonException)
        {
            results.Clear();
        }

        return results;
    }

    internal static (string? Synced, string? Plain) ReadLyrics(string? lyrics, string? format)
    {
        if (string.IsNullOrWhiteSpace(lyrics)) return (null, null);

        string kind = format?.Trim().ToLowerInvariant() ?? string.Empty;
        if (kind == "ttml" || lyrics.TrimStart().StartsWith('<')) return TtmlLyricsParser.Parse(lyrics);
        if (kind == "lrc" || LrcTimestamp().IsMatch(lyrics))
            return LrcTimestamp().IsMatch(lyrics) ? (lyrics.Trim(), null) : (null, lyrics.Trim());

        return (null, lyrics.Trim());
    }
}
