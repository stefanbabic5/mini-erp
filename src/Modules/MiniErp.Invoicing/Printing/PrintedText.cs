using System.Globalization;

namespace MiniErp.Invoicing.Printing;

/// <summary>How numbers and dates are written on every printed document. The separators and the date format come from the language.</summary>
internal static class PrintedText
{
    public static string Amount(decimal amount, NumberFormatInfo numbers) => amount.ToString("#,##0.00", numbers);

    public static string Quantity(decimal quantity, NumberFormatInfo numbers) => quantity.ToString("#,##0.###", numbers);

    public static string Percent(decimal percent, NumberFormatInfo numbers) => percent.ToString("0.##", numbers) + "%";

    public static string Date(DateOnly date, string format) => date.ToString(format, CultureInfo.InvariantCulture);
}
