using Xunit;

namespace Lumisense.Tests;

public class KeyboardLayoutTextTests
{
    [Fact]
    public void EnglishKeysTypedInsteadOfRussian_AreConvertedToRussian()
    {
        Assert.Equal("доступность", KeyboardLayoutText.EnglishToRussian("ljcnegyjcnm"));
        Assert.Equal("эквалайзер", KeyboardLayoutText.EnglishToRussian("'rdfkfqpth"));
    }

    [Fact]
    public void RussianKeysTypedInsteadOfEnglish_AreConvertedToEnglish()
    {
        Assert.Equal("discord", KeyboardLayoutText.RussianToEnglish("вшысщкв"));
    }

    [Fact]
    public void UnknownCharactersAreKept()
    {
        Assert.Equal("1 2-3", KeyboardLayoutText.EnglishToRussian("1 2-3"));
    }
}
