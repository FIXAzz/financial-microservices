using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Receiver.Api.Application;
using Shared.FinancialData;

namespace Receiver.Api.Infrastructure.Persistence;

internal sealed record ImportResult(string? ReceiptJson, bool Replay = false);

internal sealed class FinancialStore(string databasePath)
{
    private readonly string connectionString = new SqliteConnectionStringBuilder
    {
        DataSource = databasePath,
        ForeignKeys = true,
        DefaultTimeout = 5,
    }.ToString();

    public void Initialize()
    {
        using var connection = Open();
        using var journal = connection.CreateCommand();
        journal.CommandText = "PRAGMA journal_mode = WAL;";
        if (journal.ExecuteScalar() is not string journalMode || journalMode != "wal")
            throw new InvalidOperationException("The SQLite ledger requires WAL mode.");

        using var transaction = connection.BeginTransaction(deferred: false);
        using var version = connection.CreateCommand();
        version.Transaction = transaction;
        version.CommandText = "PRAGMA user_version;";
        var schemaVersion = (long)version.ExecuteScalar()!;
        if (schemaVersion == 0)
        {
            using var schema = connection.CreateCommand();
            schema.Transaction = transaction;
            schema.CommandText = Schema;
            schema.ExecuteNonQuery();
        }
        else if (schemaVersion != 1)
        {
            throw new InvalidOperationException("Unsupported SQLite ledger schema version.");
        }

        transaction.Commit();
    }

    public ImportResult Import(string key, FinancialRecordDto[] rows, DateTimeOffset now)
    {
        var digest = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(rows, ImportJson.Options)));
        using var connection = Open();
        using var transaction = connection.BeginTransaction(deferred: false);
        using (var existing = connection.CreateCommand())
        {
            existing.Transaction = transaction;
            existing.CommandText = "SELECT request_sha256, receipt_json FROM imports WHERE import_key = $key;";
            existing.Parameters.AddWithValue("$key", key);
            using var reader = existing.ExecuteReader();
            if (reader.Read())
                return reader.GetString(0) == digest ? new(reader.GetString(1), Replay: true) : new(null);
        }

        var outcomes = new List<RowOutcome>(rows.Length);
        foreach (var row in rows)
        {
            var (record, error) = FinancialRowValidator.Validate(row, now);
            outcomes.Add(record is null
                ? new(row.RowNumber, "invalid", error)
                : SaveRow(connection, transaction, key, row.RowNumber, record));
        }

        var counts = new ImportCounts(
            outcomes.Count(row => row.Status == "inserted"),
            outcomes.Count(row => row.Status == "duplicate"),
            outcomes.Count(row => row.Status == "conflict"),
            outcomes.Count(row => row.Status == "invalid"));
        var receipt = new ImportReceipt(key, now, counts, outcomes);
        var json = JsonSerializer.Serialize(receipt, ImportJson.Options);
        using var saveReceipt = connection.CreateCommand();
        saveReceipt.Transaction = transaction;
        saveReceipt.CommandText = """
            INSERT INTO imports (import_key, request_sha256, receipt_json)
            VALUES ($key, $digest, $json);
            """;
        saveReceipt.Parameters.AddWithValue("$key", key);
        saveReceipt.Parameters.AddWithValue("$digest", digest);
        saveReceipt.Parameters.AddWithValue("$json", json);
        saveReceipt.ExecuteNonQuery();
        transaction.Commit();
        return new(json);
    }

    private static RowOutcome SaveRow(
        SqliteConnection connection, SqliteTransaction transaction, string key, int rowNumber, ValidatedRow row)
    {
        using var insert = connection.CreateCommand();
        insert.Transaction = transaction;
        insert.CommandText = """
            INSERT INTO monthly_records (tenant_id, period, revenue_cents, expenses_cents, source_import_key)
            VALUES ($tenant, $period, $revenue, $expenses, $key)
            ON CONFLICT (tenant_id, period) DO NOTHING;
            """;
        insert.Parameters.AddWithValue("$tenant", row.TenantId);
        insert.Parameters.AddWithValue("$period", row.Period);
        insert.Parameters.AddWithValue("$revenue", row.RevenueCents);
        insert.Parameters.AddWithValue("$expenses", row.ExpensesCents);
        insert.Parameters.AddWithValue("$key", key);
        if (insert.ExecuteNonQuery() == 1)
            return new(rowNumber, "inserted");

        using var lookup = connection.CreateCommand();
        lookup.Transaction = transaction;
        lookup.CommandText = """
            SELECT revenue_cents, expenses_cents FROM monthly_records
            WHERE tenant_id = $tenant AND period = $period;
            """;
        lookup.Parameters.AddWithValue("$tenant", row.TenantId);
        lookup.Parameters.AddWithValue("$period", row.Period);
        using var reader = lookup.ExecuteReader();
        if (!reader.Read())
            throw new InvalidOperationException("The conflicting financial record could not be loaded.");
        return reader.GetInt64(0) == row.RevenueCents && reader.GetInt64(1) == row.ExpensesCents
            ? new(rowNumber, "duplicate")
            : new(rowNumber, "conflict", "different_amounts_for_tenant_period");
    }

    public string? GetReceipt(string key)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT receipt_json FROM imports WHERE import_key = $key;";
        command.Parameters.AddWithValue("$key", key);
        return command.ExecuteScalar() as string;
    }

    public IReadOnlyList<MonthlyRecord> ListRecords(int? tenantId, int limit)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT tenant_id, period, revenue_cents, expenses_cents, source_import_key
            FROM monthly_records
            WHERE $tenant IS NULL OR tenant_id = $tenant
            ORDER BY period DESC, tenant_id
            LIMIT $limit;
            """;
        command.Parameters.AddWithValue("$tenant", tenantId.HasValue ? tenantId.Value : DBNull.Value);
        command.Parameters.AddWithValue("$limit", limit);
        var rows = new List<MonthlyRecord>();
        using var reader = command.ExecuteReader();
        while (reader.Read())
            rows.Add(new(reader.GetInt32(0), reader.GetString(1), reader.GetInt64(2), reader.GetInt64(3), reader.GetString(4)));
        return rows;
    }

    private SqliteConnection Open()
    {
        var connection = new SqliteConnection(connectionString);
        try
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "PRAGMA synchronous = FULL;";
            command.ExecuteNonQuery();
            return connection;
        }
        catch
        {
            connection.Dispose();
            throw;
        }
    }

    private const string Schema = """
        CREATE TABLE imports (
            import_key TEXT PRIMARY KEY,
            request_sha256 TEXT NOT NULL,
            receipt_json TEXT NOT NULL
        ) STRICT;

        CREATE TABLE monthly_records (
            tenant_id INTEGER NOT NULL CHECK (tenant_id > 0),
            period TEXT NOT NULL CHECK (length(period) = 7),
            revenue_cents INTEGER NOT NULL CHECK (revenue_cents >= 0),
            expenses_cents INTEGER NOT NULL CHECK (expenses_cents >= 0 AND expenses_cents <= revenue_cents),
            source_import_key TEXT NOT NULL REFERENCES imports(import_key) DEFERRABLE INITIALLY DEFERRED,
            PRIMARY KEY (tenant_id, period)
        ) STRICT;

        CREATE INDEX monthly_records_by_period ON monthly_records (period DESC, tenant_id);
        PRAGMA user_version = 1;
        """;
}
