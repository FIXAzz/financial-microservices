using System.Security.Cryptography;
using System.Text;
using Microsoft.VisualBasic.FileIO;
using Shared.FinancialData;

namespace Ingestor.Worker.Application.Csv;

internal static class CsvReaderService
{
    private static readonly string[] Header = ["TenantId", "Period", "Revenue", "Expenses"];

    public static ImportRequest Read(string path)
    {
        using var file = File.OpenRead(path);
        var buffer = new byte[ImportLimits.MaxCsvBytes + 1];
        var size = file.ReadAtLeast(buffer, buffer.Length, false);
        if (size > ImportLimits.MaxCsvBytes)
            throw new FormatException("CSV files are limited to 256 KiB.");

        var bytes = buffer.AsSpan(0, size);
        var key = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
        var text = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true).GetString(bytes);
        if (text.StartsWith('\uFEFF'))
            text = text[1..];

        using var input = new StringReader(text);
        if (input.ReadLine() is not { } first || !Header.SequenceEqual(ReadLine(first) ?? []))
            throw new FormatException("CSV header must be TenantId,Period,Revenue,Expenses.");

        var number = 1;
        var rows = new List<FinancialRecordDto?>();
        while (input.ReadLine() is { } line)
        {
            number++;
            if (string.IsNullOrWhiteSpace(line))
                continue;
            if (rows.Count == ImportLimits.MaxRows)
                throw new FormatException("A CSV can have up to 500 data rows.");

            rows.Add(ReadLine(line) is { Length: 4 } values
                ? new(number, values[0], values[1], values[2], values[3])
                : new(number, null, null, null, null, MalformedCsv: true));
        }

        if (rows.Count == 0)
            throw new FormatException("The CSV needs at least one data row.");
        return new(key, rows);
    }

    private static string[]? ReadLine(string line)
    {
        if (line.Length > 4096)
            return null;

        using var csv = new TextFieldParser(new StringReader(line));
        csv.SetDelimiters(",");
        csv.HasFieldsEnclosedInQuotes = true;
        csv.TrimWhiteSpace = true;
        try
        {
            return csv.ReadFields();
        }
        catch (MalformedLineException)
        {
            return null;
        }
    }
}
