using System.Text.RegularExpressions;
using Npgsql;
using Trailox.Agent.Engines.Postgres;

namespace Trailox.Agent.Tests.Postgres;

/// <summary>
/// What <c>catalog_grants</c> and <c>catalog_users</c> read of grant options: <c>is_grantable</c> on each privilege, and
/// the ADMIN, INHERIT and SET options of each role's memberships, with one statement text for every supported version.
/// </summary>
public class PgGrantOptionTests
{
    private static readonly string[] OptionColumns = { "admin_of", "noinherit_of", "noset_of" };

    [Fact]
    public void Grants_reads_is_grantable_in_each_of_its_three_parts()
    {
        Assert.Equal(3, Regex.Matches(PgSql.Grants, @"a\.privilege_type, a\.is_grantable\b").Count);
        Assert.Equal(3, Regex.Matches(PgSql.Grants, @"\bUNION ALL\b").Count + 1);
    }

    /// <summary>Both forms of the roles statement carry the option lists, after the Microsoft Entra columns, in one order.</summary>
    [Fact]
    public void Users_and_users_without_labels_carry_the_option_lists_last()
    {
        foreach (var sql in new[] { PgSql.Users, PgSql.UsersWithoutLabels })
        {
            var at = OptionColumns.Select(c => sql.IndexOf(" AS " + c, StringComparison.Ordinal)).ToList();
            Assert.All(at, i => Assert.True(i > 0));
            Assert.Equal(at.Order(), at);
            Assert.True(sql.IndexOf(" AS entra_synced", StringComparison.Ordinal) < at[0]);
            Assert.True(at[^1] < sql.IndexOf("FROM pg_roles r", StringComparison.Ordinal));
            Assert.Contains("FROM pg_auth_members m", sql);
            Assert.Contains(") o ON true", sql);
        }
    }

    /// <summary>
    /// 🔴 inherit_option and set_option exist from 16 only: named as columns, the statement fails on 13 to 15 before its
    ///    first row. They are read only as keys of to_jsonb(m), which are null where the server has no such column.
    /// </summary>
    [Fact]
    public void The_options_of_16_are_read_as_json_keys_never_as_columns()
    {
        foreach (var sql in new[] { PgSql.Users, PgSql.UsersWithoutLabels })
        {
            foreach (var option in new[] { "inherit_option", "set_option" })
            {
                var all = Regex.Matches(sql, option).Count;
                Assert.True(all > 0);
                Assert.Equal(all, Regex.Matches(sql, @"\(to_jsonb\(m\) ->> '" + option + @"'\)::boolean").Count);
            }
            Assert.Contains("coalesce((to_jsonb(m) ->> 'inherit_option')::boolean, r.rolinherit)", sql);
            Assert.Contains("coalesce((to_jsonb(m) ->> 'set_option')::boolean, true)", sql);
            Assert.Contains("bool_or(m.admin_option)", sql);
        }
    }

