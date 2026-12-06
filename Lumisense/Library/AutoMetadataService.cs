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
        string? ReleaseId, int Score, string Source, int DurationSeconds = 0);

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

    // Обложка релиза из Cover Art Archive; если у релиза её нет — первая находка iTunes по «исполнитель название».
    public static async Task<byte[]?> FindCoverAsync(Candidate candidate, CancellationToken token)
    {
        try
        {
            if (candidate.ReleaseId is { Length: > 0 } id)
            {
                using var response = await CoverArtProviders.Http.GetAsync(
                    $"https://coverartarchive.org/release/{Uri.EscapeDataString(id)}/front-500", token);
                if (response.IsSuccessStatusCode)
                    return await CoverArtProviders.ReadBytesWithLimitAsync(response.Content, MaxCoverBytes, token);
            }

            var found = await CoverArtProviders.SearchItunesAsync($"{candidate.Artist} {candidate.Title}", token);
            if (found.Count == 0) return null;
            using var itunes = await CoverArtProviders.Http.GetAsync(found[0].FullUrl, token);
            return itunes.IsSuccessStatusCode
                ? await CoverArtProviders.ReadBytesWithLimitAsync(itunes.Content, MaxCoverBytes, token)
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
