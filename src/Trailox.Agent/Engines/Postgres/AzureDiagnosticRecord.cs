using System.Globalization;
using System.Text.Json;

namespace Trailox.Agent.Engines.Postgres;

/// <summary>
/// One record of a flexible server's <c>PostgreSQLLogs</c> as a diagnostic setting sends it to a storage account or an
/// Event Hub. It is made the <see cref="AzureLogRow"/> Log Analytics would give for it, and through that the line of the
/// server log download, so one parser reads every source.
/// </summary>
/// <remarks>
/// <para>
/// A record is JSON: its <c>time</c>, <c>resourceId</c> and <c>category</c>, and in <c>properties</c> the server's line
/// with its prefix (<c>message</c>) and, when the line has them, <c>statement</c>, <c>detail_log</c>, <c>detail</c> and
/// <c>context</c>. It is the record Log Analytics keeps as a row: the same text and the same fields, record for record,
/// and <c>time</c> is the line's own time to the millisecond, as <c>TimeGenerated</c> is (measured, a storage account
/// against Log Analytics over several hours).
/// </para>
/// <para>
/// Only the server's own <c>PostgreSQLLogs</c> are read. A container or a hub can carry other servers' records (a
/// replica's own setting can send to the same place) and other categories (<c>PostgreSQLFlexSessions</c>).
/// </para>
/// </remarks>
public static class AzureDiagnosticRecord
{
    public const string Category = "PostgreSQLLogs";

    /// <summary>
    /// The fields after the text, in the order a Log Analytics row gives them (<see cref="ArmLogAnalyticsQuery.Page"/>):
    /// each the record's property of that name, the SQLSTATE last from <c>sqlerrcode</c> (Log Analytics' <c>SqlErrorCode</c>).
    /// </summary>
    private static readonly (string Field, string Property)[] FieldNames =
    {
        ("detail", "detail"), ("detail_log", "detail_log"), ("context", "context"), ("statement", "statement"),
        (PgAzureLine.SqlState, "sqlerrcode"),
    };

    /// <summary>What a record is to the server read.</summary>
    public enum Kind
    {
        /// <summary>One of the server's PostgreSQLLogs records, made a row.</summary>
        Row,

        /// <summary>Another resource's record, or another category's: not the server's log.</summary>
        Other,

        /// <summary>The server's record, but with no time or no text to make a line of.</summary>
        Unreadable,
    }

    /// <summary>The resource id the server's records carry, as Azure writes it: upper case.</summary>
    public static string ResourceId(string subscription, string resourceGroup, string server) =>
        $"/SUBSCRIPTIONS/{subscription}/RESOURCEGROUPS/{resourceGroup}/PROVIDERS/MICROSOFT.DBFORPOSTGRESQL/FLEXIBLESERVERS/{server}"
            .ToUpperInvariant();

    /// <summary>One record, as JSON. The resource id is compared ignoring case.</summary>
    public static Kind Read(JsonElement record, string resourceId, out AzureLogRow? row)
    {
        row = null;
        if (record.ValueKind != JsonValueKind.Object)
        {
            return Kind.Unreadable;
        }
        if (!string.Equals(Str(record, "resourceId"), resourceId, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(Str(record, "category"), Category, StringComparison.OrdinalIgnoreCase))
        {
            return Kind.Other;
        }
        if (Str(record, "time") is not { } time
            || !DateTimeOffset.TryParse(time, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var at)
            || !record.TryGetProperty("properties", out var properties) || properties.ValueKind != JsonValueKind.Object
            || Str(properties, "message") is not { Length: > 0 } message)
        {
            return Kind.Unreadable;
        }
        row = new AzureLogRow(at.UtcTicks, "", message,
            FieldNames.Select(n => new PgAzureLine.Field(n.Field, Str(properties, n.Property) ?? "")).ToList());
        return Kind.Row;
    }

    /// <summary>One record, as the UTF-8 bytes of one line of a blob.</summary>
    public static Kind Read(ReadOnlyMemory<byte> utf8, string resourceId, out AzureLogRow? row)
    {
        try
        {
            using var doc = JsonDocument.Parse(utf8);
            return Read(doc.RootElement, resourceId, out row);
        }
        catch (JsonException)
        {
            row = null;
            return Kind.Unreadable;
        }
    }

    private static string? Str(JsonElement o, string name) =>
        o.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
}