    /// <summary>
    /// 🔴 Live, when <c>TRAILOX_PG_LIVE</c> holds a connection string to a throwaway server as its superuser (run it on a
    ///    server before 16 and on one from 16): the grants and memberships below, read by the agent's own statements in a
    ///    read-only session. The roles and the table are made for the test and dropped after it.
    /// </summary>
    [Fact]
    public async Task Live_grant_options_and_membership_options_are_read_as_the_server_has_them()
    {
        var live = Environment.GetEnvironmentVariable("TRAILOX_PG_LIVE");
        if (string.IsNullOrWhiteSpace(live))
        {
            return;
        }
        var s = Guid.NewGuid().ToString("N")[..8];
        string Name(string role) => $"go_{role}_{s}";
        var roles = new[] { "maker", "reader", "writer", "noinherit", "team", "made" }.Select(Name).ToArray();
        var table = $"public.go_t_{s}";
        await using var admin = new NpgsqlConnection(live);
        await admin.OpenAsync();
        var version = Convert.ToInt32(await Scalar(admin, "SELECT current_setting('server_version_num')::int"));
        var from16 = version >= 160000;
        try
        {
            await Exec(admin, $"""
                CREATE ROLE {Name("maker")} LOGIN CREATEROLE;
                CREATE ROLE {Name("reader")} LOGIN;
                CREATE ROLE {Name("writer")} LOGIN;
                CREATE ROLE {Name("noinherit")} LOGIN NOINHERIT;
                CREATE ROLE {Name("team")} NOLOGIN;
                CREATE TABLE {table} (id int);
                GRANT SELECT ON {table} TO {Name("reader")} WITH GRANT OPTION;
                GRANT INSERT ON {table} TO {Name("reader")};
                GRANT SELECT ON {table} TO {Name("writer")};
                GRANT {Name("team")} TO {Name("reader")} WITH ADMIN OPTION;
                GRANT {Name("team")} TO {Name("writer")};
                GRANT {Name("team")} TO {Name("noinherit")};
                SET ROLE {Name("reader")};
                GRANT SELECT ON {table} TO {Name("writer")} WITH GRANT OPTION;
                RESET ROLE;
                SET ROLE {Name("maker")};
                CREATE ROLE {Name("made")};
                RESET ROLE;
                """);
            if (from16)
            {
                // A second grant of the same membership by another grantor, with INHERIT and SET off: the first grant's
                // options still hold, so the writer is in neither list.
                await Exec(admin, $"""
                    SET ROLE {Name("reader")};
                    GRANT {Name("team")} TO {Name("writer")} WITH INHERIT FALSE, SET FALSE;
                    RESET ROLE;
                    """);
            }

            await using var agent = new NpgsqlConnection(new NpgsqlConnectionStringBuilder(live) { Options = PgSql.SessionOptions }.ConnectionString);
            await agent.OpenAsync();
            foreach (var sql in new[] { PgSql.Users, PgSql.UsersWithoutLabels })
            {
                var users = await Rows(agent, sql, Array.Empty<string>());
                var got = users.Where(r => roles.Contains((string)r["role_name"]!))
                    .ToDictionary(r => (string)r["role_name"]!, r => OptionColumns.Prepend("member_of").Select(c => (string)r[c]!).ToArray());

                Assert.Equal(new[] { Name("team"), Name("team"), "", "" }, got[Name("reader")]);
                Assert.Equal(new[] { Name("team"), "", "", "" }, got[Name("writer")]);
                Assert.Equal(new[] { Name("team"), "", Name("team"), "" }, got[Name("noinherit")]);
                Assert.Equal(new[] { "", "", "", "" }, got[Name("team")]);
                Assert.Equal(from16
                    ? new[] { Name("made"), Name("made"), Name("made"), Name("made") }   // the maker's own grant of 16
                    : new[] { "", "", "", "" },                                          // before 16 no membership
                    got[Name("maker")]);
            }

            var grants = (await Rows(agent, PgSql.Grants, PgSql.MaxGrantsPerDatabase))
                .Where(r => (string)r["object_kind"]! == "table" && (string)r["object_name"]! == $"go_t_{s}" && roles.Contains((string)r["grantee"]!))
                .Select(r => $"{r["grantee"]} {r["privilege_type"]} {r["is_grantable"]}")
                .Order(StringComparer.Ordinal)
                .ToArray();
            Assert.Equal(new[]
            {
                $"{Name("reader")} INSERT False",
                $"{Name("reader")} SELECT True",
                $"{Name("writer")} SELECT False",   // from the owner
                $"{Name("writer")} SELECT True",    // from the reader, one row per grantor
            }, grants);
        }
        finally
        {
            await Exec(admin, $"RESET ROLE; DROP TABLE IF EXISTS {table};");
            foreach (var role in roles.Reverse())
            {
                await Exec(admin, $"DROP OWNED BY {role}; DROP ROLE {role};", ignoreMissing: true);
            }
        }
    }

    private static async Task<object?> Scalar(NpgsqlConnection conn, string sql)
    {
        await using var cmd = new NpgsqlCommand(sql, conn);
        return await cmd.ExecuteScalarAsync();
    }

    private static async Task Exec(NpgsqlConnection conn, string sql, bool ignoreMissing = false)
    {
        await using var cmd = new NpgsqlCommand(sql, conn);
        try
        {
            await cmd.ExecuteNonQueryAsync();
        }
        catch (PostgresException ex) when (ignoreMissing && ex.SqlState == PostgresErrorCodes.UndefinedObject)
        {
        }
    }

    private static async Task<List<Dictionary<string, object?>>> Rows(NpgsqlConnection conn, string sql, object parameter)
    {
        await using var cmd = new NpgsqlCommand(sql, conn);
        cmd.Parameters.Add(new NpgsqlParameter { Value = parameter });
        await using var reader = await cmd.ExecuteReaderAsync();
        var rows = new List<Dictionary<string, object?>>();
        while (await reader.ReadAsync())
        {
            rows.Add(Enumerable.Range(0, reader.FieldCount)
                .ToDictionary(reader.GetName, i => reader.IsDBNull(i) ? null : reader.GetValue(i)));
        }
        return rows;
    }
}
