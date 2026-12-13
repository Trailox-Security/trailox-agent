using System.Text;

namespace Trailox.Agent.Engines.Postgres;

/// <summary>
/// A statement's shape: its text with every literal replaced by <c>?</c>, so that statements that differ only in their
/// values group together, and no value leaves the customer's network.
/// </summary>
/// <remarks>
/// <list type="bullet">
/// <item>Strings in any quoting (<c>'...'</c>, <c>E'...'</c>, <c>U&amp;'...'</c>, <c>$tag$...$tag$</c>) and numbers (hex,
///   octal and binary ones too) become <c>?</c>; a list of them, as in <c>IN (?, ?, ?)</c>, becomes one <c>?</c>, and so
///   does a list of rows, as in <c>VALUES (?), (?)</c>.</item>
/// <item>🔴 A plain string that holds a backslash has two possible ends: with <c>standard_conforming_strings</c> off the
///   backslash escapes a quote. Where they differ, the shape stops with <c>?</c>: lexing on from either end can read the
///   other reading's value as words.</item>
/// <item>Comments go, and each run of white space becomes one space. Words, quoted identifiers, operators and
///   <c>$1</c> placeholders stay.</item>
/// <item>🔴 It fails closed: a string that never ends (a cut text) ends the shape with <c>?</c>, and so does a <c>$</c>
///   after a number with a name glued to it (PostgreSQL 13 and 14 read a name there, 15 and later reject the text),
///   and a dollar quote whose tag holds U+FFFD, a byte the reader could not decode.</item>
/// <item>A number is read as every version reads it: digits, dots, <c>_</c> and an exponent, and every name character
///   glued to them, are one <c>?</c> (<c>1_000</c>, <c>0x_DEAD</c>, <c>1e1_0</c>). A glued run of ASCII letters stays a
///   word, as 13 and 14 read it (<c>a=1AND b=2</c>), unless it spells a hex number (<c>0xDEAD</c>).</item>
/// <item>🔴 A SETTING'S VALUE IS A VALUE, WORDS TOO. In a statement that starts with <c>SET</c>, <c>ALTER</c> or
///   <c>CREATE</c> (a function's or procedure's own settings), after a <c>SET</c> outside parentheses, what follows
///   the first <c>=</c> or <c>TO</c> outside parentheses, up to the statement's end, is one <c>?</c>: <c>SET
///   app.tenant = acme</c> and <c>ALTER ROLE r SET search_path TO s1, s2</c> keep no value as words; so do the words
///   <c>TIME ZONE</c> right after the <c>SET</c> (or <c>SET SESSION</c>, <c>SET LOCAL</c>), which take a bare word. Whatever spells the name in between (<c>U&amp;"..." UESCAPE '!'</c>) is shaped as usual,
///   so no way of writing a name ends the rule early. A <c>SET</c> with no <c>=</c> or <c>TO</c> after it keeps its
///   words (<c>SET ROLE r</c>, <c>ALTER TABLE t SET SCHEMA s</c>), and so does a statement that starts otherwise
///   (<c>UPDATE t SET a = b</c>, a column). It fails closed on <c>ALTER TABLE</c>: in <c>SET DEFAULT ?, OWNER TO
///   bob</c> the owner is masked.</item>
/// </list>
/// The lexer is the password redactor's, so both read a statement the same way.
/// </remarks>
public static class PgStatementShape
{
    /// <summary>The shape of a statement text; it stops with <c>?</c> at the first point of doubt.</summary>
    public static string Of(string sql) => new Shaper(sql, strict: false, cut: true).Run()!;

    /// <summary>
    /// The shape of a statement text, or null when the text shows that it is not one statement as PostgreSQL read it.
    /// PostgreSQL accepts none of these in a statement: a <c>)</c> with no <c>(</c> open, a <c>$</c> that starts neither a
    /// parameter nor a dollar quote, and, unless the text is <paramref name="cut"/> at its tail, a string, dollar quote,
    /// quoted name or block comment that never ends. A text that starts inside another one's string reads so.
    /// </summary>
    public static string? Read(string sql, bool cut) => new Shaper(sql, strict: true, cut).Run();

