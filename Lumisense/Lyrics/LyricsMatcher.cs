using System.Text.RegularExpressions;

namespace Lumisense;

// Сопоставление найденных онлайн-текстов с текущим треком. Раньше автоподбор требовал полного совпадения названия и
// исполнителя после удаления знаков, поэтому «Song (feat. X) - Remastered 2011» не находил «Song», а «A & B» не находил «A».
// Теперь названия очищаются от пометок версии и гостей, исполнители сравниваются по пересечению, а длительность
// отсекает другие версии трека. Совпадение по-прежнему обязано быть уверенным: сомнительное оставляем на ручной выбор.
public static class LyricsMatcher
{
    private const double MaxDurationDifferenceSeconds = 8;

    private const string VersionWords =
        "feat|ft|featuring|with|live|remaster|remastered|remix|version|edit|mix|acoustic|deluxe|bonus|mono|stereo|explicit|radio|single|album|original|demo|ost|soundtrack";

    private static readonly Regex BracketedNoise = new(
        @"\s*[\(\[\{（【][^\)\]\}）】]*\b(?:" + VersionWords + @")\b[^\)\]\}）】]*[\)\]\}）】]",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex DashSuffixNoise = new(
        @"\s+[-–—]\s+[^-–—]*\b(?:remaster|remastered|live|version|edit|mix|remix|mono|stereo|single|radio|acoustic|deluxe)\b.*$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex TrailingFeaturing = new(
        @"\s+(?:feat|ft|featuring)\.?\s+.*$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex ArtistSplitter = new(
        @"\s*(?:;|,|/|\s+feat\.?\s+|\s+ft\.?\s+|\s+featuring\s+)\s*",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex ArtistPrefixedTitle = new(
        @"^(.+?)\s+-\s+(.+)$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    // Все виды тире (— – ‒ ― −) приводятся к обычному дефису с пробелами вокруг, как в большинстве баз текстов.
    public static string NormalizeDashes(string? value)
    {
        if (string.IsNullOrEmpty(value)) return string.Empty;
        return Regex.Replace(value, @"\s*[\u2012\u2013\u2014\u2015\u2212]\s*", " - ").Trim();
    }

    // Сравнительный ключ: только буквы и цифры в нижнем регистре; работает и для кириллицы, и для иероглифов.
    public static string NormalizeKey(string? value)
    {
        if (string.IsNullOrEmpty(value)) return string.Empty;
        return new string(value.Where(char.IsLetterOrDigit).Select(char.ToLowerInvariant).ToArray());
    }

    // Название без пометок вроде «(feat. X)», «(Remastered 2011)», «- Live», «- Radio Edit». Если после очистки ничего
    // не осталось, возвращается исходное название.
    public static string CleanTitle(string? title)
    {
        string source = title?.Trim() ?? string.Empty;
        if (source.Length == 0) return source;

        string cleaned = BracketedNoise.Replace(source, string.Empty);
        cleaned = DashSuffixNoise.Replace(cleaned, string.Empty);
        cleaned = TrailingFeaturing.Replace(cleaned, string.Empty).Trim();
        return cleaned.Length == 0 ? source : cleaned;
    }

    // Исполнители из тега: разделители «;», «,», «/», «feat.». «&» не режем: «Simon & Garfunkel» — один исполнитель.
    public static IReadOnlyList<string> SplitArtists(string? artist)
    {
        if (string.IsNullOrWhiteSpace(artist) || artist.Trim() == "—") return Array.Empty<string>();
        return ArtistSplitter.Split(artist)
            .Select(part => part.Trim())
            .Where(part => part.Length > 0)
            .ToList();
    }

    public static string FirstArtist(string? artist) => SplitArtists(artist).FirstOrDefault() ?? string.Empty;

    // Варианты запроса от самого точного к самому мягкому, без повторов. Каждый вариант — пара (название, исполнитель).
    public static IReadOnlyList<(string Title, string Artist)> BuildQueryVariants(string? title, string? artist)
    {
        string rawTitle = title?.Trim() ?? string.Empty;
        string rawArtist = artist?.Trim() ?? string.Empty;
        if (rawArtist == "—") rawArtist = string.Empty;

        string cleanTitle = CleanTitle(rawTitle);
        string firstArtist = FirstArtist(rawArtist);

        var variants = new List<(string, string)>
        {
            (rawTitle, rawArtist),
            (cleanTitle, rawArtist),
            (cleanTitle, firstArtist),
        };

        // Источники плохо ищут по длинному и среднему тире, поэтому следующий вариант — то же название с обычным дефисом
        // (на сравнение результатов тире не влияет: NormalizeKey оставляет буквы и цифры).
        string hyphenTitle = NormalizeDashes(cleanTitle);
        variants.Add((hyphenTitle, firstArtist));

        // Название вида «Исполнитель — Песня» (так часто выглядят теги, взятые из имени файла): ищем по части после тире.
        Match prefixed = ArtistPrefixedTitle.Match(hyphenTitle);
        if (prefixed.Success && firstArtist.Length > 0
            && ArtistsOverlap(ArtistKeys(prefixed.Groups[1].Value), ArtistKeys(firstArtist)))
            variants.Add((prefixed.Groups[2].Value.Trim(), firstArtist));

        variants.Add((hyphenTitle, string.Empty));
        variants.Add((cleanTitle, string.Empty));

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var result = new List<(string Title, string Artist)>();
        foreach ((string variantTitle, string variantArtist) in variants)
        {
            if (string.IsNullOrWhiteSpace(variantTitle)) continue;
            if (seen.Add(variantTitle + "\u0001" + variantArtist)) result.Add((variantTitle, variantArtist));
        }

        return result;
    }

    // Лучший уверенный кандидат или null.
    public static OnlineLyricsResult? FindBest(
        IReadOnlyList<OnlineLyricsResult> results,
        string? title,
        string? artist,
        double durationSeconds) =>
        RankMatches(results, title, artist, durationSeconds).FirstOrDefault();

    // Все уверенные кандидаты от лучшего к худшему (при равенстве сохраняется исходный порядок: LRCLIB раньше
    // дополнительных источников). Название (после очистки) должно совпасть; исполнитель — пересечься, если он известен;
    // длительность, если известна с обеих сторон, не должна отличаться больше чем на 8 секунд.
    public static IReadOnlyList<OnlineLyricsResult> RankMatches(
        IReadOnlyList<OnlineLyricsResult> results,
        string? title,
        string? artist,
        double durationSeconds)
    {
        string wantedTitle = NormalizeKey(CleanTitle(title));
        if (wantedTitle.Length == 0) return Array.Empty<OnlineLyricsResult>();

        string rawTitleKey = NormalizeKey(title);
        HashSet<string> wantedArtists = ArtistKeys(artist);

        var scored = new List<(OnlineLyricsResult Result, double Score)>();
        foreach (OnlineLyricsResult result in results)
        {
            if (!result.HasLyrics) continue;

            // Сначала «тот ли это трек» (null — нет), затем качество самого текста: так формат синхронизации не может
            // перевесить чужой трек, а новый формат (например, пословный) добавляется только в ScoreTextQuality.
            double? match = ScoreTrackMatch(result, wantedTitle, rawTitleKey, wantedArtists, durationSeconds);
            if (match is null) continue;

            scored.Add((result, match.Value + ScoreTextQuality(result) + ScoreSourcePreference(result)));
        }

        ApplyTimingConsensus(scored);

        // OrderByDescending стабилен: равные по оценке остаются в исходном порядке.
        return scored.OrderByDescending(item => item.Score).Select(item => item.Result).ToList();
    }

    // Насколько результат относится к нужному треку: название, исполнитель, длительность и версия. null — не подходит.
    private static double? ScoreTrackMatch(
        OnlineLyricsResult result, string wantedTitle, string rawTitleKey, HashSet<string> wantedArtists, double durationSeconds)
    {
        if (NormalizeKey(CleanTitle(result.TrackName)) != wantedTitle) return null;
        if (wantedArtists.Count > 0 && !ArtistsOverlap(wantedArtists, ArtistKeys(result.ArtistName))) return null;

        double score = 0;
        if (durationSeconds > 0 && result.Duration > 0)
        {
            double difference = Math.Abs(durationSeconds - result.Duration);
            if (difference > MaxDurationDifferenceSeconds) return null;
            // Чем ближе длительность, тем выше: версия, которая короче или длиннее трека на пару секунд, даёт сдвиг строк.
            score += Math.Max(0.5, 2.5 - difference * 0.5);
        }

        // Строки текста заканчиваются заметно позже трека: это версия другой длины (ремикс, замедленная).
        if (result.HasSyncedLyrics && durationSeconds > 0 && LastTimestampSeconds(result.SyncedLyrics) > durationSeconds + 3) score -= 1.5;

        // Синхронный текст версии, которая длиннее или короче трека больше чем на ~3 с, чаще всего сдвинут (другое вступление, обрезанный конец).
        if (result.HasSyncedLyrics && durationSeconds > 0 && result.Duration > 0)
        {
            double gap = Math.Abs(durationSeconds - result.Duration);
            // Версия, длина которой отличается больше чем на секунду, часто имеет другое вступление: штраф растёт с разницей, а точная длина
            // (до секунды) получает небольшую надбавку.
            if (gap <= 1) score += 0.6;
            else score -= Math.Min(2.0, (gap - 1) * 0.5);
        }

        if (NormalizeKey(result.TrackName) == rawTitleKey) score += 1;
        return score;
    }

    // Правильные синхронные тексты сходятся по времени первой строки, версия с другим вступлением выбивается. Берётся единственная
    // самая большая группа (от двух) в пределах ConsensusTolerance; остальным оценка снижается. Медиана ошибалась при двух лагерях.
    private static void ApplyTimingConsensus(List<(OnlineLyricsResult Result, double Score)> scored)
    {
        var firstLines = new List<(int Index, double Time)>();
        for (int i = 0; i < scored.Count; i++)
        {
            if (!scored[i].Result.HasSyncedLyrics) continue;

            double time = FirstTimestampSeconds(scored[i].Result.SyncedLyrics);
            if (time > 0) firstLines.Add((i, time));
        }

        if (firstLines.Count < 2) return;

        // Для каждого варианта — кто с ним сходится по времени; лучшая группа — с наибольшим числом сошедшихся.
        List<int> best = [];
        bool tie = false;
        foreach (var (_, centre) in firstLines)
        {
            List<int> group = [.. firstLines.Where(item => Math.Abs(item.Time - centre) <= ConsensusToleranceSeconds).Select(item => item.Index)];
            if (group.Count > best.Count)
            {
                best = group;
                tie = false;
            }
            else if (group.Count == best.Count && !group.SequenceEqual(best)) tie = true;
        }

        if (best.Count < 2 || tie) return;

        foreach (var (index, _) in firstLines)
        {
            if (!best.Contains(index)) scored[index] = (scored[index].Result, scored[index].Score - ConsensusPenalty);
        }
    }

    private const double ConsensusToleranceSeconds = 0.6, ConsensusPenalty = 1.5;

    private static readonly System.Text.RegularExpressions.Regex FractionTimestampPattern =
        new(@"\[(\d{1,3}):(\d{2})(?:[.:](\d{1,3}))?\]", System.Text.RegularExpressions.RegexOptions.Compiled);

    // Время самой ранней строки синхронного текста в секундах, с долями (0, если меток нет).
    private static double FirstTimestampSeconds(string? synced)
    {
        if (string.IsNullOrEmpty(synced)) return 0;

        double first = double.MaxValue;
        foreach (System.Text.RegularExpressions.Match match in FractionTimestampPattern.Matches(synced))
        {
            double seconds = int.Parse(match.Groups[1].Value) * 60 + int.Parse(match.Groups[2].Value);
            string fraction = match.Groups[3].Value;
            if (fraction.Length > 0) seconds += int.Parse(fraction) / Math.Pow(10, fraction.Length);
            if (seconds < first) first = seconds;
        }

        return first == double.MaxValue ? 0 : first;
    }

    // Насколько хорош сам текст: синхронный выше простого. Пословная синхронизация станет здесь отдельной ступенью выше построчной.
    private static double ScoreTextQuality(OnlineLyricsResult result) => result.HasSyncedLyrics ? 2 : 0;

    // Небольшое предпочтение LRCLIB при равных остальных оценках.
    private static double ScoreSourcePreference(OnlineLyricsResult result) => result.Source == "LRCLIB" ? 0.25 : 0;

    private static readonly System.Text.RegularExpressions.Regex TimestampPattern =
        new(@"\[(\d{1,3}):(\d{2})(?:[.:]\d{1,3})?\]", System.Text.RegularExpressions.RegexOptions.Compiled);

    // Время последней строки синхронного текста в секундах (0, если меток нет).
    private static double LastTimestampSeconds(string? synced)
    {
        if (string.IsNullOrEmpty(synced)) return 0;

        double last = 0;
        foreach (System.Text.RegularExpressions.Match match in TimestampPattern.Matches(synced))
        {
            double seconds = int.Parse(match.Groups[1].Value) * 60 + int.Parse(match.Groups[2].Value);
            if (seconds > last) last = seconds;
        }

        return last;
    }

    private static HashSet<string> ArtistKeys(string? artist)
    {
        var keys = new HashSet<string>();
        string full = NormalizeKey(artist);
        if (full.Length > 0) keys.Add(full);

        foreach (string part in SplitArtists(artist))
        {
            string key = NormalizeKey(part);
            if (key.Length > 0) keys.Add(key);

            // Внутри одного поля «A & B» исполнители считаются отдельно, чтобы «A» находил «A & B» и наоборот.
            foreach (string sub in part.Split('&', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                string subKey = NormalizeKey(sub);
                if (subKey.Length > 0) keys.Add(subKey);
            }
        }

        return keys;
    }

    private static bool ArtistsOverlap(HashSet<string> wanted, HashSet<string> candidate)
    {
        foreach (string left in wanted)
        {
            foreach (string right in candidate)
            {
                if (left == right) return true;
                // Вложение допускаем только для достаточно длинных ключей, чтобы «Ed» не совпадал с «Edguy».
                if (left.Length >= 4 && right.Length >= 4 && (left.Contains(right) || right.Contains(left))) return true;
            }
        }

        return false;
    }
}
