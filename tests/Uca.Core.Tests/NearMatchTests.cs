using Uca.Core;

namespace Uca.Core.Tests;

public class NearMatchTests
{
    static ElementNode B(string name, int id) => new() { Id = id, Role = "button", Name = name };

    [Fact]
    public void ShortenedTypoedAndRewordedLabelsAreFound()
    {
        var pool = new[] { B("Отправить сообщение", 1), B("Прикрепить файл", 2), B("Голосовое сообщение", 3), B("Emoji", 4) };
        Assert.Equal(1, NearMatch.Rank("Отправить", pool)[0].Id);  // a word run of the longer label
        Assert.Equal(1, NearMatch.Rank("Отправть", pool)[0].Id);   // a typo
        Assert.Empty(NearMatch.Rank("Настройки", pool));            // nothing alike: no noise
    }

    [Fact]
    public void ShortWordsNeedACloserMatch()
    {
        var pool = new[] { B("Leave", 1), B("End", 2), B("Saved", 3) };
        Assert.Equal([3], NearMatch.Rank("Save", pool).Select(n => n.Id));
        Assert.Empty(NearMatch.Rank("Send", pool));
    }

    [Fact]
    public void BestFirstAndCapped()
    {
        var pool = Enumerable.Range(0, 12).Select(i => B($"Send {i}", i)).Append(B("Send", 99)).ToList();
        var r = NearMatch.Rank("Send", pool);
        Assert.Equal(NearMatch.Top, r.Count);
        Assert.Equal(99, r[0].Id);
    }

    [Theory]
    [InlineData("^(Новая вкладка|New tab)$", "Новая вкладка")]
    [InlineData("(?i)save.*", "save")]
    public void TheWantedTextOfARegexIsItsFirstLiteral(string regex, string wanted) =>
        Assert.Equal(wanted, NearMatch.Wanted(new Selector { NameRegex = new System.Text.RegularExpressions.Regex(regex) }));
}
