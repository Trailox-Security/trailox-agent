namespace Trailox.Agent.Engines.Databricks;

/// <summary>
/// What the agent sends of a notebook or job command's text (agent 1.28.0, the <c>cluster_audit</c> stream): the shape of
/// the cell, never its values. The text is masked (<see cref="DbxSecretMask"/>), each backslash escape, every backquoted
/// name, string and comment becomes <c>?</c> in one left-to-right pass, and every number becomes <c>?</c>. A shell cell
/// sends no text at all.
/// </summary>
/// <remarks>
/// 🔴 CHECKED BY A VECTORS FILE: tests/Trailox.Agent.Tests/Fixtures/databricks-command-kept-vectors.json holds each cell
///    (language, text) and the text the agent must send. Change a rule and its vectors together.
///
/// ⚠ WHY BOTH. The mask finds a secret by its name or its shape, so a password passed by position (<c>("admin", "pw")</c>,
///   a Scala Map, a header dict) is not one to it. Removing every quoted value finds those, and the mask still finds what
///   no quotes hold (<c>SET ...secret.key=value</c>).
///
/// ⚠ A SHELL'S ARGUMENTS ARE NOT QUOTED (<c>curl -u user:pw</c>, <c>mysql -ppw</c>, <c>export DB_PASS=pw</c>), so no rule
///   that keeps the text can remove them. A cell in a shell language, with a line that starts with <c>!</c> or a magic
///   not in <see cref="KeptMagics"/> (<c>%sh</c>, <c>%pip</c>, <c>%env</c>, <c>%fs</c>, ...), with a kept magic that
///   carries a shell or a value, or (outside Scala, R and SQL) with an IPython escape left in its shape (<c>x = !cmd</c>,
///   <c>x = %sx cmd</c>), sends nothing.
///
/// ⚠ RUNNING THE RULE TWICE CHANGES NOTHING: after one pass no escape, quote, comment or digit is left, so the shape of a
///   shape is itself.
/// </remarks>
public static class DbxKeptText
{
    /// <summary>The command languages whose cells send no text, lower case.</summary>
    /// <remarks>
    /// ⚠ MEASURED (Databricks Runtime 18 LTS): a %sh cell is logged under the notebook's language (python) with its %sh
    ///   line kept, so <see cref="MagicPattern"/> is what catches it; a %scala cell is logged as <c>scala</c> with its
    ///   magic line removed; a markdown cell logs no command. No shell language was seen: this list guards a runtime
    ///   that logs one.
    /// </remarks>
    public static readonly string[] ShellLanguages = { "shell", "sh", "bash" };

    /// <summary>
    /// The start of a line as IPython reads one, then its indent: after a \n (^ with (?m)), or after any other character
    /// Python's str.splitlines ends a line at (\r, \v, \f, \x1c-\x1e, \x85, U+2028, U+2029).
    /// </summary>
    /// <remarks>
    /// ⚠ EACH LINE END NAMED: ^ starts a line after \n alone in some regex engines and after more in others; IPython splits
    ///   a cell at all of these, so a <c>!</c> after a form feed runs a shell. The two Unicode ends are the characters
    ///   themselves, the one spelling every engine reads alike.
    /// ⚠ [ \t]*, NOT \s* NOR [ \t\f]*: the indent must hold no character that also starts a line, or a cell of 200 KB of
    ///   them is rescanned from each one. An indent with a form feed in it starts again at the form feed.
    /// </remarks>
    public const string LineStartPattern = @"(?:^|[\r\x0B\f\x1C-\x1E\x85" + "\u2028\u2029" + @"])[ \t]*";

    /// <summary>A line that starts with an IPython shell escape (<c>!command</c>). One such line, and the cell sends no text.</summary>
    /// <remarks>A <c>!</c> that starts a line of SQL or Scala also drops its cell's text: the safe direction.</remarks>
    public const string ShellLinePattern = "(?m)" + LineStartPattern + "!";