    /// <summary>Where a statement is in a <c>SET name = value</c> clause: after its SET (<see cref="Name"/>), or in its value.</summary>
    private enum Setting
    {
        None,
        Name,
        Value,
    }

    /// <summary>One statement text, lexed once into its shape.</summary>
    private sealed class Shaper
    {
        private readonly string _sql;
        private readonly bool _strict;    // a text PostgreSQL would not accept is unread
        private readonly bool _cut;       // the text is cut at its tail: it may end inside a string or a comment
        private readonly StringBuilder _output;
        private bool _unread;
        private bool _space;
        private string? _first;          // the statement's first word, upper-cased; "" when quoted
        private int _depth;              // parentheses
        private Setting _setting;
        private bool _pending;           // the setting's value is not written yet
        private string _trail = "";      // the words after a setting's SET, to find TIME ZONE

        public Shaper(string sql, bool strict, bool cut)
        {
            _sql = sql;
            _strict = strict;
            _cut = cut;
            _output = new StringBuilder(Math.Min(sql.Length, 4096));
        }

        public string? Run()
        {
            var i = 0;
            while (i < _sql.Length)
            {
                int? next = _setting == Setting.Value ? SettingValue(i) : Step(i);
                if (next is not { } end)
                {
                    break;
                }
                i = end;
            }
            return _unread ? null : Rows(_output);
        }

        /// <summary>True, and the text unread, when <paramref name="misread"/> holds for a text read strictly.</summary>
        private bool Unread(bool misread)
        {
            _unread |= _strict && misread;
            return _unread;
        }

        /// <summary>
        /// A token PostgreSQL never sees in a statement as a whole: one the text ends inside (a cut text may), a '$' that
        /// starts nothing, a ')' with no '(' open.
        /// </summary>
        private bool Unread(int i, PgPasswordRedactor.Token token) => Unread(
            (!token.Terminated && !_cut)
            || (token.Kind == PgPasswordRedactor.TokenKind.Other && _sql[i] == '$' && !(i + 1 < _sql.Length && char.IsAsciiDigit(_sql[i + 1])))
            || (token.Kind == PgPasswordRedactor.TokenKind.Other && _sql[i] == ')' && _depth <= 0));

        /// <summary>One token outside a setting's value; null when the shape stops here.</summary>
        private int? Step(int i)
        {
            var sql = _sql;
            var c = sql[i];
            if (c == '$' && i + 1 < sql.Length && char.IsAsciiDigit(sql[i + 1]))
            {
                // A placeholder, not a value.
                var j = i + 1;
                while (j < sql.Length && char.IsAsciiDigit(sql[j]))
                {
                    j++;
                }
                Append(_output, sql.AsSpan(i, j - i), ref _space);
                return j;
            }
            if (char.IsAsciiDigit(c) || (c == '.' && i + 1 < sql.Length && char.IsAsciiDigit(sql[i + 1])))
            {
                Value(_output, ref _space);
                return Glued(i, NumberEnd(sql, i));
            }
            var token = PgPasswordRedactor.Lexer.Next(sql, i);
            if (Unread(i, token))
            {
                return null;
            }
            switch (token.Kind)
            {
                case PgPasswordRedactor.TokenKind.Space:
                case PgPasswordRedactor.TokenKind.Comment:
                    _space = _output.Length > 0;
                    break;
                case PgPasswordRedactor.TokenKind.Literal:
                    Value(_output, ref _space);
                    if (Ambiguous(sql, i, token))
                    {
                        return null;
                    }
                    break;
                default:
                    Append(_output, sql.AsSpan(i, token.End - i), ref _space);
                    Track(i, token);
                    break;
            }
            return token.End;
        }

