namespace PhSchool.Rules.Grading.ReportCard;

/// <summary>
/// How wide a text prints in the default font of a workbook, Arial or a font with the same widths. It is an
/// estimate on the safe side, so a line that fits here fits on paper.
/// </summary>
internal static class TextWidths
{
    private const int FirstKnown = 32;
    private const double Safety = 1.04;
    private const double BoldIsWider = 1.09;

    /// <summary>Of the characters from the space to the tilde, in thousandths of the font size.</summary>
    private static readonly int[] Widths =
    [
        278, 278, 355, 556, 556, 889, 667, 191, 333, 333, 389, 584, 278, 333, 278, 278,
        556, 556, 556, 556, 556, 556, 556, 556, 556, 556, 278, 278, 584, 584, 584, 556,
        1015, 667, 667, 722, 722, 667, 611, 778, 722, 278, 500, 667, 556, 833, 722, 778,
        667, 778, 722, 667, 611, 722, 667, 944, 667, 667, 611, 278, 278, 278, 469, 556,
        333, 556, 556, 500, 556, 556, 278, 556, 556, 222, 222, 500, 222, 833, 556, 556,
        556, 556, 333, 500, 278, 556, 500, 722, 500, 500, 500, 334, 260, 334, 584,
    ];

    public static double Of(string text, double fontSize, bool bold) =>
        text.Sum(WidthOf) * fontSize / 1000 * Safety * (bold ? BoldIsWider : 1);

    /// <summary>The lines a text takes when it wraps between words, and inside a word that is wider than the cell.</summary>
    public static IReadOnlyList<string> Wrap(string text, double width, double fontSize, bool bold)
    {
        List<string> lines = [];
        foreach (string paragraph in text.Split('\n'))
        {
            string line = "";
            foreach (string word in paragraph.Split(' '))
            {
                string longer = line.Length == 0 ? word : line + " " + word;
                if (Of(longer, fontSize, bold) <= width)
                {
                    line = longer;
                    continue;
                }

                if (line.Length > 0)
                {
                    lines.Add(line);
                }

                line = BreakWord(word, width, fontSize, bold, lines);
            }

            lines.Add(line);
        }

        return lines;
    }

    /// <summary>Adds the full lines of a very long word and returns what is left of it.</summary>
    private static string BreakWord(string word, double width, double fontSize, bool bold, List<string> lines)
    {
        while (Of(word, fontSize, bold) > width && word.Length > 1)
        {
            int length = word.Length - 1;
            while (length > 1 && Of(word[..length], fontSize, bold) > width)
            {
                length--;
            }

            lines.Add(word[..length]);
            word = word[length..];
        }

        return word;
    }

    /// <summary>A letter outside the table, such as Ñ, counts as a wide one. An ideograph fills the whole size.</summary>
    private static int WidthOf(char c)
    {
        int index = c - FirstKnown;
        return index >= 0 && index < Widths.Length ? Widths[index] : c >= '\u1100' ? 1000 : char.IsLower(c) ? 667 : 889;
    }
}
