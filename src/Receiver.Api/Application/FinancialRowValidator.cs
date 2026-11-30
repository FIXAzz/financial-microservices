using System.Globalization;
using Shared.FinancialData;

namespace Receiver.Api.Application;

internal sealed record ValidatedRow(int TenantId, string Period, long RevenueCents, long ExpensesCents);

internal static class FinancialRowValidator
{
    private const decimal MaxAmount = 999_999_999_999.99m;

    public static (ValidatedRow? Row, string? Error) Validate(FinancialRecordDto row, DateTimeOffset now)
    {
        if (row.MalformedCsv)
            return (null, "malformed_csv");
        if (!int.TryParse(row.TenantId, NumberStyles.None, CultureInfo.InvariantCulture, out var tenant) || tenant <= 0)
            return (null, "invalid_tenant_id");
        if (!YearMonth.TryParse(row.Period, out var month))
            return (null, "invalid_period");
        var period = month.ToDateOnlyFirstDay();
        if (period > DateOnly.FromDateTime(now.UtcDateTime))
            return (null, "future_period");
        if (!TryAmount(row.Revenue, out var revenue))
            return (null, "invalid_revenue");
        if (!TryAmount(row.Expenses, out var expenses))
            return (null, "invalid_expenses");
        if (expenses > revenue)
            return (null, "expenses_exceed_revenue");

        return (new ValidatedRow(tenant, period.ToString("yyyy-MM", CultureInfo.InvariantCulture), revenue, expenses), null);
    }

    private static bool TryAmount(string? text, out long cents)
    {
        cents = 0;
        if (text is not { Length: > 0 and <= 15 } || !char.IsAsciiDigit(text[0]))
            return false;
        var decimalPoint = text.IndexOf('.');
        if (decimalPoint >= 0 && text.Length - decimalPoint - 1 is not (1 or 2))
            return false;
        if (!char.IsAsciiDigit(text[^1]) ||
            !decimal.TryParse(text, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var value) ||
            value < 0 || value > MaxAmount)
            return false;
        cents = decimal.ToInt64(value * 100m);
        return true;
    }
}
