using System.IO;
using Xunit;

namespace Lumisense.Tests;

public sealed class IssueReportTests
{
    [Fact]
    public void BuildSystemInfo_ListsVersionSystemAndAudioDetails()
    {
        string info = IssueReport.BuildSystemInfo("1.24.0", "Microsoft Windows 10.0.26100", "X64", ".NET 10.0.0", "ru", "Audio: WASAPI");

        Assert.Contains("- Lumisense: 1.24.0", info);
        Assert.Contains("- Windows: Microsoft Windows 10.0.26100 (X64)", info);
        Assert.Contains("- .NET: .NET 10.0.0", info);
        Assert.Contains("- Language: ru", info);
        Assert.EndsWith("Audio: WASAPI", info);
    }

    [Fact]
    public void BuildBody_KeepsTheNewestLogLinesWithinTheLimit()
    {
        string[] log = Enumerable.Range(1, 600).Select(index => $"2026-11-29 10:00:00 INFO Строка журнала номер {index}").ToArray();

        string body = IssueReport.BuildBody("- Lumisense: 1.24.0", log, english: false, 6000);

        Assert.True(body.Length <= 6000);
        Assert.Contains("Строка журнала номер 600", body);
        Assert.DoesNotContain("Строка журнала номер 1" + "\n", body);
        Assert.DoesNotContain("\r", body);
    }

    [Fact]
    public void BuildBody_WorksWithoutAnyLog()
    {
        string body = IssueReport.BuildBody("- Lumisense: 1.24.0", Array.Empty<string>(), english: true, IssueReport.MaxBodyLength);

        Assert.Contains("## What happened", body);
        Assert.Contains("- Lumisense: 1.24.0", body);
    }

    [Fact]
    public void ReadTail_ReturnsTheLastLinesOfAFileThatIsStillOpenForWriting()
    {
        string directory = Path.Combine(Path.GetTempPath(), "LumisenseReportTests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            string path = Path.Combine(directory, "lumisense_test.log");
            using var writer = new StreamWriter(new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.ReadWrite));
            for (int index = 1; index <= 10; index++) writer.WriteLine($"line {index}");
            writer.Flush();

            Assert.Equal(new[] { "line 8", "line 9", "line 10" }, IssueReport.ReadTail(path, 3));
            Assert.Empty(IssueReport.ReadTail(Path.Combine(directory, "missing.log"), 3));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }
}
