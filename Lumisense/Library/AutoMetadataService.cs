using System.Buffers.Binary;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Lumisense;

// Экспериментальный поиск правильных тегов и обложки (AppSettings.AutoMetadataEnabled). Ничего не записывает в файл:
// возвращает варианты, а окно AutoMetadataWindow показывает «было → станет» и передаёт выбранное в окно тегов.
public static partial class AutoMetadataService
{
    public sealed record Candidate(
        string Title, string Artist, string Album, int Year, int TrackNumber,
        string? ReleaseId, int Score, string Source, int DurationSeconds = 0, string? CoverUrl = null);

    private const int MaxCoverBytes = 8 * 1024 * 1024;

    // Оценка MusicBrainz, начиная с которой при подборе для целой папки вариант отмечается галочкой сам; остальные пользователь
    // отмечает вручную после просмотра.
    public const int ConfidentScore = 90;

    public static bool IsConfident(Candidate candidate) => candidate.Score >= ConfidentScore;

    // Из имени файла вида «Исполнитель - Название (feat. …)» достаёт пару для запроса, когда теги пустые.
    public static (string Artist, string Title) GuessFromFileName(string filePath)
    {
        string stem = Path.GetFileNameWithoutExtension(filePath);
        stem = Regex.Replace(stem, @"^\s*\d{1,3}[\s.\-_)]+(?=\D)", "");
        stem = stem.Replace('_', ' ').Trim();
        int dash = stem.IndexOf(" - ", StringComparison.Ordinal);
        return dash > 0 ? (stem[..dash].Trim(), stem[(dash + 3)..].Trim()) : (string.Empty, stem);
    }

