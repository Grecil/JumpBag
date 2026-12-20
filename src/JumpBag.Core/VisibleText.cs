using System.Globalization;
using System.Text;

namespace JumpBag.Core;

/// <summary>
/// Text that came from a file someone else wrote, such as a recipe, made safe to print: the characters that clear or
/// move what a terminal shows, reorder it, or print as nothing become visible escapes (\u001b).
/// </summary>
public static class VisibleText
{
    /// <summary>One line of text with everything that hides or moves text escaped, line breaks included. Tabs stay.</summary>
    public static string Line(string text)
    {
        StringBuilder? escaped = null;
        for (var i = 0; i < text.Length;)
        {
            var whole = Rune.TryGetRuneAt(text, i, out var rune);
            var length = whole ? rune.Utf16SequenceLength : 1;
            if (!whole || Hides(rune))
            {
                escaped ??= new StringBuilder(text, 0, i, text.Length + 16);
                var value = whole ? rune.Value : text[i];
                escaped.Append(value > 0xFFFF ? "\\U" : "\\u").Append(value.ToString(value > 0xFFFF ? "x8" : "x4", CultureInfo.InvariantCulture));
            }
            else
            {
                escaped?.Append(text, i, length);
            }

            i += length;
        }

        return escaped?.ToString() ?? text;
    }

    private static bool Hides(Rune rune) => rune.Value switch
    {
        '\t' => false,
        // Letters that print as nothing: the Hangul fillers.
        0x115F or 0x1160 or 0x3164 or 0xFFA0 => true,
        _ => Rune.GetUnicodeCategory(rune) is UnicodeCategory.Control or UnicodeCategory.Format or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator,
    };
}

/// <summary>Writes each string as <see cref="VisibleText.Line"/>: for output that repeats someone else's text.</summary>
public sealed class VisibleWriter(TextWriter inner) : TextWriter(CultureInfo.InvariantCulture)
{
    public override Encoding Encoding => inner.Encoding;

    public override void Write(char value) => inner.Write(VisibleText.Line(value.ToString()));

    public override void Write(string? value) => inner.Write(VisibleText.Line(value ?? ""));

    public override void WriteLine() => inner.WriteLine();

    public override void WriteLine(string? value) => inner.WriteLine(VisibleText.Line(value ?? ""));

    public override void Flush() => inner.Flush();
}