    /// <summary>
    /// The name of each magic a line starts with: %sh -> sh, %%bash -> bash, %%! -> !, "% (a)" -> ''. The name ends at a
    /// space, a tab or a line end, spelled out because \S means other characters in each regex engine.
    /// </summary>
    public const string MagicPattern = "(?m)" + LineStartPattern + @"%%?([^ \t\n\r\f\x0B]*)";

    /// <summary>
    /// The magics whose cells keep their shape: running a notebook, a language, timing, capturing output, plotting. A line
    /// with any other magic (<c>%sh</c>, <c>%%bash</c>, <c>%system</c>, <c>%sx</c>, <c>%%!</c>, <c>%%perl</c>, <c>%pip</c>,
    /// <c>%conda</c>, <c>%env</c>, <c>%%writefile</c>, <c>%fs</c>, <c>%config</c>, <c>%alias</c>, ...) and the cell sends
    /// no text.
    /// </summary>
    /// <remarks>
    /// 🔴 A LIST OF WHAT MAY STAY, NOT OF SHELLS. IPython has more ways to run a shell or write a value unquoted than any
    ///    list of them would hold; an unknown magic sends nothing. A line that starts with a % for another reason (a
    ///    Python <c>% (a, b)</c> continuation, R's <c>%&gt;%</c> at a line start) drops its cell's text too: the safe
    ///    direction.
    /// </remarks>
    public static readonly string[] KeptMagics =
        { "run", "sql", "python", "scala", "r", "md", "md-sandbox", "time", "timeit", "capture", "matplotlib", "load_ext", "autoreload" };

    /// <summary>
    /// A kept magic that carries more than a name: <c>%time</c> or <c>%timeit</c> with a statement that holds a <c>!</c> or
    /// <c>%</c> (it runs it, shell escapes included), or <c>%run</c> with a <c>$name=value</c> argument. Its cell sends no
    /// text.
    /// </summary>
    public const string KeptMagicArgumentsPattern = "(?mi)" + LineStartPattern + @"%%?(?:timeit?[^\n]*[!%]|run[^\n]*[$=])";

    /// <summary>The languages that do not run through IPython: their cells skip <see cref="IPythonEscapePattern"/>.</summary>
    /// <remarks>Scala and R read <c>x = !y</c> as a negation, Spark SQL reads <c>!</c> as NOT; SQL puts commas at line starts.</remarks>
    public static readonly string[] NotIPythonLanguages = { "scala", "r", "sql" };

    /// <summary>
    /// An IPython escape still in a cell's shape: a <c>!</c> that is not <c>!=</c> (<c>x = !ls</c>, <c>a.b = !cmd</c>,
    /// <c>%time !cmd</c>), a <c>%</c> right after <c>=</c> (<c>x = %sx cmd</c>), or a line that starts with <c>,</c> or
    /// <c>;</c> (IPython's autoquote: <c>,f a b</c> calls <c>f("a", "b")</c>). The cell sends no text.
    /// </summary>
    /// <remarks>
    /// 🔴 TESTED ON THE SHAPE, NOT THE TEXT. In the shape every string and comment is '?', and Python itself writes
    ///    <c>!</c> only in <c>!=</c> and never <c>%</c> after <c>=</c>; so what is left is IPython syntax, whatever the
    ///    assignment looks like (<c>x[0] = !ls</c>, <c>self.out = !cmd</c>). On the text, <c>"id = %d" % n</c> would match.
    /// ⚠ NO REPLACEMENT IN THE SHAPE IS EMPTY (escapes, strings, numbers all become '?'), so the shape has no line start
    ///   the text did not have: the line tests, run on the text, see every line the shape keeps.
    /// </remarks>
    public const string IPythonEscapePattern =
        @"![^=]|!\z|=[ \t\f]*%|(?:\A|[\n\r\x0B\f\x1C-\x1E\x85" + "\u2028\u2029" + @"])[ \t]*[,;]";

    /// <summary>A backslash and the character after it: '?' first, so an escaped quote ends no string.</summary>
    /// <remarks>⚠ '?', NOT '': removed, <c>\x%sx cat ...</c> would leave a magic at the start of a line the text did not start.</remarks>
    public const string EscapePattern = @"\\[\s\S]";

