using Abadare.Recon.Core.Statements;

namespace Abadare.Recon.Tests;

/// <summary>Co-op statement reader (kept from the Demka portal; Abadare banks with Co-op).</summary>
public class ParserTests
{
    private static string Fixture(string name) => File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", name));

    [Fact]
    public void Coop_new_download_with_value_date_and_core_ref_is_read()
    {
        var text = Fixture("coop-2026-26nov.csv");
        Assert.Equal(BankLayout.Coop, StatementParser.Detect(text));
        var r = StatementParser.Parse(text, BankLayout.Coop);
        Assert.Equal(4, r.Lines.Count);
        var till = r.Lines[0]; Assert.Equal("POS63756", till.Ref); Assert.Equal("UK4GK0JRXU", till.DocNo); Assert.Equal(300m, till.MoneyIn);
        var pb = r.Lines[2]; Assert.Equal("1173801", pb.Ref); Assert.Equal("UK4MB0CBLR", pb.DocNo); Assert.Equal(140852m, pb.MoneyIn); Assert.Equal("CB0112940261104", pb.BankRef);
        Assert.Equal(25m, r.Lines[3].MoneyOut);
    }

    [Fact]
    public void Coop_paybill_download_with_value_date_and_channel_ref_is_read()
    {
        // 27 Nov download: Posting Date, Value Date, Narration, Channel REF, … (no Core Ref).
        var text = Fixture("coop-paybill-27nov.csv");
        Assert.Equal(BankLayout.Coop, StatementParser.Detect(text));
        var r = StatementParser.Parse(text, BankLayout.Coop);
        Assert.Equal(4, r.Lines.Count);
        var mp = r.Lines[0]; Assert.Equal("M-Pesa", mp.Channel); Assert.Equal("2373", mp.Ref); Assert.Equal("UKRSW7VE6W", mp.DocNo); Assert.Equal(7770m, mp.MoneyIn); Assert.Equal("UKRSW7VE6W", mp.BankRef);
        Assert.Equal(250000m, r.Lines[1].MoneyOut); Assert.Equal("C780271126054109", r.Lines[1].BankRef);
        Assert.Equal("Cheque paid", r.Lines[2].Channel);
        Assert.Equal(121119m, r.Lines[3].MoneyIn); Assert.Equal("254700000003", r.Lines[3].Phone);
    }

    [Fact]
    public void Coop_reads_paybill_refs_with_swapped_fields_and_tills()
    {
        var text = Fixture("coop-900.csv");
        Assert.Equal(BankLayout.Coop, StatementParser.Detect(text));
        var r = StatementParser.Parse(text, BankLayout.Coop);
        Assert.Contains(r.Lines, l => l.Ref == "1169046" && l.Channel == "M-Pesa");
        Assert.Contains(r.Lines, l => l.Ref == "01148509533900" && l.Phone == "254718426490"); // phone and ref swapped
        Assert.Contains(r.Lines, l => l.Ref == "POS63756" && l.Channel == "M-Pesa till");
        Assert.All(r.Lines, l => Assert.False(string.IsNullOrEmpty(l.DocNo)));
        var again = StatementParser.Parse(text, BankLayout.Coop);
        Assert.Equal(r.Lines.Select(l => l.DedupKey), again.Lines.Select(l => l.DedupKey));
    }
}
