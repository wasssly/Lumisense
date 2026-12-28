using System.Text.RegularExpressions;

namespace Lumisense;

// Общая очистка текстов песен из онлайн-источников: метки времени LRC в одном месте для всех источников и отсев служебных строк
// (авторы, композитор, продюсер), которыми NetEase, QQ Music и другие начинают и заканчивают текст.
internal static class LyricsTextHygiene
{
    // [mm:ss], [mm:ss.xx], а также метка со служебным числом, которое дописывают NetEase и др.: [00:00.00-1], [00:12.34,500].
    public static readonly Regex Timestamp = new(
        @"\[(?<minutes>\d{1,3}):(?<seconds>\d{2})(?:[\.:](?<fraction>\d{1,3}))?(?:[-,]-?\d+)?\]",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    // «Автор : Имя» и «作曲 : Имя»: ключ из списка, затем двоеточие. Строки без двоеточия (обычные слова песни) не затрагиваются.
    private static readonly Regex CreditLine = new(
        @"^\s*(?:作词|作詞|作曲|词|詞|曲|编曲|編曲|制作人|製作人|制作|製作|监制|監製|出品|混音|母带|母帶|录音|錄音|和声|和聲|演唱|歌手|原唱|翻唱|吉他|贝斯|鼓|弦乐|发行|OP|SP"
        + @"|lyrics?(?:\s+by)?|words?(?:\s+by)?|music(?:\s+by)?|composer|composed\s+by|lyricist|written\s+by|arrange(?:r|d)?(?:\s+by)?"
        + @"|producer|produced\s+by|mix(?:ed)?\s+by|master(?:ed)?(?:\s+by)?|recorded\s+by|engineer)\s*[:：]",
        RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    // Подписи тех, кто сделал синхронизацию или перевод, без двоеточия: «Synced by 16steyy», «Lyrics timed by …», «Синхронизировано: …».
    // Ключевое слово обязательно в начале строки, чтобы обычные слова песни («made by hand») не задевались.
    private static readonly Regex SyncCreditLine = new(
        @"^\s*(?:(?:lyrics?|lrc|subtitles?|captions?)\s+)?(?:sync(?:ed|hronized|hronised)?|timed|timing|transcribed|translated|subtitled|edited|aligned)\s+(?:and\s+\w+\s+)?by\b"
        + @"|^\s*(?:lrc|subtitles?|captions?|timing)\s+by\b"
        + @"|^\s*(?:синхронизирован\w*|синхронизация|тайминг|субтитры|перевод\s+песни|транскрипция)\s*(?:[:：\-–—]|от\b|by\b)",
        RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    // У NetEase бывают служебные строки в виде JSON: {"t":0,"c":[{"tx":"作曲: "}...]}.
    private static readonly Regex JsonCreditLine = new(@"^\s*\{\s*""t""\s*:", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private const string SectionNames =
        @"intro|outro|verse|pre[\s-]?chorus|post[\s-]?chorus|chorus|hook|refrain|bridge|interlude|instrumental|solo|break|breakdown|drop|skit|spoken|rap|part|coda"
        + @"|couplet|strophe|strofe|estribillo|puente|ritornello|pont"
        + @"|куплет|припев|пре[\s-]?припев|проигрыш|бридж|интро|аутро|вступление|переход|инструментал|соло|концовка|реп|речитатив|строфа|кода";

    private static readonly Regex SectionMarker = new(
        @"^\s*[\[\(【（]\s*(?:(?:final|last|double|extra|guitar|instrumental|финальный|последний)\s+)?(?:" + SectionNames + @")"
        + @"(?:[\s\-–]*(?:\d+[a-z]?|[ivx]+|x\d+))*(?:\s*[:：][^\]\)】）]*)?\s*[\]\)】）]\s*",
        RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    // Без скобок принимаем только целые заголовки, чтобы не обрезать слова в начале строки.
    private static readonly Regex BareSection = new(
        @"^\s*(?:(?:финальный|последний|final|last)\s+)?(?:куплет|(?:пре|пред|пост)?[\s-]?припев|бридж|проигрыш|интро|аутро|вступление|интерлюдия|рефрен"
        + @"|verse|(?:pre|post)?[\s-]?chorus|bridge|intro|outro|refrain|hook|interlude)"
        + @"(?:[\s\-–№]*(?:\d+[a-z]?|[ivx]+|[xх×]\s*\d+))?\s*[:：]?\s*$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    public static string StripSectionMarker(string? text) =>
        string.IsNullOrEmpty(text) ? string.Empty : SectionMarker.Replace(text, string.Empty, 1).Trim();

    internal static string CleanSyncedLine(string text)
    {
        string stripped = StripSectionMarker(text);
        return BareSection.IsMatch(stripped) ? string.Empty : stripped;
    }

    public static bool IsSectionMarker(string? text) =>
        !string.IsNullOrWhiteSpace(text) && StripSectionMarker(text).Length == 0;

    public static bool IsCreditLine(string? text) =>
        !string.IsNullOrWhiteSpace(text) && (CreditLine.IsMatch(text) || SyncCreditLine.IsMatch(text) || JsonCreditLine.IsMatch(text));

    // Обычный текст без меток времени и служебных строк. Пустые строки внутри (разделители куплетов) сохраняются.
    public static string CleanPlain(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return string.Empty;

        var lines = new List<string>();
        foreach (string rawLine in text.Replace("\r\n", "\n").Split('\n'))
        {
            string line = Timestamp.Replace(rawLine, string.Empty).Trim();
            if (IsCreditLine(line)) continue;

            string stripped = StripSectionMarker(line);
            if (line.Length > 0 && stripped.Length == 0) continue;
            lines.Add(stripped);
        }

        return string.Join(Environment.NewLine, lines).Trim();
    }

    // Приписки вместо текста в комментарии тега: ссылки, «скачано с», кодировщик, битрейт, магазины. Решает доля таких строк.
    private static readonly Regex CommentNoise = new(
        @"https?://|www\.|\b[a-z0-9-]+\.(?:com|net|org|ru|ua|by|kz|io|fm|me|ly|su|info)\b|\b(?:vk|t)\.(?:com|me)/"
        + @"|downloaded\s+from|ripped\s+by|rip\s+by|encoded\s+by|converted\s+by|uploaded\s+by|tagged\s+by|compiled\s+by"
        + @"|скачано|скачан[оа]?\s+с|рип\s+от|подписывайся|подпишись|купить\s+на"
        + @"|all\s+rights\s+reserved|copyright|©|\(c\)\s*\d{4}|\b(?:128|192|256|320)\s*kbps\b|\bflac\b|\blossless\b|\b(?:cd|web|vinyl)\s*rip\b"
        + @"|\bitunes\b|\bamazon\b|\bspotify\b|\bbeatport\b|\bbandcamp\b|\bsoundcloud\b|\bdiscogs\b|\bmusicbrainz\b",
        RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    // Похож ли комментарий тега на текст песни: несколько строк (или длинный абзац) из слов, не набор цифр,
    // и не больше трети строк со ссылками и приписками; иначе он показывался бы вместо поиска настоящего текста.
    public static bool IsPlausibleLyricsComment(string? comment)
    {
        string cleaned = CleanPlain(comment);
        if (cleaned.Length == 0) return false;

        string[] lines = cleaned.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        int words = 0, letters = 0, visible = 0, noisyLines = 0;
        foreach (string line in lines)
        {
            if (CommentNoise.IsMatch(line)) noisyLines++;
            foreach (string word in line.Split(' ', StringSplitOptions.RemoveEmptyEntries))
            {
                if (word.Any(char.IsLetter)) words++;
            }

            foreach (char symbol in line)
            {
                if (char.IsWhiteSpace(symbol)) continue;
                visible++;
                if (char.IsLetter(symbol)) letters++;
            }
        }

        bool longEnough = (lines.Length >= 4 && words >= 15) || words >= 40;
        if (!longEnough || visible == 0) return false;
        if (letters * 100 < visible * 60) return false;

        return noisyLines * 100 < lines.Length * 35;
    }

    // У треков без слов NetEase, QQ Music и др. отдают одну строку-заглушку («纯音乐，请欣赏», «暂无歌词», «Instrumental»), а не текст.
    // Маркеры записаны без знаков препинания и пробелов, в нижнем регистре.
    private static readonly string[] InstrumentalMarkers =
    [
        "纯音乐", "純音樂", "轻音乐请欣赏", "輕音樂請欣賞", "暂无歌词", "暫無歌詞", "没有歌词", "沒有歌詞", "无歌词", "無歌詞", "没有填词", "沒有填詞",
        "歌词暂无", "歌詞なし", "歌詞はありません", "インスト", "연주곡", "가사없음", "가사가없습니다",
        "instrumental", "nolyrics", "lyricsnotavailable", "musiconly",
        "инструментал", "безслов", "текстотсутствует", "словнет",
    ];

    // Заглушки короткие: длинный текст со словом «instrumental» где-то внутри заглушкой не считается.
    private const int MaxPlaceholderLength = 48;

    // Строка (или весь текст) — только заглушка «трек без слов», а не слова песни.
    public static bool IsInstrumentalPlaceholder(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;

        string normalized = new string(text.Where(char.IsLetterOrDigit).Select(char.ToLowerInvariant).ToArray());
        if (normalized.Length == 0 || normalized.Length > MaxPlaceholderLength) return false;

        foreach (string marker in InstrumentalMarkers)
        {
            if (normalized.Contains(marker, StringComparison.Ordinal)) return true;
        }

        return false;
    }

    // Есть ли в тексте хоть одна настоящая строка песни. Одни служебные строки (NetEase у треков без текста) или одна заглушка
    // «трек без слов» настоящим текстом не считаются и не должны попадать ни в результаты, ни на экран.
    public static bool HasRealLyrics(string? synced, string? plain)
    {
        if (!string.IsNullOrWhiteSpace(synced))
        {
            foreach (string rawLine in synced.Replace("\r\n", "\n").Split('\n'))
            {
                string line = Timestamp.Replace(rawLine, string.Empty).Trim();
                // Служебные теги вида [ar:Имя] и [offset:0] строками песни не являются.
                if (line.Length > 0 && !IsCreditLine(line) && !IsSectionMarker(line) && !line.StartsWith('[') && !IsInstrumentalPlaceholder(line)) return true;
            }

            return false;
        }

        string cleaned = CleanPlain(plain);
        return cleaned.Length > 0 && !IsInstrumentalPlaceholder(cleaned);
    }
}
