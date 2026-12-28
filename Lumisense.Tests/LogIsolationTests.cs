using System.IO;
using Xunit;

namespace Lumisense.Tests;

public sealed class LogIsolationTests
{
    [Fact]
    public void TestRun_UsesSeparateLogDirectory()
    {
        string expected = Path.Combine(AppContext.BaseDirectory, "test-logs");
        Assert.Equal(expected, Logger.LogsDir);
        Logger.Info("Log isolation test");
        Assert.Equal(expected, Path.GetDirectoryName(Assert.Single(Logger.GetRecentLogFiles(1))));
    }
}