        /// <summary>
        /// A word or a character kept as it is: the statement's first word, parentheses, the end of a statement, and the
        /// start of a setting's value (<c>SET name =</c>, <c>SET name TO</c>).
        /// </summary>
        private void Track(int i, PgPasswordRedactor.Token token)
        {
            var c = _sql[i];
            if (token.Kind == PgPasswordRedactor.TokenKind.Word)
            {
                // A quoted name ("set", "to") is never a keyword.
                var word = c == '"' ? "" : token.Word!.ToUpperInvariant();
                if (_first == null)
                {
                    _first = word;
                    if (word == "SET")
                    {
                        (_setting, _trail) = (Setting.Name, "");
                    }
                }
                else if (_depth <= 0 && _setting == Setting.Name && (word == "TO" || TimeZone(word)))
                {
                    (_setting, _pending) = (Setting.Value, true);
                }
                else if (_depth <= 0 && _setting == Setting.None && word == "SET" && _first is "ALTER" or "CREATE")
                {
                    (_setting, _trail) = (Setting.Name, "");
                }
                return;
            }
            if (c == '(')
            {
                _depth++;
            }
            else if (c == ')')
            {
                _depth--;
            }
            else if (c == ';' && _depth <= 0)
            {
                EndStatement();
            }
            else if (c == '=' && _depth <= 0 && _setting == Setting.Name)
            {
                (_setting, _pending) = (Setting.Value, true);
            }
        }

        /// <summary>The words <c>TIME ZONE</c> right after a setting's SET, or after its SESSION or LOCAL: they start its value.</summary>
        private bool TimeZone(string word)
        {
            if (_trail.Length < 24)
            {
                _trail = _trail + " " + word;
            }
            return _trail is " TIME ZONE" or " SESSION TIME ZONE" or " LOCAL TIME ZONE";
        }

        /// <summary>
        /// Where a number that ends at <paramref name="end"/> ends with what is glued to it; null when the shape stops at a
        /// '$' after it. 16 reads <c>1_000</c>, <c>0x_DEAD</c> and <c>1e1_0</c> as one number, 13 and 14 as a number and a
        /// name: either way it is one value. A run of ASCII letters glued to a number with no '_' is a word to 13 and 14
        /// (<c>1AND</c>) and an error from 15 on, so it stays a word, unless <c>0x</c> and hex letters make a number of 16.
        /// After a glued name a '$' starts a dollar quote to 16 and goes on with the name to 13 and 14: the shape stops.
        /// </summary>
        private int? Glued(int i, int end)
        {
            var s = _sql;
            var named = s.AsSpan(i, end - i).Contains('_');
            var run = end;
            while (run < s.Length && (char.IsAsciiLetterOrDigit(s[run]) || s[run] == '_' || s[run] > '\u007F'))
            {
                run++;
            }
            if (run > end)
            {
                var glued = s.AsSpan(end, run - end);
                var hex = end - i == 1 && s[i] == '0' && glued[0] is 'x' or 'X' && glued.Length > 1 && !glued[1..].ContainsAnyExcept(HexDigits);
                if (!named && !hex && !glued.ContainsAnyExcept(AsciiLetters))
                {
                    return end;
                }
                end = run;
                named = true;
            }
            return named && end < s.Length && s[end] == '$' ? null : end;
        }

        private void EndStatement() => (_setting, _first, _depth) = (Setting.None, null, 0);

        /// <summary>
        /// One token of a setting's value: the value is one <c>?</c>, written at its first token, and it runs to the
        /// statement's end. A string in it still fails closed. Null when the shape stops here.
        /// </summary>
        private int? SettingValue(int i)
        {
            var c = _sql[i];
            var token = PgPasswordRedactor.Lexer.Next(_sql, i);
            if (Unread(i, token))
            {
                return null;
            }
            switch (token.Kind)
            {
                case PgPasswordRedactor.TokenKind.Space:
                case PgPasswordRedactor.TokenKind.Comment:
                    _space = _output.Length > 0;
                    break;
                case PgPasswordRedactor.TokenKind.Other when c == ';' && _depth <= 0:
                    Append(_output, ";", ref _space);
                    EndStatement();
                    break;
                default:
                    if (_pending)
                    {
                        Value(_output, ref _space);
                        _pending = false;
                    }
                    _space = false;
                    if (token.Kind == PgPasswordRedactor.TokenKind.Literal && Ambiguous(_sql, i, token))
                    {
                        return null;
                    }
                    if (token.Kind == PgPasswordRedactor.TokenKind.Other)
                    {
                        _depth += c == '(' ? 1 : c == ')' ? -1 : 0;
                    }
                    break;
            }
            return token.End;
        }
    }

