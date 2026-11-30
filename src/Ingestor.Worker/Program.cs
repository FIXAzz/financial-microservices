using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Ingestor.Worker.Application.Csv;
using Shared.FinancialData;

if (args.Length != 2 ||
    !Uri.TryCreate(args[1], UriKind.Absolute, out var endpoint) ||
    endpoint.Scheme != Uri.UriSchemeHttp || !endpoint.IsLoopback || endpoint.UserInfo.Length != 0)
{
    Console.Error.WriteLine("Usage: Ingestor.Worker <file.csv> <http://127.0.0.1:5080/api/financial-data>");
    return 1;
}

ImportRequest request;
try
{
    request = CsvReaderService.Read(args[0]);
}
catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or FormatException or DecoderFallbackException)
{
    Console.Error.WriteLine(ex is FormatException ? ex.Message : "Could not read the file as UTF-8 CSV.");
    return 1;
}

try
{
    using var transport = new SocketsHttpHandler { UseProxy = false, AllowAutoRedirect = false };
    using var client = new HttpClient(transport) { Timeout = TimeSpan.FromSeconds(15) };
    using var response = await client.PostAsJsonAsync(endpoint, request, ImportJson.Options);
    if (!response.IsSuccessStatusCode)
    {
        Console.Error.WriteLine($"The API returned HTTP {(int)response.StatusCode}. Import key: {request.ImportKey}");
        return 1;
    }

    var receipt = await response.Content.ReadFromJsonAsync<ImportReceipt>(ImportJson.Options);
    if (receipt is null || receipt.ImportKey != request.ImportKey)
    {
        Console.Error.WriteLine("The API did not return the expected import receipt.");
        return 1;
    }

    var display = new JsonSerializerOptions(ImportJson.Options) { WriteIndented = true };
    Console.WriteLine(JsonSerializer.Serialize(receipt, display));
    return receipt.Counts.Invalid + receipt.Counts.Conflict == 0 ? 0 : 2;
}
catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or JsonException)
{
    Console.Error.WriteLine($"The import could not be confirmed. Retry the same file. Import key: {request.ImportKey}");
    return 1;
}
