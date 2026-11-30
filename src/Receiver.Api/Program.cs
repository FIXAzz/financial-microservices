using System.Net;
using Microsoft.Data.Sqlite;
using Receiver.Api.Infrastructure.Persistence;
using Shared.FinancialData;

var builder = WebApplication.CreateBuilder(args);
var port = builder.Configuration.GetValue<int?>("port") ?? 5080;
if (port is < 0 or > 65535)
    throw new ArgumentOutOfRangeException(nameof(port), "Use a TCP port between 0 and 65535.");
var databasePath = Path.GetFullPath(builder.Configuration["db"] ?? Path.Combine(".local", "financial.sqlite3"));
Directory.CreateDirectory(Path.GetDirectoryName(databasePath)!);

builder.Configuration["AllowedHosts"] = "127.0.0.1;localhost";
builder.WebHost.ConfigureKestrel(options =>
{
    options.Listen(IPAddress.Loopback, port);
    options.Limits.MaxRequestBodySize = ImportLimits.MaxRequestBytes;
});
builder.Services.AddProblemDetails();

var store = new FinancialStore(databasePath);
store.Initialize();

var app = builder.Build();
app.UseExceptionHandler();
app.Use(async (context, next) =>
{
    context.Response.Headers.CacheControl = "no-store";
    await next();
});

app.MapGet("/health", () => Results.Ok(new { status = "ok" }));

app.MapPost("/api/financial-data", (ImportRequest request, HttpContext context, ILogger<Program> logger) =>
{
    if (!ValidKey(request.ImportKey))
        return Results.BadRequest(new { error = "invalid_import_key" });
    if (request.Rows is not { Count: > 0 and <= ImportLimits.MaxRows } rows ||
        rows.Any(row => row is null || row.RowNumber < 2) ||
        rows.Select(row => row!.RowNumber).Distinct().Count() != rows.Count)
        return Results.BadRequest(new { error = "expected_unique_row_numbers_and_one_to_500_rows" });

    var key = request.ImportKey!;
    try
    {
        var load = store.Import(key, rows.Select(row => row!).ToArray(), TimeProvider.System.GetUtcNow());
        if (load.ReceiptJson is null)
            return Results.Conflict(new { error = "import_key_already_used_with_different_rows" });
        context.Response.Headers.Location = $"/api/imports/{key}";
        context.Response.Headers["X-Import-Replay"] = load.Replay ? "true" : "false";
        return Results.Text(load.ReceiptJson, "application/json", statusCode: load.Replay ? 200 : 201);
    }
    catch (SqliteException ex)
    {
        logger.LogError("SQLite import failed with error code {ErrorCode}.", ex.SqliteErrorCode);
        if (ex.SqliteErrorCode is 5 or 6)
        {
            context.Response.Headers.RetryAfter = "1";
            return Results.Problem(statusCode: 503, title: "Ledger busy. Retry with the same import key.");
        }

        return Results.Problem(statusCode: 500, title: "Import could not be committed.");
    }
});

app.MapGet("/api/imports/{key}", (string key) =>
{
    if (!ValidKey(key))
        return Results.BadRequest(new { error = "invalid_import_key" });
    var json = store.GetReceipt(key);
    return json is null
        ? Results.NotFound(new { error = "import_not_found" })
        : Results.Text(json, "application/json");
});

app.MapGet("/api/financial-data", (int? tenantId, int? limit) =>
{
    if (tenantId is <= 0 || limit is < 1 or > 500)
        return Results.BadRequest(new { error = "invalid_tenant_or_limit" });
    return Results.Ok(store.ListRecords(tenantId, limit ?? 100));
});

await app.StartAsync();
Console.WriteLine($"API_READY {app.Urls.Single()}");
await app.WaitForShutdownAsync();

static bool ValidKey(string? value) =>
    value is { Length: > 0 and <= 128 } &&
    value.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.');
