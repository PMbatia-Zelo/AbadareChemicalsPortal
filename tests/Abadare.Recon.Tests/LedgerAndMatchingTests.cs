using Abadare.Recon.Core.Journals;
using Abadare.Recon.Core.Ledger;
using Abadare.Recon.Core.Matching;

namespace Abadare.Recon.Tests;

public class LedgerAndMatchingTests
{
    private static List<string[]> Fixture(string name) =>
        SheetReader.Read(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Fixtures", name)), name);

    private static (List<Party> parties, List<OpenDoc> docs) Sample()
    {
        var r = LedgerImport.Parse(Fixture("cle-sample.csv"), LedgerKind.Customer);
        var parties = r.Rows.GroupBy(x => x.PartyNo).Select(g => new Party(g.Key, g.First().PartyName)).ToList();
        var docs = r.Rows.Select(x => new OpenDoc(x.PartyNo, x.DocumentType, x.DocumentNo, x.PostingDate, x.DueDate, x.RemainingAmount, x.ExternalDocumentNo)).ToList();
        return (parties, docs);
    }

    [Fact]
    public void Customer_ledger_export_keeps_open_entries_only()
    {
        var r = LedgerImport.Parse(Fixture("cle-sample.csv"));
        Assert.Equal(LedgerKind.Customer, r.Kind);
        Assert.Equal(4, r.Rows.Count);
        Assert.Equal(1, r.SkippedClosed);
        var inv = r.Rows.First(x => x.DocumentNo == "SI-1005");
        Assert.Equal(4000m, inv.RemainingAmount);
        Assert.Equal(10000m, inv.Amount);
        Assert.Equal(new DateOnly(2026, 11, 5), inv.PostingDate);
        Assert.Equal(new DateOnly(2026, 12, 5), inv.DueDate);
        Assert.Equal("LPO-55", r.Rows[0].ExternalDocumentNo);
    }

    [Fact]
    public void Excel_export_is_read_with_dates_and_numbers()
    {
        var bytes = Abadare.Recon.Core.Export.XlsxWriter.Write("Vendor Ledger Entries",
            new[] { "Posting Date", "Document Type", "Document No.", "Vendor No.", "Vendor Name", "Currency Code", "Amount", "Remaining Amount" },
            new List<IReadOnlyList<object?>> { new object?[] { new DateOnly(2026, 11, 3), "Invoice", "PI-0042", "V0007", "ACME CHEMICALS FZE", "USD", -1200.5m, -700.25m } });
        var r = LedgerImport.Parse(SheetReader.Read(bytes, "vle.xlsx"), LedgerKind.Vendor);
        var row = Assert.Single(r.Rows);
        Assert.Equal(new DateOnly(2026, 11, 3), row.PostingDate);
        Assert.Equal(-700.25m, row.RemainingAmount);
        Assert.Equal("USD", row.CurrencyCode);
        Assert.Equal("ACME CHEMICALS FZE", row.PartyName);
    }

    [Fact]
    public void Vendor_export_is_refused_when_a_customer_ledger_is_expected()
    {
        var rows = new List<string[]> { new[] { "Posting Date", "Document No.", "Vendor No.", "Remaining Amount" }, new[] { "2026-11-01", "PI-1", "V001", "-500" } };
        Assert.Throws<FormatException>(() => LedgerImport.Parse(rows, LedgerKind.Customer));
        Assert.Equal(LedgerKind.Vendor, LedgerImport.Parse(rows).Kind);
    }

    [Fact]
    public void Reference_that_is_a_customer_number_applies_oldest_invoices_first()
    {
        var (parties, docs) = Sample();
        var s = ReceiptMatcher.Suggest(27000m, "c0010", "UKX1~c0010~254712345678~MPESAC2B~JOHN", "254712345678", "JOHN", parties, docs, []);
        Assert.Equal("C0010", s.PartyNo);
        Assert.Equal(MatchBasis.PartyNo, s.Basis);
        Assert.Equal(new[] { "SI-1001", "SI-1005" }, s.Applications.Select(a => a.DocNo));
        Assert.Equal(25000m, s.Applications[0].Amount);
        Assert.Equal(2000m, s.Applications[1].Amount);
        Assert.Equal(0m, s.OnAccount);
    }

    [Fact]
    public void Reference_that_is_an_invoice_number_applies_that_invoice_first()
    {
        var (parties, docs) = Sample();
        var s = ReceiptMatcher.Suggest(6000m, "SI-1005", null, null, null, parties, docs, []);
        Assert.Equal("C0010", s.PartyNo);
        Assert.Equal(MatchBasis.InvoiceNo, s.Basis);
        Assert.Equal("SI-1005", s.Applications[0].DocNo);
        Assert.Equal(4000m, s.Applications[0].Amount);
        Assert.Equal("SI-1001", s.Applications[1].DocNo);
        Assert.Equal(2000m, s.Applications[1].Amount);
    }

    [Fact]
    public void External_document_number_finds_the_invoice()
    {
        var (parties, docs) = Sample();
        var s = ReceiptMatcher.Suggest(25000m, "LPO-55", null, null, null, parties, docs, []);
        Assert.Equal(MatchBasis.InvoiceNo, s.Basis);
        Assert.Equal("SI-1001", Assert.Single(s.Applications).DocNo);
    }

    [Fact]
    public void Learned_phone_finds_the_customer_and_overpayment_goes_on_account()
    {
        var (parties, docs) = Sample();
        var links = new List<PayerLink> { new(ReceiptMatcher.PhoneKey("0712 345 678")!, "C0020") };
        var s = ReceiptMatcher.Suggest(10000m, "pay", "UKX2~pay~254712345678~MPESAC2B~MARY W", "254712345678", "MARY W", parties, docs, links);
        Assert.Equal("C0020", s.PartyNo);
        Assert.Equal(MatchBasis.LearnedPayer, s.Basis);
        Assert.Equal(8500m, Assert.Single(s.Applications).Amount); // the payment (credit) entry is not an invoice
        Assert.Equal(1500m, s.OnAccount);
    }

    [Fact]
    public void Payer_name_equal_to_a_customer_name_is_suggested_and_unknown_payer_is_not()
    {
        var (parties, docs) = Sample();
        Assert.Equal("C0020", ReceiptMatcher.Suggest(100m, "x", null, null, "Nyeri Farmers Store", parties, docs, []).PartyNo);
        var none = ReceiptMatcher.Suggest(100m, "abc", "something", null, "UNKNOWN PERSON", parties, docs, []);
        Assert.Null(none.PartyNo);
        Assert.Equal(MatchBasis.None, none.Basis);
        Assert.Equal(100m, none.OnAccount);
    }

    [Fact]
    public void Receipt_journal_has_one_line_per_invoice_plus_on_account_with_customer_negative()
    {
        var lines = JournalBuilder.ReceiptLines(new DateOnly(2026, 12, 7), "UKX1", "C0010", "C0010", "UKX1 · JOHN · KIRINYAGA",
            [("Invoice", "SI-1001", 25000m), ("Invoice", "SI-1005", 2000m)], 500m, "", null, "Bank Account", "BANK001").ToList();
        Assert.Equal(3, lines.Count);
        Assert.All(lines, l => Assert.Equal("Customer", l.AccountType));
        Assert.Equal(-27500m, lines.Sum(l => l.Amount));
        Assert.Equal("SI-1005", lines[1].AppliesToDocNo);
        Assert.Equal("", lines[2].AppliesToDocNo);
        var rows = JournalBuilder.Rows("CASHRCPT", "JANE", lines).ToList();
        Assert.Equal(10000, rows[0][2]);
        Assert.Equal(30000, rows[2][2]);
        Assert.Equal(-25000m, rows[0][11]);
        Assert.Equal(-25000m, rows[0][12]); // KES: Amount (LCY) = Amount
    }

    [Fact]
    public void Usd_payment_uses_the_day_rate_for_amount_lcy()
    {
        var l = Assert.Single(JournalBuilder.VendorPaymentLines(new DateOnly(2026, 12, 7), "FT123", "", "V001", "Supplier",
            [("Invoice", "PI-7", 1000m)], 0m, "USD", 129.5m, "Bank Account", "BANK-USD"));
        Assert.Equal(1000m, l.Amount);
        Assert.Equal(129500m, l.AmountLcy);
        Assert.Equal("USD", l.CurrencyCode);
        Assert.Null(JournalBuilder.Lcy(10m, "USD", null));
    }

    [Fact]
    public void Allocate_ignores_credit_entries_and_stops_when_amount_is_used()
    {
        var docs = new List<OpenDoc>
        {
            new("V1", "Invoice", "PI-2", new DateOnly(2026, 11, 2), null, 300m),
            new("V1", "Invoice", "PI-1", new DateOnly(2026, 11, 1), null, 200m),
            new("V1", "Credit Memo", "CM-1", new DateOnly(2026, 10, 1), null, 50m)
        };
        var (apps, rest) = ReceiptMatcher.Allocate(250m, docs);
        Assert.Equal(new[] { "PI-1", "PI-2" }, apps.Select(a => a.DocNo));
        Assert.Equal(50m, apps[1].Amount);
        Assert.Equal(0m, rest);
    }
}
