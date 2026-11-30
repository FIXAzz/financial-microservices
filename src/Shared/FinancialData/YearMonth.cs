using System.Globalization;

namespace Shared.FinancialData;

/// <summary>
/// Value object for month-level periods. Accepts format MM.yyyy and normalizes to yyyy-MM.
/// </summary>
public readonly struct YearMonth : IEquatable<YearMonth>
{
    public int Year { get; }
    public int Month { get; }

    public YearMonth(int year, int month)
    {
        if (month < 1 || month > 12) throw new ArgumentOutOfRangeException(nameof(month));
        if (year < 1 || year > 9999) throw new ArgumentOutOfRangeException(nameof(year));
        Year = year;
        Month = month;
    }

    public static bool TryParse(string? input, out YearMonth ym)
    {
        ym = default;
        if (input is not { Length: 7 } || input[2] != '.') return false;
        // Accept strictly "MM.yyyy"
        if (DateTime.TryParseExact(input, "MM.yyyy", CultureInfo.InvariantCulture, DateTimeStyles.None, out var dt))
        {
            ym = new YearMonth(dt.Year, dt.Month);
            return true;
        }
        return false;
    }

    public DateOnly ToDateOnlyFirstDay() => new DateOnly(Year, Month, 1);
    public override string ToString() => $"{Month:00}.{Year:0000}";

    public bool Equals(YearMonth other) => Year == other.Year && Month == other.Month;
    public override bool Equals(object? obj) => obj is YearMonth other && Equals(other);
    public override int GetHashCode() => HashCode.Combine(Year, Month);
}