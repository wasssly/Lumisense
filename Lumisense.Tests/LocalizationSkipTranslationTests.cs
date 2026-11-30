using System.Windows.Controls;
using Xunit;

namespace Lumisense.Tests;

// «R» и «L» по одной — это обратные переводы подписей каналов баланса («П», «Л»): их нельзя применять к буквам названия трека.
public sealed class LocalizationSkipTranslationTests
{
    [Fact]
    public void Apply_DoesNotRewriteLettersOfTheWordRollLayer() => StaThread.Run(() =>
    {
        var panel = new StackPanel();
        foreach (char letter in "Seth Rogen")
            panel.Children.Add(new TextBlock { Text = letter.ToString() });

        var layer = new WordRollLayer();
        layer.Children.Add(panel);

        LocalizationService.Apply(layer);

        Assert.Equal("Seth Rogen", string.Concat(panel.Children.OfType<TextBlock>().Select(block => block.Text)));
    });

    [Fact]
    public void Apply_SkipsTextBlocksMarkedAsDynamicText() => StaThread.Run(() =>
    {
        var title = new TextBlock { Text = "R" };
        LocalizationService.SetSkipTranslation(title, true);

        LocalizationService.Apply(title);

        Assert.Equal("R", title.Text);
    });
}
