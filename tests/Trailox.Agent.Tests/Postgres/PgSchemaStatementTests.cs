using Trailox.Agent.Engines.Postgres;

namespace Trailox.Agent.Tests.Postgres;

/// <summary>
/// Which logged statements are schema statements: what PostgreSQL logs at <c>log_statement = ddl</c>
/// (<c>GetCommandLogLevel</c> in its source file <c>utility.c</c>), told by the keyword a statement starts with. Only
/// their text leaves; <see cref="PgWindowReaderTests"/> has what a row then carries.
/// </summary>
public class PgSchemaStatementTests
{
    /// <summary>One statement of each kind PostgreSQL gives the level <c>ddl</c>, by the keyword it starts with.</summary>
    [Theory]
    [InlineData("CREATE SCHEMA app")]
    [InlineData("CREATE TABLE cards (id int)")]
    [InlineData("CREATE TEMP TABLE cards (id int)")]
    [InlineData("CREATE FOREIGN TABLE cards (id int) SERVER s")]
    [InlineData("CREATE TABLESPACE fast LOCATION '/mnt/fast'")]
    [InlineData("CREATE EXTENSION pgcrypto")]
    [InlineData("CREATE FOREIGN DATA WRAPPER w")]
    [InlineData("CREATE SERVER s FOREIGN DATA WRAPPER w")]
    [InlineData("CREATE USER MAPPING FOR app SERVER s")]
    [InlineData("CREATE TYPE mood AS ENUM ('sad', 'ok')")]
    [InlineData("CREATE OR REPLACE VIEW v AS SELECT 1")]
    [InlineData("CREATE FUNCTION f() RETURNS int LANGUAGE sql AS 'SELECT 1'")]
    [InlineData("CREATE PROCEDURE p() LANGUAGE sql AS 'SELECT 1'")]
    [InlineData("CREATE UNIQUE INDEX CONCURRENTLY i ON cards (id)")]
    [InlineData("CREATE RULE r AS ON INSERT TO cards DO NOTHING")]
    [InlineData("CREATE SEQUENCE s")]
    [InlineData("CREATE DATABASE app")]
    [InlineData("CREATE TRIGGER t BEFORE INSERT ON cards EXECUTE FUNCTION f()")]
    [InlineData("CREATE EVENT TRIGGER t ON ddl_command_start EXECUTE FUNCTION f()")]
    [InlineData("CREATE DOMAIN d AS int")]
    [InlineData("CREATE ROLE etl")]
    [InlineData("CREATE USER etl")]
    [InlineData("CREATE GROUP readers")]
    [InlineData("CREATE POLICY p ON cards USING (true)")]
    [InlineData("CREATE PUBLICATION p FOR ALL TABLES")]
    [InlineData("CREATE SUBSCRIPTION s CONNECTION 'host=h' PUBLICATION p")]
    [InlineData("CREATE STATISTICS st ON a, b FROM cards")]
    [InlineData("CREATE TABLE picked AS SELECT * FROM cards")]
    [InlineData("CREATE MATERIALIZED VIEW m AS SELECT 1")]
    [InlineData("ALTER TABLE cards ADD COLUMN note text")]
    [InlineData("ALTER TABLE cards RENAME TO old_cards")]
    [InlineData("ALTER ROLE etl SET search_path TO app")]
    [InlineData("ALTER DATABASE app SET timezone TO 'UTC'")]
    [InlineData("ALTER SYSTEM SET log_statement = 'ddl'")]
    [InlineData("ALTER DEFAULT PRIVILEGES IN SCHEMA app GRANT SELECT ON TABLES TO readers")]
    [InlineData("ALTER EXTENSION pgcrypto UPDATE")]
    [InlineData("ALTER SEQUENCE s RESTART")]
    [InlineData("ALTER FUNCTION f() OWNER TO etl")]
    [InlineData("DROP TABLE IF EXISTS cards")]
    [InlineData("DROP ROLE etl")]
    [InlineData("DROP DATABASE app")]
    [InlineData("DROP OWNED BY etl")]
    [InlineData("DROP SUBSCRIPTION s")]
    [InlineData("DROP USER MAPPING FOR app SERVER s")]
    [InlineData("GRANT SELECT ON cards TO readers")]
    [InlineData("GRANT readers TO etl")]
    [InlineData("REVOKE ALL ON cards FROM readers")]
    [InlineData("COMMENT ON TABLE cards IS 'card holders'")]
    [InlineData("SECURITY LABEL FOR anon ON COLUMN cards.holder IS 'MASKED'")]
    [InlineData("REASSIGN OWNED BY etl TO app")]
    [InlineData("IMPORT FOREIGN SCHEMA remote FROM SERVER s INTO local")]
    [InlineData("REFRESH MATERIALIZED VIEW m")]
    [InlineData("CLUSTER cards USING cards_pkey")]
    [InlineData("  create\ttable cards (id int)")]
    [InlineData("Grant Select On cards To readers")]
    public void What_PostgreSQL_logs_at_ddl_is_a_schema_statement(string sql)
    {
        Assert.True(PgSchemaStatement.Is(sql));
    }

