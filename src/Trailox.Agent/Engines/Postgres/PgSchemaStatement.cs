namespace Trailox.Agent.Engines.Postgres;

/// <summary>
/// Whether a logged statement is a schema statement: the only kind whose text leaves the customer's network. Every
/// other logged statement leaves as its command and its shape (<see cref="PgStatementShape"/>), as all of them do with
/// <c>storeRawQueryText</c> off.
/// </summary>
/// <remarks>
/// <para>A schema statement is what PostgreSQL logs at <c>log_statement = ddl</c>, told by the keyword it starts with.
/// The list is PostgreSQL's own (<c>GetCommandLogLevel</c> in its source file <c>utility.c</c>, the same in 13 and in
/// 18): <c>CREATE</c>, <c>ALTER</c> and <c>DROP</c> of any object, <c>GRANT</c>, <c>REVOKE</c>, <c>COMMENT</c>,
/// <c>SECURITY LABEL</c>, <c>REASSIGN OWNED</c>, <c>IMPORT FOREIGN SCHEMA</c>, <c>REFRESH MATERIALIZED VIEW</c> and
/// <c>CLUSTER</c>.</para>
/// <list type="bullet">
/// <item>🔴 AN ALLOW LIST: IT FAILS CLOSED. A statement that starts with any other keyword, with no keyword (a
///   parenthesis, a quoted name) or with nothing sends no text. So do the statements PostgreSQL logs at <c>ddl</c>
///   whose first keyword does not say so: <c>SELECT ... INTO</c>, and an <c>EXPLAIN ANALYZE</c> of a <c>CREATE TABLE
///   ... AS</c>. A <c>PREPARE</c> and an <c>EXECUTE</c> are logged at the level of the statement they hold, a query or
///   a write.</item>
/// <item>🔴 EVERY STATEMENT OF THE TEXT, NOT ITS FIRST. A client can send several statements as one text, and PostgreSQL
///   logs that text once, whole, when any one of them is to be logged: <c>CREATE TABLE t (...); INSERT INTO t VALUES
///   (...)</c> is one record at <c>ddl</c>. A statement ends at a <c>;</c> outside parentheses (a rule's actions,
///   <c>DO ALSO (a; b)</c>, are one statement). A function's SQL body written as <c>BEGIN ATOMIC a; b; END</c> reads as
///   several statements, so it sends no text.</item>
/// <item>🔴 A STRING WHOSE END IS IN DOUBT SENDS NO TEXT: a cut string, or a plain string that holds a backslash whose
///   two readings end at different quotes. What follows it can be another statement under one reading and a part of
///   the string under the other. The shape stops there for the same reason.</item>
/// <item>🔴 WHERE THE LEXER AND POSTGRESQL CAN READ A TEXT DIFFERENTLY, NO TEXT. Three places, each outside a string, a
///   quoted name and a comment's own text: a <c>--</c> comment with more text after a carriage return on its line
///   (PostgreSQL ends the comment at a carriage return or a line feed, the lexer at the line feed, and the password
///   remover reads with the lexer); white space that is not PostgreSQL's (a no-break space, a line separator); and a
///   character outside ASCII that is no letter and no digit, which PostgreSQL reads as part of a name or of a
///   dollar-quote tag. So an unquoted name with a combining mark (a decomposed accent, a vowel sign of an Indic script)
///   or with a character outside the basic plane sends no text; a name of letters in any alphabet does. This guards the
///   text only: the shape reads with the lexer and is not changed here.</item>
/// <item>A schema statement keeps its own values as typed, a query's among them: <c>CREATE TABLE t AS SELECT ... WHERE
///   name = '...'</c> (its query can be a write in a <c>WITH</c>, or an <c>EXECUTE</c> with its arguments), a view's or
///   a rule's definition, a column's default. Passwords are still removed (<see cref="PgPasswordRedactor"/>).</item>
/// </list>
/// The lexer is the shape's, so a comment in front (PostgreSQL's comments nest) names no command, here as there.
/// </remarks>
public static class PgSchemaStatement
{
    private static readonly HashSet<string> Keywords = new(StringComparer.Ordinal)
    {
        "CREATE", "ALTER", "DROP", "GRANT", "REVOKE", "COMMENT", "SECURITY", "REASSIGN", "IMPORT", "REFRESH", "CLUSTER",
    };

    /// <summary>PostgreSQL's white space. The lexer's is wider: a no-break space or a line separator is white space to it and part of a name to PostgreSQL.</summary>
    private const string Space = " \t\n\r\f\v";

    /// <summary>True when <paramref name="sql"/> holds at least one statement and each one starts with a keyword of the list.</summary>
    public static bool Is(string sql)
    {
        var statements = 0;
        var starts = true;      // the next token starts a statement
        var depth = 0;          // parentheses
        var i = 0;
        while (i < sql.Length)
        {
            var token = PgPasswordRedactor.Lexer.Next(sql, i);
            var c = sql[i];
            if (InDoubt(sql, i, token))
            {
                return false;
            }
            switch (token.Kind)
            {
                case PgPasswordRedactor.TokenKind.Space:
                case PgPasswordRedactor.TokenKind.Comment:
                    break;
                case PgPasswordRedactor.TokenKind.Word when starts:
                    // A quoted name ("create") is never a keyword.
                    if (c == '"' || !Keyword(token.Word!))
                    {
                        return false;
                    }
                    statements++;
                    starts = false;
                    break;
                case PgPasswordRedactor.TokenKind.Word:
                    break;
                case PgPasswordRedactor.TokenKind.Other when c == ';' && depth <= 0:
                    (starts, depth) = (true, 0);
                    break;
                default:
                    // A string or a sign: it starts no statement.
                    if (starts)
                    {
                        return false;
                    }
                    depth += c switch { '(' => 1, ')' => -1, _ => 0 };
                    break;
            }
            i = token.End;
        }
        return statements > 0;
    }

    /// <summary>The token is one where the lexer and PostgreSQL can read the text differently, or a string whose end cannot be told.</summary>
    private static bool InDoubt(string sql, int i, PgPasswordRedactor.Token token) => token.Kind switch
    {
        PgPasswordRedactor.TokenKind.Space => sql.AsSpan(i, token.End - i).IndexOfAnyExcept(Space) >= 0,
        PgPasswordRedactor.TokenKind.Comment => EndsAtACarriageReturn(sql, i, token.End),
        PgPasswordRedactor.TokenKind.Literal => PgStatementShape.Ambiguous(sql, i, token),
        // Outside ASCII and no letter: PostgreSQL reads it as part of a name or of a dollar-quote tag.
        PgPasswordRedactor.TokenKind.Other => sql[i] > '\u007F',
        _ => false,
    };

    /// <summary>
    /// A <c>--</c> comment that holds a carriage return with more text after it on the line. PostgreSQL ends the comment
    /// at the carriage return and the lexer at the line feed, so that text is a statement for one and a comment for the
    /// other. A carriage return that ends the text, or that a line feed follows, hides nothing.
    /// </summary>
    private static bool EndsAtACarriageReturn(string sql, int start, int end)
    {
        if (sql[start] != '-')
        {
            return false;       // a block comment: both read it alike
        }
        var cr = sql.IndexOf('\r', start, end - start);
        return cr >= 0 && cr + 1 < sql.Length && sql[cr + 1] != '\n';
    }

    /// <summary>PostgreSQL's keywords are ASCII letters, in any case: a letter of another alphabet that upper-cases to one is no part of a keyword.</summary>
    private static bool Keyword(string word) => word.All(char.IsAsciiLetter) && Keywords.Contains(word.ToUpperInvariant());
}