    /// <summary>
    /// A string that never ends (a cut text); a plain string holding a backslash whose two readings end it at different
    /// quotes: the text after either end can be a value under the other, as in <c>('C:\', 'x')</c>; a dollar quote whose
    /// tag holds U+FFFD, a byte the reader could not decode: two different tags (<c>$é$</c>, <c>$è$</c> in a LATIN1 log)
    /// can read as one, and the string end early.
    /// </summary>
    internal static bool Ambiguous(string sql, int i, PgPasswordRedactor.Token token)
    {
        if (!token.Terminated)
        {
            return true;
        }
        if (sql[i] == '$')
        {
            var close = sql.IndexOf('$', i + 1);
            return close > i && sql.AsSpan(i + 1, close - i - 1).Contains('\uFFFD');
        }
        if (token.Plain && sql.AsSpan(i, token.End - i).Contains('\\'))
        {
            var escaped = PgPasswordRedactor.Lexer.Quoted(sql, i + 1, backslashEscapes: true);
            return !escaped.Terminated || escaped.End != token.End;
        }
        return false;
    }

    private static readonly System.Buffers.SearchValues<char> HexDigits = System.Buffers.SearchValues.Create("0123456789abcdefABCDEF");

    private static readonly System.Buffers.SearchValues<char> AsciiLetters =
        System.Buffers.SearchValues.Create("abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ");

    /// <summary>A list of rows of values, as in <c>VALUES (?), (?)</c>, as one: the row count is no part of the shape.</summary>
    private static string Rows(StringBuilder output) =>
        System.Text.RegularExpressions.Regex.Replace(output.ToString(), @"\(\?\)(?:, ?\(\?\))+", "(?)");

    /// <summary>
    /// The direction of a COPY: "TO" (out of the database) or "FROM", the first of the two unquoted words outside
    /// parentheses; null when neither is there (a cut text).
    /// </summary>
    public static string? CopyDirection(string sql)
    {
        var depth = 0;
        var i = 0;
        while (i < sql.Length)
        {
            var token = PgPasswordRedactor.Lexer.Next(sql, i);
            // TO and FROM are reserved words, so only a quoted name ("from", U&"to") can spell one: it is the table's.
            if (token.Kind == PgPasswordRedactor.TokenKind.Word && depth == 0 && sql[i] != '"'
                && (string.Equals(token.Word, "TO", StringComparison.OrdinalIgnoreCase) || string.Equals(token.Word, "FROM", StringComparison.OrdinalIgnoreCase)))
            {
                return token.Word!.ToUpperInvariant();
            }
            if (token.Kind == PgPasswordRedactor.TokenKind.Other)
            {
                depth += sql[i] == '(' ? 1 : sql[i] == ')' ? -1 : 0;
            }
            if (token.Kind == PgPasswordRedactor.TokenKind.Literal && !token.Terminated)
            {
                return null;
            }
            i = token.End;
        }
        return null;
    }

    /// <summary>A value: <c>?</c>, unless it continues a list of values (<c>?, ?</c>), which stays one <c>?</c>.</summary>
    private static void Value(StringBuilder output, ref bool space)
    {
        var n = output.Length;
        if (n >= 3 && output[n - 1] == ' ' && output[n - 2] == ',' && output[n - 3] == '?')
        {
            output.Length = n - 2;
            space = false;
            return;
        }
        if (n >= 2 && output[n - 1] == ',' && output[n - 2] == '?')
        {
            output.Length = n - 1;
            space = false;
            return;
        }
        Append(output, "?", ref space);
    }

    private static void Append(StringBuilder output, ReadOnlySpan<char> text, ref bool space)
    {
        if (space)
        {
            output.Append(' ');
            space = false;
        }
        output.Append(text);
    }

    private static int NumberEnd(string s, int i)
    {
        var j = i;
        while (j < s.Length && (char.IsAsciiDigit(s[j]) || s[j] == '.' || s[j] == '_'))
        {
            j++;
        }
        if (j < s.Length && s[j] is 'e' or 'E')
        {
            var k = j + 1;
            if (k < s.Length && s[k] is '+' or '-')
            {
                k++;
            }
            if (k < s.Length && char.IsAsciiDigit(s[k]))
            {
                j = k;
                while (j < s.Length && char.IsAsciiDigit(s[j]))
                {
                    j++;
                }
            }
        }
        return j;
    }
}