    // Мусор в названии из имён файлов и роликов: «(Official Video)», «[Lyrics]», «| Official Audio», « - Topic».
    private static readonly Regex JunkBrackets = new(
        @"\s*[\(\[\{]\s*(?:official\s*(?:music\s*)?(?:video|audio|lyric\s*video|visuali[sz]er)|lyrics?(?:\s*video)?|audio|video|visuali[sz]er|music\s*video|hd|hq|4k|premiere|full\s*(?:song|track|version)|клип|официальн\w*(?:\s+\w+)?|текст(?:\s+песни)?|аудио|видео)\s*[\)\]\}]",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex JunkTail = new(@"\s*[|/]\s*(?:official|lyrics?|audio|video|клип|текст).*$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex TitleSeparator = new(@"\s[-–—]\s");

    private static string TidyQueryPart(string value)
    {
        string text = (value ?? string.Empty).Replace('_', ' ').Replace('\u00A0', ' ');
        text = JunkBrackets.Replace(text, " ");
        text = JunkTail.Replace(text, string.Empty);
        text = Regex.Replace(text, @"\s+-\s+Topic$", string.Empty, RegexOptions.IgnoreCase);
        return Regex.Replace(text, @"\s+", " ").Trim().Trim('-', '–', '—').Trim();
    }

    // Приводит пару «исполнитель / название» к тому, что понимают источники: в теге названия часто стоит «Исполнитель - Название»,
    // и запрос с повторённым исполнителем ничего не находит. Общая для ручного и автоматического поиска.
    public static (string Artist, string Title) CleanQuery(string artist, string title)
    {
        artist = TidyQueryPart(artist);
        title = TidyQueryPart(title);
        if (title.Length == 0) return (artist, title);

        var split = TitleSeparator.Match(title);
        if (!split.Success) return (artist, title);

        string left = title[..split.Index].Trim();
        string right = title[(split.Index + split.Length)..].Trim();
        if (left.Length == 0 || right.Length == 0) return (artist, title);

        string known = Normalize(artist);
        if (known.Length == 0) return (left, right);

        bool Same(string part)
        {
            string n = Normalize(part);
            return n.Length > 0 && (n == known || (n.Length >= 3 && known.Length >= 3 && (n.Contains(known) || known.Contains(n))));
        }

        if (Same(left)) return (artist, right);
        if (Same(right)) return (artist, left);
        return (artist, title);
    }

    private static string Quote(string value) => "\"" + value.Replace("\\", " ").Replace("\"", " ").Trim() + "\"";

    public static async Task<List<Candidate>> SearchByTagsAsync(string artist, string title, string album, CancellationToken token)
    {
        title = title.Trim();
        artist = artist.Trim();
        if (title.Length == 0) return new List<Candidate>();

        var query = new StringBuilder("recording:").Append(Quote(title));
        if (artist.Length > 0) query.Append(" AND artist:").Append(Quote(artist));
        if (album.Trim().Length > 0) query.Append(" AND release:").Append(Quote(album));

        string url = $"https://musicbrainz.org/ws/2/recording/?query={Uri.EscapeDataString(query.ToString())}&fmt=json&limit=8";
        string json = await CoverArtProviders.GetMusicBrainzJsonAsync(url, token);
        return ParseMusicBrainz(json);
    }

    internal static List<Candidate> ParseMusicBrainz(string json)
    {
        var result = new List<Candidate>();
        using var doc = JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty("recordings", out var recordings) || recordings.ValueKind != JsonValueKind.Array)
            return result;

        foreach (var rec in recordings.EnumerateArray())
        {
            string title = rec.TryGetProperty("title", out var t) ? t.GetString() ?? "" : "";
            if (title.Length == 0) continue;
            int score = rec.TryGetProperty("score", out var s) && s.TryGetInt32(out int sc) ? sc : 0;

            var artist = new StringBuilder();
            if (rec.TryGetProperty("artist-credit", out var credits) && credits.ValueKind == JsonValueKind.Array)
            {
                foreach (var credit in credits.EnumerateArray())
                {
                    if (credit.TryGetProperty("name", out var n)) artist.Append(n.GetString());
                    if (credit.TryGetProperty("joinphrase", out var j)) artist.Append(j.GetString());
                }
            }

            int seconds = rec.TryGetProperty("length", out var lengthEl) && lengthEl.TryGetInt32(out int lengthMs) ? lengthMs / 1000 : 0;

            // Не больше двух релизов на запись: у популярного трека десятки переизданий.
            int taken = 0;
            if (rec.TryGetProperty("releases", out var releases) && releases.ValueKind == JsonValueKind.Array)
            {
                foreach (var rel in releases.EnumerateArray())
                {
                    if (taken >= 2) break;
                    string album = rel.TryGetProperty("title", out var at) ? at.GetString() ?? "" : "";
                    string? id = rel.TryGetProperty("id", out var idEl) ? idEl.GetString() : null;
                    int year = 0;
                    if (rel.TryGetProperty("date", out var d) && d.GetString() is { Length: >= 4 } date)
                        int.TryParse(date.AsSpan(0, 4), out year);
                    int number = 0;
                    if (rel.TryGetProperty("media", out var media) && media.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var m in media.EnumerateArray())
                        {
                            if (m.TryGetProperty("track", out var tracks) && tracks.ValueKind == JsonValueKind.Array)
                                foreach (var tr in tracks.EnumerateArray())
                                    if (tr.TryGetProperty("number", out var num) && int.TryParse(num.GetString(), out int n2)) { number = n2; break; }
                            if (number > 0) break;
                        }
                    }

                    result.Add(new Candidate(title, artist.ToString(), album, year, number, id, score, "MusicBrainz", seconds));
                    taken++;
                }
            }

            if (taken == 0)
                result.Add(new Candidate(title, artist.ToString(), string.Empty, 0, 0, null, score, "MusicBrainz", seconds));
        }

        return result.OrderByDescending(c => c.Score).ThenByDescending(c => c.ReleaseId is not null).Take(8).ToList();
    }

    // Меньшая обложка берётся, только если крупнее нигде не нашлось.
    public const int PreferredCoverSize = 1000;

