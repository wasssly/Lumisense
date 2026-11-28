using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using Xunit;

namespace Lumisense.Tests;

// Нижние слои и сервисы не должны знать о настройках и окнах: иначе зависимости снова замкнутся в цикл через AppSettings.
public sealed partial class LayeringTests
{
    private static readonly string[] ForbiddenInLowLayers = ["AppSettings", "SettingsManager", "SettingsWindow", "MainWindow", "ISettingsHost"];

    // В Controls имя SettingsWindow остаётся только значением AnimationAreas.SettingsWindow, поэтому сам класс окна там не проверяется.
    private static readonly string[] ForbiddenInControls = ["AppSettings", "SettingsManager", "MainWindow", "ISettingsHost"];

    private static readonly string[] ForbiddenInServices = ["SettingsWindow", "MainWindow", "ISettingsHost"];

    // Сервисы читают AppSettings, но не должны знать об окнах, которые ими пользуются.
    [Theory]
    [InlineData("Lyrics")]
    [InlineData("Integrations")]
    [InlineData("Updates")]
    [InlineData("Infrastructure")]
    public void ServiceFolder_DoesNotReferenceWindows(string folder) => AssertNoReferences(folder, ForbiddenInServices);

    [Theory]
    [InlineData("Audio")]
    [InlineData("Localization")]
    [InlineData("Controls")]
    public void LowLayer_DoesNotReferenceSettingsOrWindows(string folder) =>
        AssertNoReferences(folder, folder == "Controls" ? ForbiddenInControls : ForbiddenInLowLayers);

    private static void AssertNoReferences(string folder, string[] forbidden)
    {
        string root = SourceFolder(folder);
        if (!Directory.Exists(root)) return; // тесты запущены без исходников приложения

        var violations = new List<string>();
        foreach (string path in Directory.EnumerateFiles(root, "*.cs", SearchOption.AllDirectories))
        {
            string code = StringLiteral().Replace(LineComment().Replace(File.ReadAllText(path), ""), "\"\"");
            foreach (string name in forbidden)
            {
                if (Regex.IsMatch(code, $@"\b{name}\b"))
                    violations.Add($"{folder}/{Path.GetFileName(path)}: {name}");
            }
        }

        Assert.True(violations.Count == 0, "Слой зависит от верхнего:\n" + string.Join("\n", violations));
    }

    private static string SourceFolder(string folder, [CallerFilePath] string testFile = "") =>
        Path.GetFullPath(Path.Combine(Path.GetDirectoryName(testFile)!, "..", "Lumisense", folder));

    [GeneratedRegex(@"//[^\r\n]*")]
    private static partial Regex LineComment();

    [GeneratedRegex("\"(?:[^\"\\\\\\r\\n]|\\\\.)*\"")]
    private static partial Regex StringLiteral();
}