    /// <summary>
    /// What PostgreSQL gives the level <c>mod</c> (INSERT, UPDATE, DELETE, MERGE, TRUNCATE, COPY FROM) or <c>all</c> (the
    /// rest). REINDEX, VACUUM and ANALYZE change no definition and are <c>all</c> there too.
    /// </summary>
    [Theory]
    [InlineData("INSERT INTO cards VALUES (1)")]
    [InlineData("UPDATE cards SET id = 2")]
    [InlineData("DELETE FROM cards")]
    [InlineData("MERGE INTO cards c USING incoming i ON c.id = i.id WHEN MATCHED THEN DO NOTHING")]
    [InlineData("TRUNCATE cards")]
    [InlineData("COPY cards FROM STDIN")]
    [InlineData("COPY cards TO STDOUT")]
    [InlineData("SELECT 1")]
    [InlineData("WITH t AS (SELECT 1) SELECT * FROM t")]
    [InlineData("VALUES (1)")]
    [InlineData("TABLE cards")]
    [InlineData("BEGIN")]
    [InlineData("START TRANSACTION")]
    [InlineData("COMMIT")]
    [InlineData("ROLLBACK")]
    [InlineData("SAVEPOINT s")]
    [InlineData("DECLARE c CURSOR FOR SELECT 1")]
    [InlineData("FETCH ALL FROM c")]
    [InlineData("CLOSE c")]
    [InlineData("PREPARE p AS SELECT 1")]
    [InlineData("EXECUTE p")]
    [InlineData("DEALLOCATE p")]
    [InlineData("EXPLAIN SELECT 1")]
    [InlineData("EXPLAIN ANALYZE CREATE TABLE picked AS SELECT 1")]
    [InlineData("DO $$ BEGIN NULL; END $$")]
    [InlineData("CALL p()")]
    [InlineData("SET search_path TO app")]
    [InlineData("RESET ALL")]
    [InlineData("SHOW search_path")]
    [InlineData("DISCARD ALL")]
    [InlineData("LISTEN channel")]
    [InlineData("NOTIFY channel")]
    [InlineData("UNLISTEN channel")]
    [InlineData("LOAD 'auto_explain'")]
    [InlineData("LOCK TABLE cards")]
    [InlineData("VACUUM cards")]
    [InlineData("ANALYZE cards")]
    [InlineData("REINDEX TABLE cards")]
    [InlineData("CHECKPOINT")]
    public void What_PostgreSQL_logs_only_at_mod_or_all_is_no_schema_statement(string sql)
    {
        Assert.False(PgSchemaStatement.Is(sql));
    }

    /// <summary>The list is an allow list: nothing, no keyword, or a keyword it does not hold is no schema statement.</summary>
    [Theory]
    [InlineData("")]
    [InlineData("   \n")]
    [InlineData(";")]
    [InlineData("-- CREATE TABLE cards (id int)")]
    [InlineData("/* CREATE TABLE cards (id int)")]
    [InlineData("(CREATE TABLE cards (id int))")]
    [InlineData("\"CREATE\" TABLE cards (id int)")]
    [InlineData("'CREATE' TABLE cards (id int)")]
    [InlineData("$$CREATE$$ TABLE cards (id int)")]
    [InlineData("1 CREATE TABLE cards (id int)")]
    [InlineData("CREATES TABLE cards (id int)")]
    [InlineData("CREATE_TABLE cards (id int)")]
    [InlineData("CREATE1 TABLE cards (id int)")]
    [InlineData("UPSERT INTO cards VALUES (1)")]
    public void A_text_with_no_statement_or_no_keyword_of_the_list_is_no_schema_statement(string sql)
    {
        Assert.False(PgSchemaStatement.Is(sql));
    }

