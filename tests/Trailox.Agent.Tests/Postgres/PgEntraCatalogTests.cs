using Trailox.Agent.Engines.Postgres;

namespace Trailox.Agent.Tests.Postgres;

/// <summary>
/// What <c>catalog_users</c> and <c>catalog_settings</c> read of Azure's Microsoft Entra roles: the label Azure keeps on
/// each role, by the role's oid, and group sync's setting by its name, never the tenant id.
/// </summary>
public class PgEntraCatalogTests
{
    private static readonly string[] EntraColumns = { "entra_type", "entra_object_id", "entra_admin", "entra_mfa", "entra_synced" };

    /// <summary>
    /// 🔴 The label is matched on the role's oid and the class of roles, never on <c>objname</c> (the name quoted as an
    ///    identifier); <c>pgaadauth-int</c> first; and only the type, the object id and three flags are selected.
    /// </summary>
    [Fact]
    public void Users_reads_azures_label_by_the_roles_oid_and_ships_no_tenant()
    {
        Assert.Contains("LEFT JOIN LATERAL", PgSql.Users);
        Assert.Contains("FROM pg_catalog.pg_shseclabel l", PgSql.Users);
        Assert.Contains("WHERE l.objoid = r.oid AND l.classoid = 'pg_catalog.pg_authid'::regclass", PgSql.Users);
        Assert.Contains("AND l.provider IN ('pgaadauth-int', 'pgaadauth')", PgSql.Users);
        Assert.Contains("ORDER BY l.provider = 'pgaadauth-int' DESC", PgSql.Users);
        Assert.DoesNotContain("objname", PgSql.Users);
        Assert.DoesNotContain("seclabels", PgSql.Users);
        Assert.DoesNotContain("tenant", PgSql.Users);
        // The label itself is never a column: only its parts are.
        Assert.DoesNotContain("l.label AS", PgSql.Users);
        Assert.Contains("WHERE r.rolname <> ALL($1::text[])", PgSql.Users);
    }

    /// <summary>A server that keeps the labels from the role reads the same columns, empty.</summary>
    [Fact]
    public void Users_without_labels_has_the_same_columns_in_the_same_order()
    {
        foreach (var sql in new[] { PgSql.Users, PgSql.UsersWithoutLabels })
        {
            var at = EntraColumns.Select(c => sql.IndexOf(" AS " + c, StringComparison.Ordinal)).ToList();
            Assert.All(at, i => Assert.True(i > 0));
            Assert.Equal(at.Order(), at);
            Assert.True(sql.IndexOf(" AS member_of", StringComparison.Ordinal) < at[0]);
        }
        Assert.DoesNotContain("pg_shseclabel", PgSql.UsersWithoutLabels);
        Assert.Contains("'' AS entra_type, '' AS entra_object_id, false AS entra_admin, false AS entra_mfa, false AS entra_synced",
            PgSql.UsersWithoutLabels);
    }

    /// <summary>
    /// Where the prefix names the user, no session places Azure's Microsoft Entra line before its sign-in, and only its
    /// CONTEXT tells a function's copy from it: terse writes none, and the probe says so on Azure.
    /// </summary>
    [Theory]
    [InlineData(PgPlatform.Azure, "%m [%p] %u@%d ", "terse", "warn")]
    [InlineData(PgPlatform.Azure, "%m [%p] %u@%d ", "default", "ok")]
    [InlineData(PgPlatform.Azure, "%t-%c-", "terse", null)]
    [InlineData(PgPlatform.Rds, "%m [%p] %u@%d ", "terse", null)]
    public void Terse_warns_on_azure_where_the_prefix_names_the_user(string platform, string prefix, string verbosity, string? status)
    {
        var settings = new Dictionary<string, string>
        {
            ["log_connections"] = "on", ["log_disconnections"] = "on", ["log_statement"] = "ddl", ["log_line_prefix"] = prefix,
            ["log_error_verbosity"] = verbosity, ["shared_preload_libraries"] = "pg_stat_statements",
        };

        var check = PgProbeChecks.Settings(settings, PostgresEngine.LogSourceAzureFiles, platform).SingleOrDefault(c => c.Name == "log_error_verbosity");

        Assert.Equal(status, check?.Status);
        if (status == "warn")
        {
            Assert.Contains("Azure's Microsoft Entra sign-in line", check!.Message);
        }
    }

    /// <summary>
    /// 🔴 Group sync's setting by its exact name: pgaadauth's other settings hold the server's tenant id and Azure's own
    ///    endpoints.
    /// </summary>
    [Fact]
    public void Settings_ships_group_sync_by_its_name_only()
    {
        Assert.Contains("'pgaadauth.enable_group_sync'", PgSql.Settings);
        Assert.DoesNotContain("'pgaadauth.%'", PgSql.Settings);
        Assert.DoesNotContain("tenant", PgSql.Settings);
    }
}
