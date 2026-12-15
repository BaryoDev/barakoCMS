using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;

namespace barakoCMS.Core;

/// <summary>
/// Masks the value after a key named like a credential. Made by <see cref="CredentialRedaction.PairRuleFor"/>.
/// </summary>
/// <remarks>
/// <para>
/// A regular expression finds the keys: the name, plainly or JSON-escaped quoted or not, then <c>:</c> or <c>=</c>.
/// Every key's value is then read forward from that key on its own, whatever another key's value took in, so no
/// key is ever passed over. Values that overlap or touch are masked as one. The rules for where a value ends:
/// </para>
/// <list type="bullet">
/// <item>A double-quoted string is one unit. A backslash escapes the next character, a newline included. A string
/// opened by a quote after <c>n</c> backslashes (<c>\"</c> in escaped JSON, <c>\\\"</c> one level deeper) closes only
/// at a quote after the same escaping.</item>
/// <item>A single-quoted string is one unit too. JSON does not escape a single quote, so its level cannot be told:
/// it closes only once both a quote after the same escaping and a quote with no backslash before it have been seen,
/// whichever comes later.</item>
/// <item>A string that is never closed runs to the end of the text.</item>
/// <item>An array or object is one unit, up to its matching bracket or the end of the text. Strings inside it are
/// units, so a bracket in a string does not count.</item>
/// <item>Text glued to the end of a unit (<c>""SECRET</c>) belongs to the value, which goes on as bare text.</item>
/// <item>Bare text runs to a comma, semicolon, ampersand, closing bracket or line end. A quoted string in it is a
/// unit, and so is the mask.</item>
/// <item>A cookie header value (a key holding <c>cookie</c>, unquoted, or quoted with a value that is not a string or
/// array) runs to the end of its line, and a quoted string in it may cross lines. A quoted string or array after a
/// cookie key that is followed by <c>;</c> goes on the same way.</item>
/// </list>
/// <para>
/// The mask reads as a unit, so a value that is only the mask is replaced by itself. Finding the keys and reading
/// the values share <see cref="CredentialRedaction"/>'s timeout: text that takes longer throws, and the callers
/// return the mask alone.
/// </para>
/// </remarks>
public sealed class CredentialPairRule
{
    private readonly Regex _keys;
    private readonly TimeSpan _budget;

    internal CredentialPairRule(Regex keys, TimeSpan budget)
    {
        _keys = keys;
        _budget = budget;
    }

    /// <summary>True when <paramref name="text"/> holds a key this rule masks the value of.</summary>
    /// <exception cref="RegexMatchTimeoutException">The text made the key rule slow.</exception>
    public bool HasKey(string text) => _keys.IsMatch(text);

    /// <summary>Masks the value after every key this rule knows.</summary>
    /// <exception cref="RegexMatchTimeoutException">The text made the rule slow.</exception>
    public string Apply(string text) =>
        string.IsNullOrEmpty(text) ? text : MaskRanges(text, Ranges(text));

    /// <summary>Where each value after a key starts and ends, unsorted and possibly overlapping.</summary>
    internal List<(int Start, int End)> Ranges(string text)
    {
        var clock = Stopwatch.StartNew();
        var keys = FindKeys(text, clock);
        var ranges = new List<(int Start, int End)>(keys.Count);
        var reader = new Reader(text, clock, _budget);
        foreach (var key in keys)
        {
            var end = reader.ValueEnd(key);
            if (end > key.End)
            {
                ranges.Add((key.End, end));
            }
        }

        return ranges;
    }

    /// <summary>Replaces each run of overlapping or touching ranges with one mask.</summary>
    internal static string MaskRanges(string text, List<(int Start, int End)> ranges)
    {
        if (ranges.Count == 0)
        {
            return text;
        }

        ranges.Sort((a, b) => a.Start.CompareTo(b.Start));
        var output = new StringBuilder(text.Length);
        var copied = 0;
        var i = 0;
        while (i < ranges.Count)
        {
            var (start, end) = ranges[i++];
            while (i < ranges.Count && ranges[i].Start <= end)
            {
                end = Math.Max(end, ranges[i++].End);
            }

            output.Append(text, copied, start - copied).Append(CredentialRedaction.Mask);
            copied = end;
        }

        return output.Append(text, copied, text.Length - copied).ToString();
    }

    private List<Key> FindKeys(string text, Stopwatch clock)
    {
        var keys = new List<Key>();
        for (var m = _keys.Match(text); m.Success; m = m.NextMatch())
        {
            if (clock.Elapsed > _budget)
            {
                // No text in the exception: whatever logs it must not log what it was redacting.
                throw new RegexMatchTimeoutException();
            }

            var quoted = text[m.Index] is '"' or '\'' or '\\';
            var cookie = m.Value.Contains("cookie", StringComparison.OrdinalIgnoreCase);
            keys.Add(new Key(m.Index + m.Length, quoted, cookie));
        }

        return keys;
    }

    // End is where the key's value starts.
    private readonly record struct Key(int End, bool Quoted, bool Cookie);

