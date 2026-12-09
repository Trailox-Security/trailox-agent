namespace Trailox.Agent.Engines.Databricks;

/// <summary>
/// The secret mask for notebook and job command text (agent 1.27.0, the <c>cluster_audit</c> stream). Databricks records a
/// cell's text in full, a secret pasted into it included, so the agent masks it in the workspace, inside the SELECT,
/// before any row leaves. From 1.28.0 the masked text is then reduced to its shape (<see cref="DbxKeptText"/>), so
/// <c>commandText</c> reaches Trailox as a shape, or not at all for a shell cell or when the source keeps no raw text.
/// </summary>
/// <remarks>
/// 🔴 CHECKED BY A VECTORS FILE: tests/Trailox.Agent.Tests/Fixtures/databricks-secret-mask-vectors.json holds each input
///    and the text the mask must turn it into. Change a pattern and its vectors together.
///
/// ⚠ APPLIED IN ORDER. The PEM block goes first (it spans lines), keyword=value last, so a value an earlier pattern already
///   masked is left as it is.
///
/// ⚠ JAVA AND .NET READ THESE THE SAME WAY: no lookbehind, no possessive quantifiers, no named groups, no \b, $1 in a
///   replacement. Spark runs them as Java regexes; the tests run them as .NET regexes.
///
/// ⚠ OVER-MASKING IS THE SAFE DIRECTION. A reference to a secret (dbutils.secrets.get, os.environ, os.getenv) is not a
///   secret, and stays.
///
/// 🔴 NO TWO STARTS SHARE AN OPEN-ENDED RUN. The mask runs on the customer's warehouse over every cell, and a cell can
///    hold 200 KB. A run that any position may start, or that can hold the literal it starts at (eyJ inside
///    [A-Za-z0-9_-], a BEGIN line inside a lazy [\s\S]), is rescanned from every start: quadratic, minutes per cell in
///    Java. So every open-ended run ends the pattern, is bounded, or follows a character it cannot hold (jwt's
///    (^|[^A-Za-z0-9_-]); the PEM body stops at five dashes).
///
/// ⚠ NO UNBOUNDED REPEAT OF A GROUP. Java's regex recurses once per repeat of a group, so a long cell would overflow its
///   stack and fail the SELECT; every group repeat here is bounded. .NET makes some loops atomic where Java backtracks,
///   so the tests' timings are a floor for Java's, not a measure of them.
/// </remarks>
public static class DbxSecretMask
{
    /// <summary>What every secret in a command's text becomes.</summary>
    public const string SecretMarker = "<secret>";

