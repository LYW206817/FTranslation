using FastTranslation.Core.Speech;
using Xunit;

namespace FastTranslation.Core.Tests.Speech;

public sealed class StandardCaptionReadingTests
{
    [Theory]
    [InlineData("Old topic. Another starts", "Another starts")]
    [InlineData("Are we there?!\" Look", "Look")]
    [InlineData("Here it comes. Wait! It stopped.", "It stopped.")]
    [InlineData("Do you know Dr. Lee? She paid 3.50", "She paid 3.50")]
    [InlineData("The train is here, please stand back", "The train is here, please stand back")]
    [InlineData("The train is here, please stand back now", "The train is here, please stand back now")]
    [InlineData("I picked blue, the or the a red bird", "a red bird")]
    [InlineData("I picked blue, the or the A red bird", "A red bird")]
    [InlineData("We met, an the river", "the river")]
    [InlineData("He described it, the A team won", "He described it, the A team won")]
    [InlineData("I can use, a or A as variables", "I can use, a or A as variables")]
    [InlineData("The B team won, and the A team lost", "The B team won, and the A team lost")]
    [InlineData("On the A train we met", "On the A train we met")]
    [InlineData("A or a may be used", "A or a may be used")]
    [InlineData("A AND a name variables", "A AND a name variables")]
    [InlineData("Old topic. —", "Old topic. —")]
    [InlineData("Old topic. — Next", "— Next")]
    [InlineData("The smartest decision on paper, the s or", "The smartest decision on paper,")]
    [InlineData("We can board today, an e and", "We can board today,")]
    [InlineData("We can board today, the A or", "We can board today, the A or")]
    [InlineData("The letter, the s or the t", "The letter, the s or the t")]
    [InlineData("The group, the team or", "The group, the team or")]
    [InlineData("The letter, the s or?", "The letter, the s or?")]
    [InlineData("The letter, the s or the t won.", "The letter, the s or the t won.")]
    [InlineData("the or the A bright day", "A bright day")]
    [InlineData("a and A name variables", "a and A name variables")]
    [InlineData("a or A may be used", "a or A may be used")]
    [InlineData("the or A bright day", "A bright day")]
    [InlineData("He read the notice, the orning train", "He read the notice, the orning train")]
    [InlineData("He read the notice, the morning train was late", "He read the notice, the morning train was late")]
    [InlineData("We paid 4,500 dollars", "We paid 4,500 dollars")]
    [InlineData("The A team won", "The A team won")]
    [InlineData("Dr. Li paid 3.50 in the U.S. yesterday", "Dr. Li paid 3.50 in the U.S. yesterday")]
    [InlineData("One, two, and three", "One, two, and three")]
    [InlineData("A book or the other one", "A book or the other one")]
    [InlineData("It was the A team", "It was the A team")]
    [InlineData("  Can we go  ", "Can we go")]
    [InlineData("你好。还有一件事", "你好。还有一件事")]
    public void Preview_follows_latest_sentence_without_splicing_interrupted_openings(string draft, string expected)
    {
        Assert.Equal(expected, StandardCaptionReading.Preview(draft));
    }

    [Theory]
    [InlineData(" the or")]
    [InlineData(" an and")]
    [InlineData(" the  or the")]
    [InlineData(" an\u00A0and a")]
    public void Preview_hides_an_interrupted_article_until_the_next_word(string fragment)
    {
        const string lead = "We set the book down";
        var shown = StandardCaptionReading.Preview(lead + "," + fragment, lead);
        Assert.Equal(lead + ",", shown);
        Assert.Equal(shown, StandardCaptionReading.Preview(lead + "," + fragment, shown));
        Assert.Equal("A new chapter", StandardCaptionReading.Preview(lead + "," + fragment + " A new chapter", shown));
        Assert.Equal(lead + ", the orange cover", StandardCaptionReading.Preview(lead + ", the orange cover", shown));
    }

