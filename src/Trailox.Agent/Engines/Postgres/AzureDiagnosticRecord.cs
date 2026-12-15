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
        if (Ticks(Str(record, "time")) is not { } ticks
            || !record.TryGetProperty("properties", out var properties) || properties.ValueKind != JsonValueKind.Object
            || Str(properties, "message") is not { Length: > 0 } message)
        {
            return Kind.Unreadable;
        }
        row = new AzureLogRow(ticks, "", message,
            FieldNames.Select(n => new PgAzureLine.Field(n.Field, Str(properties, n.Property) ?? "")).ToList());
        return Kind.Row;
    }

    /// <summary>
    /// What a record not made a row says of itself, from as much of it as there is: the start of one too long to read
    /// whole, or a whole one with no text. Another resource's or category's (<see cref="Kind.Other"/>) when its start
    /// names one; else <see cref="Kind.Unreadable"/>, with its <c>time</c> when that comes before the bytes end. Its
    /// properties are looked at in order, up to the first whose value is cut off: Azure writes <c>time</c>,
    /// <c>resourceId</c> and <c>category</c> first.
    /// </summary>
    public static Kind Head(ReadOnlySpan<byte> utf8, string resourceId, out long? micros)
    {
        micros = null;
        var reader = new Utf8JsonReader(utf8, isFinalBlock: false, state: default);
        try
        {
            if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject)
            {
                return Kind.Unreadable;
            }
            while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
            {
                var name = reader.GetString();
                if (!reader.Read() || (reader.TokenType is JsonTokenType.StartObject or JsonTokenType.StartArray && !reader.TrySkip()))
                {
                    break;
                }
                var value = reader.TokenType == JsonTokenType.String ? reader.GetString() : null;
                switch (name)
                {
                    case "resourceId" when !string.Equals(value, resourceId, StringComparison.OrdinalIgnoreCase):
                    case "category" when !string.Equals(value, Category, StringComparison.OrdinalIgnoreCase):
                        micros = null;
                        return Kind.Other;
                    case "time":
                        micros = Ticks(value) is { } ticks ? (ticks - DateTime.UnixEpoch.Ticks) / 10 : null;
                        break;
                }
            }
        }
        catch (JsonException)
        {
            // Not JSON from there on: what came before it stands.
        }
        return Kind.Unreadable;
    }

    /// <summary>A record's own <c>time</c>, in microseconds: null when it is no object, or has no time that reads.</summary>
    public static long? Micros(JsonElement record) =>
        record.ValueKind == JsonValueKind.Object && Ticks(Str(record, "time")) is { } ticks ? (ticks - DateTime.UnixEpoch.Ticks) / 10 : null;

    /// <summary>A record's <c>time</c> as 100 ns ticks; null for none.</summary>
    private static long? Ticks(string? time) =>
        time != null && DateTimeOffset.TryParse(time, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var at)
            ? at.UtcTicks
            : null;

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
