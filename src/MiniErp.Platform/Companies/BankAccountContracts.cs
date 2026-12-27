namespace MiniErp.Platform.Companies;

// Request and response shapes of /api/platform/company/bank-accounts. Nullable request fields let validation report a
// missing value as a field error instead of a deserialisation failure.

/// <summary>For both creating and changing an account.</summary>
internal sealed record BankAccountRequest(string? BankName, string? AccountNo);

internal sealed record BankAccountResponse(
    Guid Id, string BankName, string AccountNo, bool IsMain, DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt)
{
    public static BankAccountResponse From(BankAccount account) => new(
        account.Id,
        account.BankName,
        SerbianBankAccountNo.Format(account.AccountNo),
        account.IsMain,
        account.CreatedAt,
        account.UpdatedAt);
}

internal sealed record BankAccountList(IReadOnlyList<BankAccountResponse> BankAccounts);

/// <summary>The fields of an account, already validated: the name trimmed, the number as 18 digits.</summary>
internal sealed record BankAccountDetails(string BankName, string AccountNo);

/// <summary>Field rules for a bank account. Errors are keyed by field name for a 400 validation problem.</summary>
internal static class BankAccountValidation
{
    /// <summary>The details are null when there are errors.</summary>
    public static (BankAccountDetails? Details, Dictionary<string, string[]> Errors) Validate(BankAccountRequest request)
    {
        var errors = new Dictionary<string, string[]>();

        var bankName = request.BankName?.Trim();
        if (string.IsNullOrEmpty(bankName))
        {
            errors["bankName"] = ["Bank name is required."];
        }
        else if (bankName.Length > BankAccount.MaxBankNameLength)
        {
            errors["bankName"] = [$"Bank name must be at most {BankAccount.MaxBankNameLength} characters."];
        }

        var accountNo = SerbianBankAccountNo.Parse(request.AccountNo?.Trim());
        if (accountNo is null)
        {
            errors["accountNo"] = ["Account number must be 18 digits, or like 840-714112843-10, with a valid control number (BR-21)."];
        }

        return errors.Count > 0 ? (null, errors) : (new BankAccountDetails(bankName!, accountNo!), errors);
    }
}
