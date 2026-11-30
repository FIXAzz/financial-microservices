using System.Text.Json;

namespace Shared.FinancialData;

public static class ImportLimits
{
    public const int MaxRows = 500;
    public const int MaxCsvBytes = 256 * 1024;
    public const int MaxRequestBytes = 1024 * 1024;
}

public static class ImportJson
{
    public static JsonSerializerOptions Options { get; } = new(JsonSerializerDefaults.Web);
}

public sealed record FinancialRecordDto(
    int RowNumber,
    string? TenantId,
    string? Period,
    string? Revenue,
    string? Expenses,
    bool MalformedCsv = false);

public sealed record ImportRequest(string? ImportKey, IReadOnlyList<FinancialRecordDto?>? Rows);

public sealed record RowOutcome(int RowNumber, string Status, string? Reason = null);

public sealed record ImportCounts(int Inserted, int Duplicate, int Conflict, int Invalid);

public sealed record ImportReceipt(
    string ImportKey,
    DateTimeOffset RecordedAtUtc,
    ImportCounts Counts,
    IReadOnlyList<RowOutcome> Rows);

public sealed record MonthlyRecord(
    int TenantId,
    string Period,
    long RevenueCents,
    long ExpensesCents,
    string SourceImportKey);
