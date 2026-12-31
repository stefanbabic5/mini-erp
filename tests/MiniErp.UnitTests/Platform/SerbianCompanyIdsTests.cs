using MiniErp.Platform.Companies;
using Shouldly;

namespace MiniErp.UnitTests.Platform;

public class SerbianCompanyIdsTests
{
    /// <summary>One number for every check digit; the digits were calculated outside of this code.</summary>
    [Theory]
    [InlineData("100000090")]
    [InlineData("100000081")]
    [InlineData("100000032")]
    [InlineData("100000073")]
    [InlineData("100000024")]
    [InlineData("100000065")]
    [InlineData("100000016")]
    [InlineData("100000057")]
    [InlineData("100000008")]
    [InlineData("100000049")]
    public void BR15_a_pib_with_its_check_digit_is_valid(string pib) =>
        SerbianCompanyIds.IsValidTaxId(pib).ShouldBeTrue();

    [Fact]
    public void BR15_a_pib_with_any_single_wrong_digit_is_not_valid()
    {
        const string valid = "123456788";
        SerbianCompanyIds.IsValidTaxId(valid).ShouldBeTrue();

        var wrong =
            from position in Enumerable.Range(0, valid.Length)
            from digit in "0123456789"
            where digit != valid[position]
            select valid[..position] + digit + valid[(position + 1)..];

        wrong.Where(SerbianCompanyIds.IsValidTaxId).ShouldBeEmpty();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("12345678")]
    [InlineData("1234567880")]
    [InlineData("12345678A")]
    [InlineData(" 23456788")]
    [InlineData("\u066723456788")] // An Arabic seven in front: only the check for 0 to 9 refuses it, the check digit fits.
    public void BR15_a_pib_is_nine_digits(string? pib) =>
        SerbianCompanyIds.IsValidTaxId(pib).ShouldBeFalse();

    [Theory]
    [InlineData("12345678", true)]
    [InlineData("1234567", false)]
    [InlineData("123456789", false)]
    [InlineData("1234567A", false)]
    [InlineData(null, false)]
    public void BR15_a_registration_number_is_eight_digits(string? registrationNo, bool isValid) =>
        SerbianCompanyIds.IsValidRegistrationNo(registrationNo).ShouldBe(isValid);
}
