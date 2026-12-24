using FastTranslation.Core.Speech;
using Xunit;

namespace FastTranslation.Core.Tests.Speech;

public sealed class StandardCaptionReadingTests
{
    [Theory]
    [InlineData("Old topic. Another starts", "Old topic.")]
    [InlineData("Are we there?!\" Look", "Are we there?!\"")]
    [InlineData("I picked blue, the or the a red bird", "I picked blue,")]
    [InlineData("I picked blue, the or the A red bird", "I picked blue,")]
    [InlineData("We met, an the river", "We met,")]
    [InlineData("the or the A bright day", "A bright day")]
    [InlineData("the or A bright day", "A bright day")]
    [InlineData("He read the notice, the orning train", "He read the notice,")]
    [InlineData("We paid 4,500 dollars", "We paid 4,500 dollars")]
    [InlineData("The A team won", "The A team won")]
    [InlineData("Dr. Li paid 3.50 in the U.S. yesterday", "Dr. Li paid 3.50 in the U.S. yesterday")]
    [InlineData("One, two, and three", "One, two, and three")]
    [InlineData("A book or the other one", "A book or the other one")]
    [InlineData("It was the A team", "It was the A team")]
    [InlineData("  Can we go  ", "Can we go")]
    [InlineData("你好。还有一件事", "你好。还有一件事")]
    public void Preview_shows_one_english_sentence_without_splicing_drafts(string draft, string expected)
    {
        Assert.Equal(expected, StandardCaptionReading.Preview(draft));
    }

    [Theory]
    [InlineData("Because.", true)]
    [InlineData(" although ", true)]
    [InlineData("BUT.", true)]
    [InlineData("No.", false)]
    [InlineData("Go!", false)]
    [InlineData("Because?", false)]
    [InlineData("And!", false)]
    [InlineData("Because it works.", false)]
    [InlineData("Because. And.", false)]
    public void Complete_answers_are_not_weak_connectors(string word, bool expected)
    {
        Assert.Equal(expected, StandardCaptionReading.IsConnector(word));
    }
}