    // Обложка варианта: та, что отдал сам источник, затем Cover Art Archive, затем поиск по каталогам. Если найденная меньше
    // PreferredCoverSize, в каталогах ищется крупная обложка того же альбома (не чужого: сверяется название альбома).
    public static async Task<byte[]?> FindCoverAsync(Candidate candidate, CancellationToken token, SearchSources sources = SearchSources.All)
    {
        byte[]? best = null;
        try
        {
            bool Keep(byte[]? bytes)
            {
                if (bytes is null) return false;
                if (best is null || CoverSize(bytes) > CoverSize(best)) best = bytes;
                return CoverSize(best) >= PreferredCoverSize;
            }

            if (candidate.CoverUrl is { Length: > 0 } own && Keep(await DownloadCoverAsync(own, token))) return best;

            if (candidate.ReleaseId is { Length: > 0 } id)
            {
                string release = $"https://coverartarchive.org/release/{Uri.EscapeDataString(id)}";
                byte[]? archived = await DownloadCoverAsync(release + "/front-1200", token)
                                   ?? await DownloadCoverAsync(release + "/front-500", token);
                if (Keep(archived)) return best;
            }

            var (artist, title) = CleanQuery(candidate.Artist, candidate.Title);
            string knownArtist = Normalize(PrimaryArtist(artist));
            string knownAlbum = Normalize(candidate.Album);
            // Уже найденную обложку заменяет только обложка того же альбома.
            if (best is not null && knownAlbum.Length == 0) return best;

            var queries = new List<string>();
            void AddQuery(string query)
            {
                query = query.Trim();
                if (query.Length > 0 && !queries.Contains(query, StringComparer.OrdinalIgnoreCase)) queries.Add(query);
            }

            AddQuery($"{PrimaryArtist(artist)} {title}");
            if (candidate.Album.Length > 0 && knownAlbum != Normalize(title)) AddQuery($"{PrimaryArtist(artist)} {candidate.Album}");
            if (artist.Length == 0) AddQuery(title);

            var providers = new List<Func<string, CancellationToken, Task<List<CoverArtProviders.ArtResult>>>>
                { CoverArtProviders.SearchItunesAsync, CoverArtProviders.SearchDeezerAsync };
            // Неофициальный источник спрашивается только по отметке пользователя.
            if (sources.HasFlag(SearchSources.Yandex) && !LyricsSourceHealth.IsPaused(CoverArtProviders.YandexHealthKey)) providers.Add(CoverArtProviders.SearchYandexMusicAsync);
            foreach (string query in queries)
            {
                foreach (var provider in providers)
                {
                    foreach (var result in await provider(query, token))
                    {
                        // С известным исполнителем берётся только обложка, в подписи которой он есть: иначе подставится чужой альбом.
                        string label = Normalize(result.Label);
                        if (knownArtist.Length > 0 && !label.Contains(knownArtist)) continue;
                        if (best is not null && !label.Contains(knownAlbum)) continue;
                        byte[]? bytes = await DownloadCoverAsync(result.FullUrl, token);
                        if (Keep(bytes)) return best;
                        if (bytes is not null) break;
                    }
                }
            }

            return best;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return best;
        }
    }

    // Меньшая сторона картинки в пикселях; 0, если формат не распознан.
    internal static int CoverSize(byte[] data)
    {
        var (width, height) = ImageDimensions(data);
        return Math.Min(width, height);
    }

