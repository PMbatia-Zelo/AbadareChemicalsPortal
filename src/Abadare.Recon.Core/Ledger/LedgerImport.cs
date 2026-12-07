using System.Globalization;
using Abadare.Recon.Core.Statements;

namespace Abadare.Recon.Core.Ledger;

/// <summary>Customer (C) or vendor (V) ledger.</summary>
public enum LedgerKind { Customer, Vendor }

/// <summary>One open entry from a Business Central Customer or Vendor Ledger Entries export.</summary>
public sealed class LedgerRow
{
    public int? EntryNo { get; set; }
    public DateOnly PostingDate { get; set; }
    public DateOnly? DueDate { get; set; }
    public string DocumentType { get; set; } = "";
    public string DocumentNo { get; set; } = "";
    public string? ExternalDocumentNo { get; set; }
    public string PartyNo { get; set; } = "";
    public string PartyName { get; set; } = "";
    public string? Description { get; set; }
    /// <summary>Blank = local currency (KES).</summary>
    public string CurrencyCode { get; set; } = "";
    public decimal Amount { get; set; }
    public decimal RemainingAmount { get; set; }
    public bool Open { get; set; } = true;
}

public sealed class LedgerImportResult
{
    public LedgerKind Kind { get; init; }
    public List<LedgerRow> Rows { get; } = [];
    public List<string> Warnings { get; } = [];
    /// <summary>Rows in the file that were closed or fully applied (remaining 0) and so not kept.</summary>
    public int SkippedClosed { get; set; }
}

/// <summary>
/// Reads a BC "Customer Ledger Entries" or "Vendor Ledger Entries" page exported to Excel (or saved as CSV).
/// Columns are found by their headings, so the user's own column layout in BC does not matter, as long as these are shown:
/// Posting Date, Document Type, Document No., Customer No. / Vendor No., Remaining Amount (and ideally Amount,
/// Customer Name / Vendor Name, Due Date, Currency Code, External Document No., Entry No., Open).
/// </summary>
public static class LedgerImport
{
    public static LedgerImportResult Parse(List<string[]> rows, LedgerKind? expected = null)
    {
        var headIndex = rows.FindIndex(r => r.Any(c => Norm(c) == "postingdate") && r.Any(c => Norm(c) is "documentno" or "documentnumber"));
        if (headIndex < 0) throw new FormatException("No heading row with 'Posting Date' and 'Document No.' was found. Export the Customer or Vendor Ledger Entries page with Open in Excel.");
        var head = rows[headIndex].Select(Norm).ToArray();
        int Col(params string[] names) { foreach (var n in names) { var i = Array.IndexOf(head, n); if (i >= 0) return i; } return -1; }

        var cCust = Col("customerno", "customernumber");
        var cVend = Col("vendorno", "vendornumber");
        var kind = cCust >= 0 ? LedgerKind.Customer : cVend >= 0 ? LedgerKind.Vendor
            : throw new FormatException("The file has no 'Customer No.' or 'Vendor No.' column.");
        if (expected is { } e && e != kind)
            throw new FormatException($"This looks like a {kind} ledger export, but a {e} ledger was expected.");

        int cParty = kind == LedgerKind.Customer ? cCust : cVend;
        int cName = kind == LedgerKind.Customer ? Col("customername", "name") : Col("vendorname", "name");
        int cDate = Col("postingdate"), cDue = Col("duedate"), cType = Col("documenttype"), cDoc = Col("documentno", "documentnumber"),
            cExt = Col("externaldocumentno", "externaldocumentnumber"), cDesc = Col("description"), cCur = Col("currencycode"),
            cAmt = Col("amount", "originalamount"), cRem = Col("remainingamount"), cEntry = Col("entryno", "entrynumber"), cOpen = Col("open");
        if (cRem < 0) throw new FormatException("The file has no 'Remaining Amount' column. Add it to the page (Personalise) and export again.");

        var result = new LedgerImportResult { Kind = kind };
        for (var r = headIndex + 1; r < rows.Count; r++)
        {
            var row = rows[r];
            string Get(int i) => i >= 0 && i < row.Length ? row[i].Trim() : "";
            var party = Get(cParty); var doc = Get(cDoc);
            if (party == "" || doc == "") continue;
            if (!TryDate(Get(cDate), out var posting)) { result.Warnings.Add($"Row {r + 1}: posting date '{Get(cDate)}' not understood; row skipped."); continue; }
            var remaining = StatementParser.Amount(Get(cRem));
            var open = cOpen < 0 || Get(cOpen).ToUpperInvariant() is "TRUE" or "YES" or "1" or "";
            if (remaining == 0 || !open) { result.SkippedClosed++; continue; }
            result.Rows.Add(new LedgerRow
            {
                EntryNo = int.TryParse(Get(cEntry), NumberStyles.Integer, CultureInfo.InvariantCulture, out var en) ? en : null,
                PostingDate = posting, DueDate = TryDate(Get(cDue), out var due) ? due : null,
                DocumentType = Get(cType), DocumentNo = doc, ExternalDocumentNo = Get(cExt) is { Length: > 0 } x ? x : null,
                PartyNo = party, PartyName = Get(cName), Description = Get(cDesc) is { Length: > 0 } d ? d : null,
                CurrencyCode = Get(cCur).ToUpperInvariant() is "KES" or "LCY" ? "" : Get(cCur).ToUpperInvariant(),
                Amount = cAmt >= 0 ? StatementParser.Amount(Get(cAmt)) : remaining, RemainingAmount = remaining, Open = true
            });
        }
        return result;
    }

    private static string Norm(string s) => new string((s ?? "").ToLowerInvariant().Where(char.IsAsciiLetterOrDigit).ToArray());

    private static readonly string[] DateFormats = ["yyyy-MM-dd", "dd/MM/yyyy", "d/M/yyyy", "dd/MM/yy", "dd-MM-yyyy", "dd.MM.yyyy", "MM/dd/yyyy", "yyyy-MM-ddTHH:mm:ss"];
    public static bool TryDate(string s, out DateOnly d)
    {
        s = (s ?? "").Trim();
        if (s.Length > 10 && s[10] == ' ') s = s[..10];
        if (DateOnly.TryParseExact(s, DateFormats, CultureInfo.InvariantCulture, DateTimeStyles.None, out d)) return true;
        if (double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var oa) && oa is > 30000 and < 80000) { d = DateOnly.FromDateTime(DateTime.FromOADate(oa)); return true; }
        return false;
    }
}