    /// <summary>
    /// 🔴 PostgreSQL's keywords are ASCII. The long s (U+017F) and the dotless i (U+0131) upper-case to S and I, so a
    ///    comparison that ignores case would read these two words as SECURITY and IMPORT.
    /// </summary>
    [Theory]
    [InlineData("\u017FECURITY LABEL ON TABLE cards IS 'x'")]
    [InlineData("\u0131MPORT FOREIGN SCHEMA remote FROM SERVER s INTO local")]
    public void A_letter_of_another_alphabet_that_upper_cases_to_a_keywords_letter_is_no_part_of_a_keyword(string sql)
    {
        Assert.False(PgSchemaStatement.Is(sql));
    }

    /// <summary>
    /// 🔴 PostgreSQL ends a <c>--</c> comment at a carriage return as at a line feed, so in a text whose lines end with a
    ///    carriage return alone, what follows the comment is read and run; the lexer reads it so too. An INSERT there
    ///    is no schema statement.
    /// </summary>
    [Theory]
    [InlineData("CREATE TABLE t (a int); -- seed\rINSERT INTO t VALUES ('typed-value-7')")]
    [InlineData("CREATE TABLE t (a int -- key\r, b text); INSERT INTO t VALUES (1, 'typed-value-7')")]
    [InlineData("ALTER TABLE t ADD c int;\r-- seed\rINSERT INTO t VALUES ('typed-value-7');\r")]
    public void A_line_comment_with_more_text_after_a_carriage_return_is_no_schema_statement(string sql)
    {
        Assert.False(PgSchemaStatement.Is(sql));
    }

    /// <summary>After a <c>--</c> comment that a carriage return ends, a schema statement is read, and its password removed.</summary>
    [Theory]
    [InlineData("CREATE TABLE t (a int);\r-- index\rCREATE INDEX i ON t (a);\r")]
    [InlineData("-- new owner\rALTER ROLE etl PASSWORD 'S3cret'")]
    public void After_a_line_comment_that_a_carriage_return_ends_a_schema_statement_is_read(string sql)
    {
        Assert.True(PgSchemaStatement.Is(sql));
        Assert.DoesNotContain("S3cret", PgPasswordRedactor.Redact(sql), StringComparison.Ordinal);
    }

    /// <summary>A carriage return that ends no <c>--</c> comment early: before a line feed, at the comment's end, or outside one.</summary>
    [Theory]
    [InlineData("CREATE TABLE t (a int); -- index\r\nCREATE INDEX i ON t (a)")]
    [InlineData("CREATE TABLE t (a int) -- done\r")]
    [InlineData("CREATE TABLE t (a int) -- done\r\n")]
    [InlineData("CREATE TABLE t (a int)\r\n-- done")]
    [InlineData("/* one\rtwo */ CREATE TABLE t (a int)")]
    [InlineData("CREATE TABLE t (a int);\rCREATE INDEX i ON t (a);\r")]
    public void A_carriage_return_that_ends_no_line_comment_early_changes_nothing(string sql)
    {
        Assert.True(PgSchemaStatement.Is(sql));
    }

