using System.Text.RegularExpressions;

namespace MiniErp.Platform.Companies;

/// <summary>
/// The number of a Serbian account in dinars (BR-21): 3 digits of the bank, 13 of the account and 2 of the control
/// number. Stored as 18 digits, shown as 840-0000714112843-10.
/// </summary>
internal static partial class SerbianBankAccountNo
{
    public const int Length = 18;

    /// <summary>
    /// The 18 digits, or null when the number has a wrong form or control number. With dashes the zeros in front of
    /// the middle part may be left out, as they usually are: 840-714112843-10.
    /// </summary>
    public static string? Parse(string? written)
    {
        if (written is null || Pattern().Match(written) is not { Success: true } match)
        {
            return null;
        }

        var bankAndAccount = match.Groups["bank"].Value + match.Groups["account"].Value.PadLeft(13, '0');
        var control = match.Groups["control"].Value;

        // ISO 7064 MOD 97-10: catches every single wrong digit and every two swapped neighbours.
        var expected = 98 - (long.Parse(bankAndAccount) % 97 * 100 % 97);
        return long.Parse(control) == expected ? bankAndAccount + control : null;
    }

    public static string Format(string digits) => $"{digits[..3]}-{digits[3..16]}-{digits[16..]}";

    [GeneratedRegex(@"^((?<bank>[0-9]{3})-(?<account>[0-9]{1,13})-(?<control>[0-9]{2})|(?<bank>[0-9]{3})(?<account>[0-9]{13})(?<control>[0-9]{2}))\z")]
    private static partial Regex Pattern();
}
