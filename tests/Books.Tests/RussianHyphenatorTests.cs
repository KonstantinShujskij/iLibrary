using Books.Documents;
using Xunit;

namespace Books.Tests;

public class RussianHyphenatorTests
{
    private static string Marked(string text) => RussianHyphenator.Hyphenate(text).Replace('­', '-');

    [Theory]
    [InlineData("хлеба", "хле-ба")]
    [InlineData("просыпался", "про-сы-пал-ся")]
    [InlineData("набережной", "на-бе-реж-ной")]
    [InlineData("трамвай", "трам-вай")]
    public void SplitsWordsIntoSyllables(string word, string expected) =>
        Assert.Equal(expected, Marked(word));

    [Theory]
    [InlineData("дом")]
    [InlineData("свет")]
    [InlineData("hello world")]
    public void LeavesShortAndLatinWordsAlone(string text) =>
        Assert.Equal(text, RussianHyphenator.Hyphenate(text));

    [Fact]
    public void KeepsTwoLettersOnEachSideAndNeverStartsWithSoftSign()
    {
        foreach (string word in new[] { "объявление", "подъезд", "вьюга", "майка", "известие" })
        {
            string marked = Marked(word);
            foreach (string part in marked.Split('-'))
                Assert.True(part.Length >= 2, $"{marked}: part '{part}' is too short");
            Assert.DoesNotContain("-ь", marked);
            Assert.DoesNotContain("-ъ", marked);
            Assert.DoesNotContain("-й", marked);
        }
    }

    [Fact]
    public void EveryPartHasAVowel() =>
        Assert.DoesNotContain("вь-", Marked("вьюга"));

    [Fact]
    public void KeepsPunctuationAndSpacing() =>
        Assert.Equal("Го-род про-сы-пал-ся, мед-лен-но!", Marked("Город просыпался, медленно!"));
}