    // Every method reads from the position it is given and the text alone, so a value's end does not depend on any
    // other key.
    private sealed class Reader(string text, Stopwatch clock, TimeSpan budget)
    {
        private const string Mask = CredentialRedaction.Mask;

        private readonly string _t = text;
        private int _steps;

        public int ValueEnd(Key key)
        {
            var start = key.End;
            if (IsCookieLine(key, start))
            {
                return Read(start, untilLineEnd: true);
            }

            if (OpensUnit(start))
            {
                var q = UnitEnd(start);
                if (key.Cookie && NextPairOfCookie(q))
                {
                    return Read(q, untilLineEnd: true);
                }

                return q >= _t.Length || EndsGlue(_t[q]) ? q : Read(q, untilLineEnd: false);
            }

            return Read(start, untilLineEnd: false);
        }

        private bool IsCookieLine(Key key, int start) => key.Cookie && (!key.Quoted || !OpensUnit(start));

        // In a cookie, ';' separates pairs of the same value: "cookie": "a=1"; sid=x is one value.
        private bool NextPairOfCookie(int q)
        {
            while (q < _t.Length && _t[q] is ' ' or '\t')
            {
                q++;
            }

            return q < _t.Length && _t[q] == ';';
        }

        // Bare text, or a cookie line when untilLineEnd. Quoted strings and the mask are units in both.
        private int Read(int q, bool untilLineEnd)
        {
            while (q < _t.Length)
            {
                Tick();
                if (IsMaskAt(q))
                {
                    q += Mask.Length;
                    continue;
                }

                var run = BackslashRun(q);
                if (IsQuoteAt(q + run))
                {
                    q = StringEnd(q + run + 1, _t[q + run], run);
                    continue;
                }

                if (run > 0)
                {
                    q += run;
                    continue;
                }

                if (untilLineEnd ? (_t[q] is '\r' or '\n') : IsDelimiter(_t[q]))
                {
                    return q;
                }

                q++;
            }

            return _t.Length;
        }

        private bool OpensUnit(int q) =>
            q < _t.Length && (_t[q] is '[' or '{' || IsQuoteAt(q + BackslashRun(q)));

        private int UnitEnd(int q)
        {
            if (_t[q] is '[' or '{')
            {
                return BracketEnd(q);
            }

            var run = BackslashRun(q);
            return StringEnd(q + run + 1, _t[q + run], run);
        }

        // From just after an opening quote that followed `opening` backslashes. Unescaping a level turns a run of
        // backslashes into half as many, and an odd one also escapes the quote after it, so a quote closes this
        // string when the run before it, taken modulo 2(opening + 1), equals opening. JSON does not escape a single
        // quote, so its level cannot be told from the text: a single-quoted string also needs a quote with no
        // backslash before it, and closes where both have been seen, which is the later of the two.
        private int StringEnd(int q, char quote, int opening)
        {
            var modulus = 2L * (opening + 1);
            var leveled = false;
            var unescaped = quote != '\'';
            while (q < _t.Length)
            {
                Tick();
                var run = BackslashRun(q);
                if (q + run < _t.Length && _t[q + run] == quote)
                {
                    leveled |= run % modulus == opening;
                    unescaped |= run == 0;
                    if (leveled && unescaped)
                    {
                        return q + run + 1;
                    }

                    q += run + 1;
                    continue;
                }

                q += Math.Max(run, 1);
            }

            return _t.Length;
        }

        private int BracketEnd(int q)
        {
            var depth = 0;
            while (q < _t.Length)
            {
                Tick();
                var run = BackslashRun(q);
                if (IsQuoteAt(q + run))
                {
                    q = StringEnd(q + run + 1, _t[q + run], run);
                    continue;
                }

                if (run > 0)
                {
                    q += run;
                    continue;
                }

                if (_t[q] is '[' or '{')
                {
                    depth++;
                }
                else if (_t[q] is ']' or '}' && --depth == 0)
                {
                    return q + 1;
                }

                q++;
            }

            return _t.Length;
        }

        private int BackslashRun(int q)
        {
            var run = 0;
            while (q + run < _t.Length && _t[q + run] == '\\')
            {
                run++;
            }

            return run;
        }

        private void Tick()
        {
            if ((++_steps & 0xFFF) == 0 && clock.Elapsed > budget)
            {
                throw new RegexMatchTimeoutException();
            }
        }

        private bool IsQuoteAt(int q) => q < _t.Length && _t[q] is '"' or '\'';

        private bool IsMaskAt(int q) =>
            q + Mask.Length <= _t.Length && string.CompareOrdinal(_t, q, Mask, 0, Mask.Length) == 0;

        private static bool IsDelimiter(char c) => c is ',' or ';' or '&' or '}' or ']' or '\r' or '\n';

        // After a unit, one of these ends the value; anything else is glued to the unit.
        private static bool EndsGlue(char c) => char.IsWhiteSpace(c) || IsDelimiter(c) || c == ')';
    }
}
