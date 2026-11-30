using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace Lumisense;

// Отчёт о проблеме для GitHub Issues: готовый текст обращения (шаблон описания, версия, система, аудиодиагностика, конец журнала),
// который кладётся в буфер обмена. Никакие окна не открываются и ничего не отправляется: пользователь сам вставляет текст в новое
// обращение.
internal static class IssueReport
{
    // Предел длины текста: поле обращения на GitHub принимает до 65536 знаков, остальное остаётся на описание пользователя.
    internal const int MaxBodyLength = 40000;

    private const int MaxLogLineLength = 300;
    private const int MaxLogTailLines = 300;

    // Собирает текст отчёта; читает файлы, поэтому вызывается не из потока интерфейса.
    internal static string Prepare(string audioDiagnostics)
    {
        string systemInfo = BuildSystemInfo(
            UpdateChecker.GetCurrentVersion(),
            RuntimeInformation.OSDescription,
            RuntimeInformation.OSArchitecture.ToString(),
            RuntimeInformation.FrameworkDescription,
            LocalizationService.CurrentLanguage,
            audioDiagnostics);

        IReadOnlyList<string> logFiles = Logger.GetRecentLogFiles(1);
        IReadOnlyList<string> tail = logFiles.Count > 0 ? ReadTail(logFiles[0], MaxLogTailLines) : Array.Empty<string>();
        return BuildBody(systemInfo, tail, LocalizationService.IsEnglish, MaxBodyLength);
    }

    internal static string BuildSystemInfo(string version, string osDescription, string architecture, string runtime, string language, string? audioDiagnostics)
    {
        var builder = new StringBuilder();
        builder.Append("- Lumisense: ").AppendLine(version);
        builder.Append("- Windows: ").Append(osDescription).Append(" (").Append(architecture).AppendLine(")");
        builder.Append("- .NET: ").AppendLine(runtime);
        builder.Append("- Language: ").AppendLine(language);
        if (!string.IsNullOrWhiteSpace(audioDiagnostics))
            builder.AppendLine().AppendLine(audioDiagnostics.Trim());

        return builder.ToString().TrimEnd();
    }

    // Текст обращения: шаблон описания, сведения о плеере и конец журнала. Строки журнала отбрасываются с начала, пока тело не
    // уложится в предел длины, так что в обращении остаётся самое свежее.
    internal static string BuildBody(string systemInfo, IReadOnlyList<string> logLines, bool english, int maxLength)
    {
        List<string> lines = logLines.Select(ShortenLine).ToList();
        int take = lines.Count;
        while (true)
        {
            string body = Compose(systemInfo, lines.TakeLast(take), english);
            if (take == 0 || body.Length <= maxLength) return body;

            take = take > 12 ? take * 3 / 4 : take - 1;
        }
    }

    private static string Compose(string systemInfo, IEnumerable<string> logTail, bool english)
    {
        var builder = new StringBuilder();
        builder.AppendLine(english ? "## What happened" : "## Что произошло");
        builder.AppendLine(english
            ? "<!-- Describe the problem and the steps that lead to it -->"
            : "<!-- Опишите проблему и шаги, которые к ней приводят -->");
        builder.AppendLine();
        builder.AppendLine(english ? "## Expected" : "## Ожидалось");
        builder.AppendLine();
        builder.AppendLine("## Info");
        builder.AppendLine(systemInfo);
        builder.AppendLine();
        builder.AppendLine("## Log");
        builder.AppendLine("```");
        foreach (string line in logTail) builder.AppendLine(line);
        builder.AppendLine("```");
        return builder.ToString().Replace("\r\n", "\n");
    }

    private static string ShortenLine(string line) =>
        line.Length > MaxLogLineLength ? line[..MaxLogLineLength] + "…" : line;

    // Последние строки журнала; файл может дописываться прямо сейчас, поэтому открывается с разрешением записи другим.
    internal static IReadOnlyList<string> ReadTail(string path, int maxLines)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream, Encoding.UTF8);
            var tail = new Queue<string>(maxLines);
            while (reader.ReadLine() is { } line)
            {
                if (tail.Count == maxLines) tail.Dequeue();
                tail.Enqueue(line);
            }

            return tail.ToList();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Array.Empty<string>();
        }
    }
}
