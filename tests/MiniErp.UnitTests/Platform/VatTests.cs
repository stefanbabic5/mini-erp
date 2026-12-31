using System.Globalization;
using MiniErp.Platform.Amounts;
using Shouldly;

namespace MiniErp.UnitTests.Platform;

public class VatTests
{
    // Texts, because an attribute cannot hold a decimal.
    [Theory]
    [InlineData("0.004", "0.00")]
    [InlineData("0.005", "0.01")]
    [InlineData("1.115", "1.12")]
    [InlineData("1.125", "1.13")] // Rounding to even, the default of .NET, gives 1.12.
    [InlineData("-1.125", "-1.13")]
    public void BR10_money_is_rounded_half_away_from_zero(string amount, string rounded) =>
        Money.Round(Number(amount)).ShouldBe(Number(rounded));

    [Theory]
    [InlineData("100", "20", "20")]
    [InlineData("0.02", "20", "0.00")]
    [InlineData("0.03", "20", "0.01")]
    [InlineData("0.25", "10", "0.03")]
    [InlineData("99.99", "0", "0")]
    public void BR10_vat_is_rounded_to_two_decimals(string net, string percent, string vat) =>
        Vat.Of(Number(net), Number(percent)).ShouldBe(Number(vat));

    [Fact]
    public void BR10_vat_is_rounded_once_per_rate_not_once_per_line()
    {
        // The VAT of one line is 0.004, which alone would be rounded to nothing.
        var lines = Enumerable.Repeat(new VatLine("Standard", 20m, 0.02m), 3);

        Vat.PerRate(lines).ShouldBe([new VatRateAmounts("Standard", 20m, 0.06m, 0.01m)]);
    }

    [Fact]
    public void BR10_every_rate_is_calculated_on_its_own_with_the_highest_first()
    {
        VatLine[] lines = [new("Exempt", 0m, 50m), new("Reduced", 10m, 0.05m), new("Standard", 20m, 100m), new("Reduced", 10m, 0.10m)];

        Vat.PerRate(lines).ShouldBe(
        [
            new VatRateAmounts("Standard", 20m, 100m, 20m),
            new VatRateAmounts("Reduced", 10m, 0.15m, 0.02m),
            new VatRateAmounts("Exempt", 0m, 50m, 0m),
        ]);
    }

    [Fact]
    public void A_document_without_lines_has_no_vat() => Vat.PerRate([]).ShouldBeEmpty();

    private static decimal Number(string text) => decimal.Parse(text, CultureInfo.InvariantCulture);
}