    /// <summary>The patterns, in the order they run. Name, .NET/Java regex, replacement.</summary>
    public static readonly (string Name, string Pattern, string Replacement)[] SecretPatterns =
    {
        ("pem_private_key",   @"-----BEGIN [A-Z ]*PRIVATE KEY(?: BLOCK)?-----[^-]*(?:-(?!----)[^-]*){0,64}-----END [A-Z ]*PRIVATE KEY(?: BLOCK)?-----", SecretMarker),
        // A key cut off before its END line (a truncated cell) is masked to the end of the text.
        ("pem_unterminated",  @"-----BEGIN [A-Z ]*PRIVATE KEY(?: BLOCK)?-----[\s\S]*", SecretMarker),
        // scheme://user:password@host. The password may hold '@' and '/': the last '@' within 256 characters wins.
        // A port followed by a path (host:8080/path@x) is not a password.
        ("url_password",      @"([A-Za-z][A-Za-z0-9+.-]{0,31}://[^/\s:@]{0,256}:)(?![0-9]{1,5}/)[^\s]{1,256}@", "$1" + SecretMarker + "@"),
        ("bearer",            @"(?i)(bearer\s+)[A-Za-z0-9._~+/=-]{8,}", "$1" + SecretMarker),
        // A JWT at the text's start or after a character its runs cannot hold, of any length; or, glued to a word
        // (prefix-eyJ...), with its first part bounded to 256: either way no run of eyJ eyJ ... is rescanned from each eyJ.
        ("jwt",               @"(^|[^A-Za-z0-9_-])eyJ[A-Za-z0-9_-]{8,}\.[A-Za-z0-9_-]{8,}\.[A-Za-z0-9_-]{8,}|eyJ[A-Za-z0-9_-]{8,256}\.[A-Za-z0-9_-]{8,}\.[A-Za-z0-9_-]{8,}", "$1" + SecretMarker),
        ("databricks_token",  @"dapi[0-9a-fA-F]{16,}(-[0-9]+)?", SecretMarker),
        ("aws_key_id",        @"(AKIA|ASIA)[0-9A-Z]{16}", SecretMarker),
        ("google_api_key",    @"AIza[0-9A-Za-z_-]{30,}", SecretMarker),
        ("slack_token",       @"xox[abposr]-[A-Za-z0-9-]{10,}", SecretMarker),
        ("github_token",      @"(gh[pousr]_[A-Za-z0-9]{30,}|github_pat_[A-Za-z0-9_]{30,})", SecretMarker),
        ("azure_key",         @"(?i)((?:AccountKey|SharedAccessKey)\s*=\s*)[A-Za-z0-9+/=]{20,}", "$1" + SecretMarker),
        ("azure_sas_sig",     @"([?&]sig=)[A-Za-z0-9%+/=]{20,}", "$1" + SecretMarker),
        // A quoted key, then a quoted value: spark.conf.set("fs.s3a.secret.key", "..."), the Azure
        // account key, .option("token", "...") and .option("password", "..."). The key need only
        // CONTAIN one of these words: fs.s3a.secret.key, client.secret and session.token all do.
        // private_key and credentials are the Snowflake and BigQuery connectors' options (pem_private_key,
        // credentials): their values carry no BEGIN line and no dots, so no other pattern sees them.
        ("spark_conf_secret", @"(?i)((?:account\.key|secret|token|password|passwd|pwd|api_key|apikey|private_key|credentials)[A-Za-z0-9._-]{0,64}[""']\s*,\s*[""'])[^""'\r\n]+", "$1" + SecretMarker),
        // SQL OPTIONS (password 'x') or (password "x"), as CREATE CONNECTION takes it; password secret('s', 'k') is a reference.
        ("sql_option_secret", @"(?i)((?:password|passwd|pwd|client_secret|secret|token|api_key)\s+)(?:'[^'\r\n]*'|""[^""\r\n]*"")", "$1" + SecretMarker),
        // name = value, name: value, "name": value and os.environ["NAME"] = value. A triple-quoted
        // value goes first, whole, to the end of the text when it is cut off: `"[^"]*"` alone takes
        // only its opening "" and leaves the secret after it.
        // The word may end a dotted name (fs.s3a.secret.key = ..., SET fs.azure.account.key.<account>.dfs.core
        // .windows.net=...), and dotted parts may follow it; a word that only starts a name (tokenizer) is not one.
        ("keyword_value",     @"(?i)((?:aws_secret_access_key|aws_session_token|client_secret|secret_key|private_key|api_key|apikey|access_token|auth_token|password|passwd|pwd|secret|token|account\.key|credentials)[0-9]{0,4}(?:[_-][A-Za-z0-9]{1,32}){0,4}(?:\.[A-Za-z0-9_-]{1,64}){0,6}[""']?\]?\s*(?:={2,3}(?!=)|:=|->|=>|[:=](?![=>]))\s*)(?!dbutils\.secrets\.get|os\.environ|os\.getenv|[""']?<secret>)((?:[A-Za-z_][A-Za-z0-9_]{0,8}\(?)?(?:""""""[\s\S]*?(?:""""""|\z)|'''[\s\S]*?(?:'''|\z)|""[^""\r\n]*""|'[^'\r\n]*')|[^\s,;)'""]+)", "$1" + SecretMarker),
    };

    /// <summary>The mask as Spark SQL: one regexp_replace per pattern, the first innermost, each pattern a Spark literal.</summary>
    public static string MaskExpr(string textExpr) =>
        SecretPatterns.Aggregate(textExpr, (expr, p) =>
            $"regexp_replace({expr}, {DbxRawSelects.Lit(p.Pattern)}, {DbxRawSelects.Lit(p.Replacement)})");
}