    /// <summary>
    /// 🔴 To PostgreSQL every character outside ASCII is a part of a name or of a dollar tag. The lexer here takes only
    ///    letters and digits so, and reads some of the others as white space, so a string or a name can start and end
    ///    elsewhere for it than for PostgreSQL, and hide the <c>;</c> before an INSERT. Such a character outside strings,
    ///    quoted names and comments sends no text.
    /// </summary>
    [Theory]
    [InlineData("COMMENT ON TABLE t IS $€$it's$€$; INSERT INTO t VALUES ($€$it's typed-value-7$€$)")]
    [InlineData("CREATE TABLE €$$ (a int); INSERT INTO t VALUES ('typed-value-7'); CREATE TABLE €$$ (a int)")]
    [InlineData("CREATE TABLE t (a text DEFAULT foo\u00A0E'\\'); INSERT INTO t VALUES ('typed-value-7', '--')")]
    [InlineData("CREATE TABLE x\u00A0$$ (a int); INSERT INTO t VALUES ('typed-value-7'); CREATE TABLE y\u00A0$$ (a int)")]
    [InlineData("CREATE TABLE t (a text DEFAULT $e\u0301$($e\u0301$); INSERT INTO t VALUES ('typed-value-7') --)")]
    [InlineData("CREATE TABLE t (a text DEFAULT $\uD840\uDC00$($\uD840\uDC00$); INSERT INTO t VALUES ('typed-value-7') --)")]
    [InlineData("CREATE\u00A0TABLE t (a int)")]
    public void A_character_that_PostgreSQL_reads_as_part_of_a_name_and_the_lexer_does_not_is_no_schema_statement(string sql)
    {
        Assert.False(PgSchemaStatement.Is(sql));
    }

    /// <summary>Letters and digits of any alphabet are a name's here as for PostgreSQL, and a string, a quoted name or a comment holds anything.</summary>
    [Theory]
    [InlineData("CREATE TABLE таблица (колонка int)")]
    [InlineData("CREATE TABLE 顧客 (名前 text)")]
    [InlineData("CREATE TABLE \"prix €\" (a int)")]
    [InlineData("COMMENT ON TABLE t IS 'prix\u00A0: 5 €'")]
    [InlineData("COMMENT ON TABLE t IS $é$it's$é$")]
    [InlineData("/* € */ CREATE TABLE t (a int) -- €\u00A0")]
    [InlineData("CREATE TABLE \"cafe\u0301\" (a int)")]
    [InlineData("CREATE TABLE t (a int)\f\v\t")]
    public void A_character_outside_ASCII_in_a_name_of_letters_a_string_a_quoted_name_or_a_comment_changes_nothing(string sql)
    {
        Assert.True(PgSchemaStatement.Is(sql));
    }

    /// <summary>
    /// Every character outside ASCII is a name's, as for PostgreSQL: a combining mark (an accent typed apart from its
    /// letter, a vowel sign of an Indic script), a character outside the basic plane, and a no-break or line separator
    /// glued to a name.
    /// </summary>
    [Theory]
    [InlineData("CREATE TABLE cafe\u0301 (a int)")]
    [InlineData("CREATE TABLE नाम (a int)")]
    [InlineData("CREATE TABLE \uD840\uDC00 (a int)")]
    [InlineData("CREATE TABLE t\u2028(a int)")]
    [InlineData("CREATE TABLE t\u0085(a int)")]
    [InlineData("CREATE TABLE t\u3000(a int)")]
    public void An_unquoted_name_with_any_character_outside_ASCII_is_a_name(string sql)
    {
        Assert.True(PgSchemaStatement.Is(sql));
    }

    /// <summary>
    /// A single statement is a schema statement exactly when the first word of its command (<see cref="PgCommand"/>, the
    /// row's <c>command</c>) is on the list: the two read the same keyword.
    /// </summary>
    [Theory]
    [InlineData("CREATE OR REPLACE VIEW v AS SELECT 1", "CREATE VIEW", true)]
    [InlineData("  -- migration 42\n  grant select on t to r", "GRANT", true)]
    [InlineData("/* tool */ alter role r password 'x'", "ALTER ROLE", true)]
    [InlineData("DROP TABLE IF EXISTS t", "DROP TABLE", true)]
    [InlineData("/* tool */ insert into t values (1)", "INSERT", false)]
    [InlineData("-- note\nSELECT 1", "SELECT", false)]
    [InlineData("", "", false)]
    public void A_single_statement_is_a_schema_statement_by_the_first_word_of_its_command(string sql, string command, bool schema)
    {
        Assert.Equal(command, PgCommand.Of(sql));
        Assert.Equal(schema, PgSchemaStatement.Is(sql));
    }
}