    [Theory]
    [InlineData("In these equations, a or")]
    [InlineData("In these equations, a\u00A0and")]
    [InlineData("Choose the word, The Or")]
    [InlineData("Look again, the orange")]
    [InlineData("Check the order, the or?")]
    [InlineData("Different symbols, the or operator")]
    [InlineData("We saw an old house and")]
    [InlineData("the or")]
    public void Preview_keeps_meaningful_continuations_and_ambiguous_letters(string text) =>
        Assert.Equal(text, StandardCaptionReading.Preview(text));

    [Fact]
    public void Preview_limits_a_paired_comma_to_its_own_draft()
    {
        Assert.Empty(StandardCaptionReading.Preview(" the or", "", true));
        Assert.Equal("the or", StandardCaptionReading.Preview(" the or", "", false));
        Assert.Equal("the or", StandardCaptionReading.Preview("Next question. the or", "", true));
        Assert.Equal("the orange", StandardCaptionReading.Preview(" the orange", "", true));
        Assert.Equal("Look, the or", StandardCaptionReading.Preview("Look, the or", "Look, the"));
    }

    [Fact]
    public void Preview_does_not_retract_a_variable_when_a_conjunction_arrives()
    {
        const string prefix = "In this equation, the x";
        var first = StandardCaptionReading.Preview(prefix);
        var second = StandardCaptionReading.Preview(prefix + " and", first);
        Assert.Equal(prefix, first);
        Assert.Equal(prefix + " and", second);
        Assert.Equal(prefix + " and y", StandardCaptionReading.Preview(prefix + " and y", second));
        Assert.Equal("In this equation,", StandardCaptionReading.Preview(prefix + " and", "In this equation,"));
    }

    [Theory]
    [InlineData("We turned left,", " the or A quiet park", "A quiet park")]
    [InlineData("We turned left,", " the or the A quiet park", "A quiet park")]
    [InlineData("We turned left,", " the  or The quiet park", "The quiet park")]
    [InlineData("We turned left, ", "an and The new town", "The new town")]
    [InlineData("We turned left.", " the or A quiet park", " the or A quiet park")]
    [InlineData("We turned left,", " the or a quiet park", " the or a quiet park")]
    [InlineData("We turned left,", " The A team arrived", " The A team arrived")]
    [InlineData("She selected,", " a book or The Times", " a book or The Times")]
    [InlineData("In algebra,", " a and A represent different variables.", " a and A represent different variables.")]
    [InlineData("In algebra,", " a or A may be used.", " a or A may be used.")]
    [InlineData("In algebra,", " a and the A matrix are independent.", " a and the A matrix are independent.")]
    [InlineData("In headings,", " an and The are ignored.", " an and The are ignored.")]
    [InlineData("In headings,", " a and The can both be ignored.", " a and The can both be ignored.")]
    public void Standard_pair_keeps_the_preview_opening_without_changing_history(
        string first, string second, string expected)
    {
        using var service = new SpeechTranscriptService(new SpeechSessionOptions(16000, Mode: SpeechMode.Standard));
        const string translated = "前一句，";
        var cut = new CaptionStart(first.Length, translated.Length);
        service.SubmitCaption(1, first + second, translated + "后一句。", true, cut);
        var line = Assert.Single(service.Snapshot());
        var movie = line.MovieText();
        Assert.Equal(expected, StandardCaptionReading.PairedSource(line, default, movie));
        var joined = new CaptionText(first + second, line.Target);
        string combined = expected == second ? first + second : first.TrimEnd() + " " + expected;
        Assert.Equal(combined, StandardCaptionReading.PairedSource(line, default, joined));
        Assert.Equal(second, StandardCaptionReading.PairedSource(line, cut, movie));
        Assert.Equal(first + second, line.Source);
        Assert.Equal(first + second, string.Concat(line.HistoryText().Select(pair => pair.Secondary)));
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