    // Размер читается из заголовка PNG или JPEG без декодирования: сервис не зависит от WPF.
    internal static (int Width, int Height) ImageDimensions(byte[] data)
    {
        if (data.Length >= 24 && data[0] == 0x89 && data[1] == 'P' && data[2] == 'N' && data[3] == 'G')
            return (BinaryPrimitives.ReadInt32BigEndian(data.AsSpan(16)), BinaryPrimitives.ReadInt32BigEndian(data.AsSpan(20)));

        if (data.Length < 4 || data[0] != 0xFF || data[1] != 0xD8) return (0, 0);
        int i = 2;
        while (i + 9 < data.Length)
        {
            if (data[i] != 0xFF) return (0, 0);
            byte marker = data[i + 1];
            if (marker == 0xFF) { i++; continue; }
            // SOF0–SOF15, кроме DHT (C4), JPG (C8) и DAC (CC).
            if (marker is >= 0xC0 and <= 0xCF and not (0xC4 or 0xC8 or 0xCC))
                return (BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(i + 7)), BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(i + 5)));
            i += 2 + BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(i + 2));
        }
        return (0, 0);
    }

    private static async Task<byte[]?> DownloadCoverAsync(string url, CancellationToken token)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps) return null;
        if (!CoverArtProviders.TrustedImageHosts.Any(host => uri.Host.Equals(host, StringComparison.OrdinalIgnoreCase)
                                                           || uri.Host.EndsWith("." + host, StringComparison.OrdinalIgnoreCase))) return null;

        try
        {
            using var response = await CoverArtProviders.Http.GetAsync(uri, token);
            return response.IsSuccessStatusCode
                ? await CoverArtProviders.ReadBytesWithLimitAsync(response.Content, MaxCoverBytes, token)
                : null;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return null;
        }
    }

    // ----- Звуковой отпечаток (Chromaprint + AcoustID) -----

    // fpcalc кладут рядом с программой (или в Tools) либо ставят в PATH.
    public static string? FindFpcalc()
    {
        string exe = OperatingSystem.IsWindows() ? "fpcalc.exe" : "fpcalc";
        string baseDir = AppContext.BaseDirectory;
        foreach (string candidate in new[] { Path.Combine(baseDir, exe), Path.Combine(baseDir, "Tools", exe) })
            if (File.Exists(candidate)) return candidate;

        string? path = Environment.GetEnvironmentVariable("PATH");
        if (path is null) return null;
        foreach (string dir in path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            try
            {
                string candidate = Path.Combine(dir.Trim(), exe);
                if (File.Exists(candidate)) return candidate;
            }
            catch (ArgumentException)
            {
            }
        }
        return null;
    }

    public static async Task<List<Candidate>> SearchByFingerprintAsync(string filePath, string apiKey, CancellationToken token)
    {
        string? fpcalc = FindFpcalc() ?? throw new FileNotFoundException("fpcalc не найден");

        var psi = new ProcessStartInfo(fpcalc)
        {
            RedirectStandardOutput = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        psi.ArgumentList.Add("-json");
        psi.ArgumentList.Add(filePath);

        using var process = Process.Start(psi) ?? throw new InvalidOperationException("fpcalc не запустился");
        Task<string> outputTask = process.StandardOutput.ReadToEndAsync(token);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(60));
        try
        {
            await process.WaitForExitAsync(timeout.Token);
        }
        catch (OperationCanceledException)
        {
            try { process.Kill(true); } catch (InvalidOperationException) { }
            throw;
        }

        string output = await outputTask;
        using var fp = JsonDocument.Parse(output);
        int duration = (int)Math.Round(fp.RootElement.GetProperty("duration").GetDouble());
        string fingerprint = fp.RootElement.GetProperty("fingerprint").GetString() ?? "";
        if (fingerprint.Length == 0) return new List<Candidate>();

        using var content = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["client"] = apiKey,
            ["duration"] = duration.ToString(),
            ["fingerprint"] = fingerprint,
            ["meta"] = "recordings releases",
        });
        using var response = await CoverArtProviders.Http.PostAsync("https://api.acoustid.org/v2/lookup", content, token);
        response.EnsureSuccessStatusCode();
        string json = Encoding.UTF8.GetString(
            await CoverArtProviders.ReadBytesWithLimitAsync(response.Content, CoverArtProviders.MaxApiJsonBytes, token));
        return ParseAcoustId(json);
    }

    internal static List<Candidate> ParseAcoustId(string json)
    {
        var list = new List<Candidate>();
        using var doc = JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty("results", out var results) || results.ValueKind != JsonValueKind.Array) return list;

        foreach (var res in results.EnumerateArray())
        {
            int score = res.TryGetProperty("score", out var s) ? (int)Math.Round(s.GetDouble() * 100) : 0;
            if (!res.TryGetProperty("recordings", out var recs) || recs.ValueKind != JsonValueKind.Array) continue;
            foreach (var rec in recs.EnumerateArray())
            {
                string title = rec.TryGetProperty("title", out var t) ? t.GetString() ?? "" : "";
                if (title.Length == 0) continue;
                string artist = rec.TryGetProperty("artists", out var arts) && arts.ValueKind == JsonValueKind.Array
                    ? string.Concat(arts.EnumerateArray().Select(a =>
                        (a.TryGetProperty("name", out var n) ? n.GetString() : "") + (a.TryGetProperty("joinphrase", out var j) ? j.GetString() : "")))
                    : "";
                string album = string.Empty; string? releaseId = null; int year = 0;
                if (rec.TryGetProperty("releases", out var rels) && rels.ValueKind == JsonValueKind.Array)
                {
                    foreach (var rel in rels.EnumerateArray())
                    {
                        album = rel.TryGetProperty("title", out var at) ? at.GetString() ?? "" : "";
                        releaseId = rel.TryGetProperty("id", out var id) ? id.GetString() : null;
                        if (rel.TryGetProperty("date", out var d) && d.TryGetProperty("year", out var y) && y.TryGetInt32(out int yy)) year = yy;
                        break;
                    }
                }
                list.Add(new Candidate(title, artist, album, year, 0, releaseId, score, "AcoustID"));
            }
        }
        return list.OrderByDescending(c => c.Score).Take(8).ToList();
    }
}
