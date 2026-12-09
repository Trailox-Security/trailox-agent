namespace Trailox.Agent.Engines.Databricks;

/// <summary>
/// What the agent sends of a notebook or job command's text (agent 1.28.0, the <c>cluster_audit</c> stream): the shape of
/// the cell, never its values. The text is masked (<see cref="DbxSecretMask"/>), its backslash escapes are removed, every
/// string and every comment becomes <c>?</c> in one left-to-right pass, and every number becomes <c>?</c>. A shell cell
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
///   that keeps the text can remove them. A cell in a shell language, or with any line that runs a shell, a package
///   installer or writes unquoted values (<c>%sh</c>, <c>%%bash</c>, <c>%system</c>, <c>%script</c>, <c>%pip</c>,
///   <c>%conda</c>, <c>%env</c>, <c>%set_env</c>, <c>%%writefile</c>, <c>!command</c>), sends nothing.
///
/// ⚠ RUNNING THE RULE TWICE CHANGES NOTHING: after one pass no escape, quote, comment or digit is left, so the shape of a
///   shape is itself.
/// </remarks>
public static class DbxKeptText
{
    /// <summary>The command languages whose cells send no text, lower case.</summary>
    /// <remarks>
    /// ⚠ MEASURED (Databricks Runtime 18 LTS): a %sh cell is logged under the notebook's language (python) with its %sh
    ///   line kept, so <see cref="ShellLinePattern"/> is what catches it; a %scala cell is logged as <c>scala</c> with its
    ///   magic line removed; a markdown cell logs no command. No shell language was seen: this list guards a runtime
    ///   that logs one.
    /// </remarks>
    public static readonly string[] ShellLanguages = { "shell", "sh", "bash" };

    /// <summary>
    /// A line that runs a shell, a package installer or writes unquoted values. One such line, and the cell sends no text.
    /// </summary>
    /// <remarks>
    /// ⚠ [ \t]*, NOT \s*: with (?m) every line start would rescan the newlines after it, quadratic on a cell of blank
    ///   lines. A <c>!</c> that starts a line of SQL or Scala also drops its cell's text: the safe direction.
    /// ⚠ (^|\r), NOT ^ ALONE: a line that ends in a bare \r starts a new line for Java's ^ but not for every regex engine;
    ///   naming \r makes the rule the same in each.
    /// </remarks>
    public const string ShellLinePattern =
        @"(?m)(^|\r)[ \t]*(%{1,2}(sh|bash|system|script|pip|conda|env|set_env|writefile)|!)";

    /// <summary>A backslash and the character after it: removed first, so an escaped quote ends no string.</summary>
    public const string EscapePattern = @"\\[\s\S]";

    /// <summary>
    /// One pass, left to right: a string ("""...""", '''...''', "..." or '...', to the end of the text when it is not
    /// closed) or a comment (#, -- or // to the end of the line, /* */) becomes '?'.
    /// </summary>
    /// <remarks>
    /// 🔴 ONE ALTERNATION, NOT A PASS PER QUOTE. Pass by pass, an apostrophe in a comment (<c># don't ...</c>) pairs with the
    ///    opening quote of the next value and leaves the values between the pairs: <c>('admin', 'pw')</c> comes out as
    ///    <c>admin?pw'</c>. Here the comment starts first, so it takes its apostrophe. A triple-quoted string is one
    ///    string for the same reason: a docstring's odd quote would pair outward.
    /// ⚠ OVER-REMOVAL IS THE SAFE DIRECTION: Python's <c>a // b</c> and Scala's <c>A#B</c> lose the rest of their line.
    /// ⚠ NO REPEATED GROUP (Java's regex recurses per repeat): each branch is one character class and an end.
    /// </remarks>
    public const string StringOrCommentPattern =
        @"'''[\s\S]*?(?:'''|\z)|""""""[\s\S]*?(?:""""""|\z)|""[^""]*(?:""|\z)|'[^']*(?:'|\z)"
        + @"|#[^\n]*|--[^\n]*|//[^\n]*|/\*[\s\S]*?(?:\*/|\z)";

    /// <summary>A number: digits, with a fraction.</summary>
    public const string NumberPattern = @"[0-9]+(\.[0-9]+)?";

    /// <summary>Spark SQL: true when the row's cell is a shell cell.</summary>
    public static string IsShellExpr(string textExpr, string languageExpr) =>
        $"(lower(COALESCE({languageExpr}, '')) IN ({string.Join(", ", ShellLanguages.Select(DbxRawSelects.Lit))}) "
        + $"OR COALESCE({textExpr}, '') RLIKE {DbxRawSelects.Lit(ShellLinePattern)})";

    /// <summary>
    /// Spark SQL: the mask, then escapes removed, then every string and comment, then every number, to '?'. NULL stays NULL.
    /// </summary>
    public static string ShapeExpr(string textExpr) =>
        $"regexp_replace(regexp_replace(regexp_replace({DbxSecretMask.MaskExpr(textExpr)}, {DbxRawSelects.Lit(EscapePattern)}, ''), "
        + $"{DbxRawSelects.Lit(StringOrCommentPattern)}, '?'), {DbxRawSelects.Lit(NumberPattern)}, '?')";
}
