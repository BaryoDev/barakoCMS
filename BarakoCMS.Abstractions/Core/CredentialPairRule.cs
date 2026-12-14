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
/// Where each value ends is found by reading the text forward from the key once, by these rules:
/// </para>
/// <list type="bullet">
/// <item>A quoted string, in double or single quotes, is one unit. A backslash escapes the next character, a newline
/// included. A string opened by a quote after <c>n</c> backslashes (<c>\"</c> in escaped JSON, <c>\\\"</c> one level
/// deeper) closes only at a quote after the same escaping. A string that is never closed runs to the end of the
/// text.</item>
/// <item>An array or object is one unit, up to its matching bracket or the end of the text. Strings inside it are
/// units, so a bracket in a string does not count.</item>
/// <item>Text glued to the end of a unit (<c>""SECRET</c>) belongs to the value, which goes on as bare text.</item>
/// <item>Bare text runs to a comma, semicolon, ampersand, closing bracket or line end. A quoted string in it is a
/// unit, and so is the mask.</item>
/// <item>A cookie header value (a key holding <c>cookie</c>, unquoted, or quoted with a value that is not a string or
/// array) runs to the end of its line, and a quoted string in it may cross lines. A quoted string or array after a
/// cookie key that is followed by <c>;</c> goes on the same way.</item>
/// <item>A credential key inside a bare or cookie value takes its own value with it, so a value cannot end before
/// the value of a key it holds. A cookie key there makes the rest of the line part of the value.</item>
/// <item>A value that is already the mask, followed by a space, a delimiter or the end, is left alone.</item>
/// </list>
/// <para>
/// Each character is read once, so the scan is linear. Finding the keys is a regular expression, bounded by
/// <see cref="CredentialRedaction"/>'s timeout for each match and for all of them together.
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
    /// <exception cref="RegexMatchTimeoutException">The text made the key rule slow.</exception>
    public string Apply(string text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return text;
        }

        var keys = FindKeys(text);
        return keys.Count == 0 ? text : new Scan(text, keys).Run();
    }

    private List<Key> FindKeys(string text)
    {
        var clock = Stopwatch.StartNew();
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

    private sealed class Scan(string text, List<Key> keys)
    {
        private const string Mask = CredentialRedaction.Mask;

        private readonly string _t = text;
        private readonly List<Key> _keys = keys;
        private int _next;

        public string Run()
        {
            var output = new StringBuilder(_t.Length);
            var copied = 0;
            while (_next < _keys.Count)
            {
                var key = _keys[_next++];
                if (key.End < copied)
                {
                    // Its value starts inside a value already masked.
                    continue;
                }

                var end = ValueEnd(key);
                if (end > key.End)
                {
                    output.Append(_t, copied, key.End - copied).Append(Mask);
                    copied = end;
                }
            }

            return copied == 0 ? _t : output.Append(_t, copied, _t.Length - copied).ToString();
        }

        private int ValueEnd(Key key)
        {
            var start = key.End;
            var line = IsCookieLine(key, start);
            if (IsMaskAt(start))
            {
                var after = start + Mask.Length;
                if (after == _t.Length || (line ? (_t[after] is '\r' or '\n') : EndsGlue(_t[after])))
                {
                    return start;
                }
            }

            if (line)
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

        // In a cookie, ';' separates pairs of the same value: "cookie": "a=1"; sid=x is one value.
        private bool NextPairOfCookie(int q)
        {
            while (q < _t.Length && _t[q] is ' ' or '\t')
            {
                q++;
            }

            return q < _t.Length && _t[q] == ';';
        }

        private bool IsCookieLine(Key key, int start) => key.Cookie && (!key.Quoted || !OpensUnit(start));

        // Bare text, or a cookie line once untilLineEnd. A cookie key met on the way turns bare text into a cookie
        // line; any key's quoted or bracketed value is read as a unit.
        private int Read(int q, bool untilLineEnd)
        {
            while (q < _t.Length)
            {
                if (KeyAt(q) is { } key)
                {
                    untilLineEnd |= key.Cookie;
                    if (OpensUnit(q))
                    {
                        q = UnitEnd(q);
                        continue;
                    }
                }

                if (IsMaskAt(q))
                {
                    q += Mask.Length;
                    continue;
                }

                var run = BackslashRun(q);
                if (q + run < _t.Length && _t[q + run] is '"' or '\'')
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

        // The key whose value starts at q. Keys whose value starts earlier were inside a unit and are passed.
        private Key? KeyAt(int q)
        {
            while (_next < _keys.Count && _keys[_next].End < q)
            {
                _next++;
            }

            return _next < _keys.Count && _keys[_next].End == q ? _keys[_next++] : null;
        }

        private bool OpensUnit(int q)
        {
            if (q >= _t.Length)
            {
                return false;
            }

            if (_t[q] is '[' or '{')
            {
                return true;
            }

            var run = BackslashRun(q);
            return q + run < _t.Length && _t[q + run] is '"' or '\'';
        }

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
        // string when the run before it, taken modulo 2(opening + 1), equals opening.
        private int StringEnd(int q, char quote, int opening)
        {
            var modulus = 2L * (opening + 1);
            while (q < _t.Length)
            {
                var run = BackslashRun(q);
                if (q + run < _t.Length && _t[q + run] == quote)
                {
                    if (run % modulus == opening)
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
                var run = BackslashRun(q);
                if (q + run < _t.Length && _t[q + run] is '"' or '\'')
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

        private bool IsMaskAt(int q) =>
            q + Mask.Length <= _t.Length && string.CompareOrdinal(_t, q, Mask, 0, Mask.Length) == 0;

        private static bool IsDelimiter(char c) => c is ',' or ';' or '&' or '}' or ']' or '\r' or '\n';

        // After a unit, one of these ends the value; anything else is glued to the unit.
        private static bool EndsGlue(char c) => char.IsWhiteSpace(c) || IsDelimiter(c) || c == ')';
    }
}