    /// <summary>
    /// One pass, left to right: a backquoted name, a string ("""...""", '''...''', "..." or '...', to the end of the text
    /// when it is not closed) or a comment (#, -- or // to the end of the line, /* */) becomes '?'.
    /// </summary>
    /// <remarks>
    /// 🔴 ONE ALTERNATION, NOT A PASS PER QUOTE. Pass by pass, an apostrophe in a comment (<c># don't ...</c>) pairs with the
    ///    opening quote of the next value and leaves the values between the pairs: <c>('admin', 'pw')</c> comes out as
    ///    <c>admin?pw'</c>. Here the comment starts first, so it takes its apostrophe. A triple-quoted string is one
    ///    string for the same reason: a docstring's odd quote would pair outward. So is a backquoted name (SQL, Scala,
    ///    R), the first branch: from its opening backquote to the next, as one '?', so its closing backquote never starts
    ///    a name of its own. <c>`my-cat`.`s`.`t`</c> becomes <c>?.?.?</c>.
    /// ⚠ OVER-REMOVAL IS THE SAFE DIRECTION: Python's <c>a // b</c> and Scala's <c>A#B</c> lose the rest of their line.
    /// ⚠ NO REPEATED GROUP (Java's regex recurses per repeat): each branch is one character class and an end.
    /// </remarks>
    public const string StringOrCommentPattern =
        @"`[^`\n]*`"
        + @"|'''[\s\S]*?(?:'''|\z)|""""""[\s\S]*?(?:""""""|\z)|""[^""]*(?:""|\z)|'[^']*(?:'|\z)"
        + @"|#[^\n]*|--[^\n]*|//[^\n]*|/\*[\s\S]*?(?:\*/|\z)";

    /// <summary>A number: digits, with a fraction.</summary>
    public const string NumberPattern = @"[0-9]+(\.[0-9]+)?";

    /// <summary>
    /// Spark SQL: true when the row's cell sends no text, read from its text: its language is a shell's, a line starts with
    /// <c>!</c>, a line starts with a magic not in <see cref="KeptMagics"/>, or a kept magic carries a shell or a value.
    /// <see cref="IPythonEscapeExpr"/> asks the shape the rest.
    /// </summary>
    public static string IsShellExpr(string textExpr, string languageExpr)
    {
        var text = $"COALESCE({textExpr}, '')";
        var language = $"lower(COALESCE({languageExpr}, ''))";
        return $"({language} IN ({string.Join(", ", ShellLanguages.Select(DbxRawSelects.Lit))}) "
            + $"OR {text} RLIKE {DbxRawSelects.Lit(ShellLinePattern)} "
            + $"OR {text} RLIKE {DbxRawSelects.Lit(KeptMagicArgumentsPattern)} "
            + $"OR exists(regexp_extract_all({text}, {DbxRawSelects.Lit(MagicPattern)}, 1), "
            + $"magic -> lower(magic) NOT IN ({string.Join(", ", KeptMagics.Select(DbxRawSelects.Lit))})))";
    }

    /// <summary>Spark SQL: true when a cell's shape still holds an IPython escape, outside Scala, R and SQL.</summary>
    public static string IPythonEscapeExpr(string shapeExpr, string languageExpr) =>
        $"(lower(COALESCE({languageExpr}, '')) NOT IN ({string.Join(", ", NotIPythonLanguages.Select(DbxRawSelects.Lit))}) "
        + $"AND {shapeExpr} RLIKE {DbxRawSelects.Lit(IPythonEscapePattern)})";

    /// <summary>
    /// Spark SQL: the mask, then each escape, every string and comment, and every number, to '?'. NULL stays NULL.
    /// </summary>
    public static string ShapeExpr(string textExpr) =>
        $"regexp_replace(regexp_replace(regexp_replace({DbxSecretMask.MaskExpr(textExpr)}, {DbxRawSelects.Lit(EscapePattern)}, '?'), "
        + $"{DbxRawSelects.Lit(StringOrCommentPattern)}, '?'), {DbxRawSelects.Lit(NumberPattern)}, '?')";
}
