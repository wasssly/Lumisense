using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Xml.Linq;
using Xunit;

namespace Lumisense.Tests;

// Ключи значка в заголовке блока «Дополнительно» перечислены в разметке вручную, и новую настройку легко в них забыть.
public class AdvancedSettingsBadgeTests
{
    [Fact]
    public void ExpanderHeader_ListsNewBadgeKeysOfItsSettings()
    {
        string root = SettingsFolder();
        if (!Directory.Exists(root)) return; // тесты запущены без исходников приложения

        var mismatches = new List<string>();
        foreach (string path in Directory.EnumerateFiles(root, "*Page.xaml"))
        {
            foreach (XElement expander in XDocument.Load(path).Descendants().Where(element => element.Name.LocalName == "Expander"))
            {
                XElement? header = expander.Elements().FirstOrDefault(element => element.Name.LocalName == "Expander.Header");
                string[] listed = header is null ? [] : NewBadgeKeys(header.Descendants());
                string[] inside = NewBadgeKeys(expander.Descendants().Except(header?.Descendants() ?? []));
                if (!listed.SequenceEqual(inside))
                    mismatches.Add($"{Path.GetFileName(path)}: в заголовке [{string.Join(",", listed)}], в блоке [{string.Join(",", inside)}]");
            }
        }

        Assert.True(mismatches.Count == 0, string.Join("\n", mismatches));
    }

    private static string[] NewBadgeKeys(IEnumerable<XElement> elements) =>
        [.. elements.Where(element => element.Name.LocalName == "SettingBadge" && (string?)element.Attribute("Kind") == "New")
            .SelectMany(element => ((string?)element.Attribute("Key") ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries))
            .Distinct()
            .Order(StringComparer.Ordinal)];

    private static string SettingsFolder([CallerFilePath] string testFile = "") =>
        Path.GetFullPath(Path.Combine(Path.GetDirectoryName(testFile)!, "..", "Lumisense", "Settings"));
}
