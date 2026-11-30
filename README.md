# FinancialMicroservices

Import a fictional monthly financial ledger over HTTP, inspect the result for every CSV row, then safely repeat the import. Two .NET programs keep the original process boundary. `Ingestor.Worker` reads the file and sends it once. `Receiver.Api` validates the request and owns the SQLite ledger. The shared project holds the wire records and month format.

## Run the demo

Use the [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0). Build both programs, then start the API in a terminal.

```sh
dotnet restore FinancialMicroservices.sln --locked-mode
dotnet build FinancialMicroservices.sln -c Release --no-restore
dotnet run --project src/Receiver.Api -c Release --no-build
```

In a second terminal, import the included fictional data.

```sh
dotnet run --project src/Ingestor.Worker -c Release --no-build -- \
  samples/monthly.csv http://127.0.0.1:5080/api/financial-data
curl -fsS 'http://127.0.0.1:5080/api/financial-data?tenantId=101'
```

The sample records two inserts, one duplicate, one conflict and three invalid rows. The worker prints the receipt and exits with code `2` because the completed import contains row issues. Run the same worker command again to receive the original receipt. Pass its `importKey` to `GET /api/imports/{key}` to read it after restarting the API.

The API defaults to `127.0.0.1:5080` and creates `.local/financial.sqlite3` in the working directory. Use `-- --port 5081 --db /path/to/disposable.sqlite3` with `dotnet run` to start a separate local ledger. The demo expects synthetic inputs and exposes no remote listener.

## Import behavior

| Row outcome | Meaning |
| --- | --- |
| `inserted` | The first valid record for that tenant and month is committed. |
| `duplicate` | A record for that tenant and month already has the same amounts. |
| `conflict` | The stored amounts differ. The earlier record stays in the ledger. |
| `invalid` | The row has a stable validation reason and no ledger record. |

The CSV uses UTF-8, the exact header in the sample, and one physical line per row. Tenant IDs are positive integers. Periods use `MM.yyyy` and must be current or past. Amounts use a decimal point, at most two fractional digits, and no grouping separators. The demo's accounting rule requires nonnegative revenue and expenses, with expenses at or below revenue. SQLite stores integer cents and a normalized `yyyy-MM` month. Files are capped at 256 KiB and 500 data rows. CSV source line numbers appear in the receipt.

The worker derives the import key from the file bytes. The API also hashes the submitted row contract. The same key and rows return the saved receipt. Reusing a key with changed rows returns HTTP `409`. Resubmitting an unchanged file after a lost response is safe. A new key still obeys the database's unique tenant and month constraint. A SQLite write transaction commits accepted rows and receipt together. A failed database write rolls back both.

The worker exits with code `0` for a receipt with no invalid or conflicting rows, `2` for a receipt containing row issues, and `1` when the import cannot be confirmed. Read routes are local and limited to 500 records per request.

## Verification

Python 3.9 or newer runs the standard-library integration suite against the Release build. It launches the actual API with an ephemeral loopback port and a disposable SQLite database. It also invokes the compiled importer as a separate process.

```sh
python3 tests/integration.py
```

The suite checks the CSV results and receipt after restart, races identical requests and conflicting records, and injects a database write failure to verify that neither accepted rows nor a receipt survive it.

The project derives from the original FinancialMicroservices archive and is licensed under Apache 2.0. See [dependency notices](THIRD_PARTY.md).
