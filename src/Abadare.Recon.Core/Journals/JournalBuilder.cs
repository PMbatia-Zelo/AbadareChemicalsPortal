namespace Abadare.Recon.Core.Journals;

/// <summary>One journal line to export to Business Central (cash receipt, payment or general journal).</summary>
public sealed record JournalLine(
    DateOnly PostingDate,
    string DocumentType,          // Payment, Refund or blank
    string DocumentNo,
    string AccountType,           // Customer, Vendor, G/L Account, Bank Account
    string AccountNo,
    string Description,
    decimal Amount,               // signed as BC expects on the Account side
    string CurrencyCode,          // blank = KES
    decimal? AmountLcy,
    string BalAccountType,        // Bank Account or G/L Account
    string BalAccountNo,
    string AppliesToDocType,      // Invoice or blank
    string AppliesToDocNo,
    string ExternalDocumentNo,
    string Dim1 = "",
    string Dim2 = "");

/// <summary>
/// Builds the sheet rows Business Central accepts through "Edit in Excel" on the Cash Receipt, Payment and General
/// Journal pages (same column names, so the file can also be pasted into a configuration package).
/// Sign convention (standard BC): receipts are posted with the customer on the Account side and a negative amount,
/// the bank (or petty cash) on the balancing side; supplier payments with the vendor on the Account side and a positive
/// amount; petty cash payments with the expense G/L account or vendor on the Account side and a positive amount.
/// </summary>
public static class JournalBuilder
{
    public static readonly string[] Header =
    [
        "Journal Template Name", "Journal Batch Name", "Line No.", "Posting Date", "Document Type", "Document No.", "External Document No.",
        "Account Type", "Account No.", "Description", "Currency Code", "Amount", "Amount (LCY)", "Bal. Account Type", "Bal. Account No.",
        "Applies-to Doc. Type", "Applies-to Doc. No.", "Shortcut Dimension 1 Code", "Shortcut Dimension 2 Code"
    ];

    public static IEnumerable<IReadOnlyList<object?>> Rows(string template, string batch, IEnumerable<JournalLine> lines)
    {
        var n = 0;
        foreach (var l in lines)
        {
            n += 10000;
            yield return new object?[]
            {
                template, batch, n, l.PostingDate, Blank(l.DocumentType), Cut(l.DocumentNo, 20), Blank(Cut(l.ExternalDocumentNo, 35)),
                l.AccountType, l.AccountNo, Cut(l.Description, 100), Blank(l.CurrencyCode), l.Amount, l.AmountLcy ?? (string.IsNullOrEmpty(l.CurrencyCode) ? l.Amount : (decimal?)null),
                l.BalAccountType, l.BalAccountNo, Blank(l.AppliesToDocType), Blank(Cut(l.AppliesToDocNo, 20)), Blank(l.Dim1), Blank(l.Dim2)
            };
        }
    }

    /// <summary>
    /// A receipt applied to several invoices becomes one journal line per invoice (BC applies one document per line);
    /// any amount left over goes on one more line with no Applies-to (on account).
    /// </summary>
    public static IEnumerable<JournalLine> ReceiptLines(DateOnly date, string docNo, string ext, string customerNo, string description,
        IEnumerable<(string DocType, string DocNo, decimal Amount)> applications, decimal onAccount, string currency, decimal? rate,
        string balType, string balNo, string dim1 = "", string dim2 = "")
    {
        foreach (var a in applications.Where(a => a.Amount != 0))
            yield return new JournalLine(date, "Payment", docNo, "Customer", customerNo, description, -a.Amount, currency, Lcy(-a.Amount, currency, rate),
                balType, balNo, string.IsNullOrEmpty(a.DocType) ? "Invoice" : a.DocType, a.DocNo, ext, dim1, dim2);
        if (onAccount != 0)
            yield return new JournalLine(date, "Payment", docNo, "Customer", customerNo, description, -onAccount, currency, Lcy(-onAccount, currency, rate),
                balType, balNo, "", "", ext, dim1, dim2);
    }

    public static IEnumerable<JournalLine> VendorPaymentLines(DateOnly date, string docNo, string ext, string vendorNo, string description,
        IEnumerable<(string DocType, string DocNo, decimal Amount)> applications, decimal onAccount, string currency, decimal? rate,
        string balType, string balNo, string dim1 = "", string dim2 = "")
    {
        foreach (var a in applications.Where(a => a.Amount != 0))
            yield return new JournalLine(date, "Payment", docNo, "Vendor", vendorNo, description, a.Amount, currency, Lcy(a.Amount, currency, rate),
                balType, balNo, string.IsNullOrEmpty(a.DocType) ? "Invoice" : a.DocType, a.DocNo, ext, dim1, dim2);
        if (onAccount != 0)
            yield return new JournalLine(date, "Payment", docNo, "Vendor", vendorNo, description, onAccount, currency, Lcy(onAccount, currency, rate),
                balType, balNo, "", "", ext, dim1, dim2);
    }

    public static decimal? Lcy(decimal amount, string currency, decimal? rate) =>
        string.IsNullOrEmpty(currency) ? amount : rate is > 0 ? Math.Round(amount * rate.Value, 2, MidpointRounding.AwayFromZero) : null;

    private static string Cut(string? s, int n) => s is null ? "" : s.Length <= n ? s : s[..n];
    private static object? Blank(string? s) => string.IsNullOrEmpty(s) ? null : s;
}
