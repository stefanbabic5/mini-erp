using System.Globalization;
using MiniErp.Platform.Database;

namespace MiniErp.Platform.Numbering;

/// <summary>
/// One tenant's counter for one kind of document, e.g. customers: <c>CUST-00042</c>. A yearly series has a
/// counter for every year, with the year in the number: <c>INV-26-00042</c>.
/// BC equivalent: No. Series + No. Series Line.
/// </summary>
internal sealed class NumberSeries : ITenantOwned
{
    public const int MinDigits = 3;
    public const int MaxDigits = 10;
    public const int MaxPrefixLength = 10;

    /// <summary>The year of a series that does not start again every year.</summary>
    public const int NoYear = 0;

    // Two digits of the year are in the number, so numbers of two centuries could repeat.
    public const int MinYear = 2000;
    public const int MaxYear = 2099;

    // For EF Core, which materialises rows through this constructor and private setters.
    private NumberSeries()
    {
        Code = string.Empty;
        Prefix = string.Empty;
    }

    public NumberSeries(string code, string prefix, int digits, int year = NoYear)
    {
        Code = code;
        Year = year;
        Prefix = prefix;
        Digits = digits;
        UpdatedAt = DateTimeOffset.UtcNow;
    }

    /// <summary>Set by the tenant interceptor when the row is inserted.</summary>
    public Guid TenantId { get; private set; }

    public string Code { get; private set; }

    /// <summary>The year whose documents this row counts, or <see cref="NoYear"/>.</summary>
    public int Year { get; private set; }

    public string Prefix { get; private set; }

    public int Digits { get; private set; }

    /// <summary>The last number handed out; 0 when none has been.</summary>
    public long LastNo { get; private set; }

    public DateTimeOffset UpdatedAt { get; private set; }

    public string NextNumberPreview => Format(Prefix, Year, Digits, LastNo + 1);

    public void ChangeFormat(string prefix, int digits)
    {
        Prefix = prefix;
        Digits = digits;
        UpdatedAt = DateTimeOffset.UtcNow;
    }

    public static string Format(string prefix, int year, int digits, long number) =>
        prefix
        + (year == NoYear ? string.Empty : (year % 100).ToString("D2", CultureInfo.InvariantCulture) + "-")
        + number.ToString("D" + digits.ToString(CultureInfo.InvariantCulture), CultureInfo.InvariantCulture);
}
