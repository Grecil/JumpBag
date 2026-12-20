using JumpBag.Core;

namespace JumpBag.Core.Tests;

/// <summary>Text from a file someone else wrote, printed so that nothing in it can hide or move on the screen.</summary>
public class VisibleTextTests
{
    [Theory]
    [InlineData("a plain line, with tab\tand 'quotes'", "a plain line, with tab\tand 'quotes'")]
    [InlineData("naïve café 日本語 😀", "naïve café 日本語 😀")]
    [InlineData("evil\u001b[2K\rgood", @"evil\u001b[2K\u000dgood")] // erases the line and writes over it
    [InlineData("one\n2. action safe", @"one\u000a2. action safe")] // a line break in an argument isn't a new line
    [InlineData("\u009b31m", @"\u009b31m")] // the one-character form of ESC [
    [InlineData("a\b\b\u007f", @"a\u0008\u0008\u007f")]
    [InlineData("x\u202egnp.exe", @"x\u202egnp.exe")] // right-to-left override
    [InlineData("\u2066x\u2069\u200b\ufeff", @"\u2066x\u2069\u200b\ufeff")]
    [InlineData("a\u2028b\u2029c\u0085", @"a\u2028b\u2029c\u0085")]
    [InlineData("$\u3164=1", @"$\u3164=1")] // the Hangul filler: a letter that prints as nothing
    [InlineData("\U000E0041", @"\U000e0041")] // a tag character, invisible everywhere
    public void EscapesWhatHidesOrMovesText(string text, string expected) => Assert.Equal(expected, VisibleText.Line(text));

    [Fact]
    public void EscapesHalfOfASurrogatePair() => Assert.Equal(@"a\ud800b", VisibleText.Line("a\ud800b"));

    [Fact]
    public void TheWriterPrintsEachLineVisibly()
    {
        var inner = new StringWriter { NewLine = "\n" };
        var writer = new VisibleWriter(inner);
        writer.WriteLine("a\u001b[8mb");
        writer.WriteLine();
        writer.Write("c\nd");

        Assert.Equal("a\\u001b[8mb\n\nc\\u000ad", inner.ToString());
    }
}
