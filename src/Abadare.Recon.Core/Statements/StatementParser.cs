using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Abadare.Recon.Core.Statements;

/// <summary>Bank statement layouts the portal can read.</summary>
public enum BankLayout { Unknown, Kcb, Coop, IAndM, Equity }

/// <summary>What a statement line is, decided after parsing.</summary>
public enum LineClass
{
    /// <summary>Money in carrying a till / paybill account reference.</summary>
    RouteReference,
    /// <summary>Money in with no reference (cheque deposits, Pesalink, named transfers...).</summary>
    NoReference,
    /// <summary>Money in that was later taken back (reversal or unpaid cheque).</summary>
    Reversed,
    /// <summary>The money-out line that takes back an earlier receipt.</summary>
    Reversal,
    /// <summary>Any other money out (payments, charges, KRA...).</summary>
    MoneyOut
}

public sealed class ParsedLine
{
    public int Index { get; set; }
    public DateOnly Date { get; set; }
    public DateOnly ValueDate { get; set; }
    public string Details { get; set; } = "";
    public decimal MoneyIn { get; set; }
    public decimal MoneyOut { get; set; }
    public string BankRef { get; set; } = "";
    /// <summary>Document No. for BC: M-Pesa / Vooma / Airtel code, cheque number, or the bank reference.</summary>
    public string DocNo { get; set; } = "";
    /// <summary>Till or paybill account reference typed by the payer (maps to a route).</summary>
    public string Ref { get; set; } = "";
    public string Channel { get; set; } = "Other";
    public string Phone { get; set; } = "";
    public string Payer { get; set; } = "";
    public LineClass Class { get; set; }
    /// <summary>Index of the receipt this reversal takes back (or of the reversal that takes this receipt back).</summary>
    public int? PairedIndex { get; set; }

    /// <summary>Stable key used to skip lines already uploaded for the same account.</summary>
    public string DedupKey =>
        string.Join('|', Date.ToString("yyyyMMdd"), DocNo, MoneyIn.ToString("0.00", CultureInfo.InvariantCulture),
            MoneyOut.ToString("0.00", CultureInfo.InvariantCulture), Details.Trim());
}

public sealed class ParseResult
{
    public BankLayout Layout { get; init; }
    public List<ParsedLine> Lines { get; } = [];
    public List<string> Warnings { get; } = [];
    public DateOnly? From => Lines.Count == 0 ? null : Lines.Min(l => l.Date);
    public DateOnly? To => Lines.Count == 0 ? null : Lines.Max(l => l.Date);
}

/// <summary>
/// Reads the bank CSV statements (Co-op for Abadare; KCB, I&amp;M and Equity layouts kept from the Demka portal) from KCB, Co-op, I&amp;M and Equity, finds the till / paybill reference,
/// the payment code (Document No.) and payer on each line, and pairs reversals with the receipts they take back.
/// </summary>
public static partial class StatementParser
{
    public static BankLayout Detect(string text)
    {
        if (KcbHeader().IsMatch(text)) return BankLayout.Kcb;
        if (CoopHeader().IsMatch(text)) return BankLayout.Coop;
        if (text.Contains("Transaction Date,Value date,Description,Transaction Reference", StringComparison.Ordinal)) return BankLayout.IAndM;
        if (text.Contains("EQUITY BANK", StringComparison.Ordinal) || text.Contains("Narrative,Transaction Reference,Customer Reference", StringComparison.Ordinal)) return BankLayout.Equity;
        return BankLayout.Unknown;
    }

    public static ParseResult Parse(string text, BankLayout layout)
    {
        var result = new ParseResult { Layout = layout };
        var rows = Csv(text);
        switch (layout)
        {
            case BankLayout.Kcb: ParseKcb(rows, result); break;
            case BankLayout.Coop: ParseCoop(rows, result); break;
            case BankLayout.IAndM: ParseIm(rows, result); break;
            case BankLayout.Equity: ParseEquity(rows, result); break;
            default: throw new FormatException("Statement layout not recognised. Expected a KCB, Co-op, I&M or Equity CSV.");
        }
        for (var i = 0; i < result.Lines.Count; i++) result.Lines[i].Index = i;
        Classify(result.Lines);
        return result;
    }

    // ---------- KCB ----------
    private static void ParseKcb(List<string[]> rows, ParseResult r)
    {
        foreach (var row in rows.Skip(1))
        {
            if (row.Length < 7 || !TryDate(row[0], "dd.MM.yyyy", out var date)) continue;
            var det = row[2].Trim();
            if (det.StartsWith("BALANCE B/FWD", StringComparison.Ordinal)) continue;
            var l = new ParsedLine
            {
                Date = date, ValueDate = TryDate(row[1], "dd.MM.yyyy", out var vd) ? vd : date, Details = det,
                MoneyIn = Amount(row[4]), MoneyOut = Math.Abs(Amount(row[3])), BankRef = row[6].Trim()
            };
            Match m;
            if ((m = KcbWallet().Match(det)).Success)
            {
                l.Ref = m.Groups[1].Value;
                l.Channel = m.Groups[2].Value switch { "M-PESA" => "M-Pesa", "VOOMA" => "KCB Vooma", _ => "Airtel Money" };
                l.DocNo = m.Groups[3].Value;
                SplitPayer(m.Groups[4].Value, l);
            }
            else if ((m = KcbBillPay().Match(det)).Success) { l.Ref = m.Groups[1].Value; l.Channel = "BillPay"; l.DocNo = l.BankRef; }
            else if ((m = Cheque().Match(det)).Success)
            {
                l.DocNo = m.Groups[1].Value;
                l.Channel = det.StartsWith("Unpaid", StringComparison.Ordinal) ? "Unpaid cheque" : det.StartsWith("Inward", StringComparison.Ordinal) ? "Cheque paid" : "Cheque deposit";
            }
            else if ((m = Pesalink().Match(det)).Success) { l.Channel = "Pesalink"; l.DocNo = m.Groups[1].Value; l.Payer = m.Groups[2].Value.Trim(); }
            else if ((m = AgentDeposit().Match(det)).Success) { l.Channel = "Agent deposit"; l.DocNo = m.Groups[1].Value; }
            else if ((m = Mobi().Match(det)).Success) { l.Channel = "M-Pesa"; l.DocNo = m.Groups[1].Value; l.Payer = m.Groups[2].Value.Trim(); }
            else l.DocNo = l.BankRef;
            r.Lines.Add(l);
        }
    }

    // ---------- Co-op (no account number in the file) ----------
    private static void ParseCoop(List<string[]> rows, ParseResult r)
    {
        // Columns found by heading, so both Co-op downloads read the same way.
        var head = rows.FirstOrDefault(x => x.Length > 0 && x[0].Trim('\ufeff', ' ') == "Posting Date") ?? [];
        int Col(string name, int def) { var i = Array.FindIndex(head, h => string.Equals(h.Trim('\ufeff', ' '), name, StringComparison.OrdinalIgnoreCase)); return i >= 0 ? i : def; }
        int cNar = Col("Narration", 1), cDr = Col("Debit Amount", 2), cCr = Col("Credit Amount", 3), cVal = Col("Value Date", -1), cRef = Col("Core Ref", -1);
        if (cRef < 0) cRef = Col("Channel REF", -1); // paybill download has no Core Ref: the channel reference is the transaction ref
        var need = Math.Max(cNar, Math.Max(cDr, cCr)) + 1;
        foreach (var row in rows.Skip(1))
        {
            if (row.Length < need || !TryDate(row[0], "dd-MM-yyyy", out var date)) continue;
            var nar = row[cNar];
            var l = new ParsedLine { Date = date, ValueDate = cVal >= 0 && TryDate(row[cVal], "dd-MM-yyyy", out var vd) ? vd : date, Details = nar.Trim(), MoneyIn = Amount(row[cCr]), MoneyOut = Amount(row[cDr]),
                BankRef = cRef >= 0 ? row[cRef].Trim() : "" };
            var p = nar.Split('~');
            if (p.Length >= 4 && nar.Contains("MPESAC2B", StringComparison.Ordinal))
            {
                string reference = p[1], phone = p[2];
                if (Regex.IsMatch(p[1], @"^254\d{9}$")) { phone = p[1]; reference = p[2]; }
                l.Ref = reference.Trim(); l.Channel = "M-Pesa"; l.DocNo = p[0].Trim(); l.Phone = phone.Trim(); l.Payer = p[^1].Trim();
            }
            else if (p.Length >= 4 && Regex.IsMatch(p[3].Trim(), @"^POS\d+$"))
            { l.Ref = p[3].Trim(); l.Channel = "M-Pesa till"; l.DocNo = p[0].Trim(); l.Phone = p[2].Trim(); l.Payer = $"[{p[1].Trim()}]"; }
            else if (nar.StartsWith("POSAG", StringComparison.Ordinal))
            {
                var t = p.Length > 3 ? Regex.Match(p[3], @"(POS\d+)") : Match.Empty;
                l.Channel = "POS terminal"; l.DocNo = p[0].Trim(); l.Payer = p.Length > 2 ? p[2].Trim() : "";
                if (t.Success) l.Ref = t.Groups[1].Value;
            }
            else if (Regex.Match(nar, @"CHQ No\.?\s*(\d+)") is { Success: true } c)
            { l.Channel = l.MoneyIn > 0 ? "Cheque deposit" : "Cheque paid"; l.DocNo = "CHQ" + c.Groups[1].Value; }
            // Co-op till receipts: "AC5483F8F526 COOPTILL 2383 PAYER NAME 2547…". The till number is the route reference.
            // (Document No. keeps the fallback below so lines already uploaded are still recognised as duplicates.)
            else if (Regex.Match(nar.Trim(), @"^\w+ COOPTILL (\d+) (.*?)\s+(\+?\d{9,12})$") is { Success: true } ct)
            { l.Ref = ct.Groups[1].Value; l.Channel = "Co-op till"; l.Payer = ct.Groups[2].Value.Trim(); l.Phone = ct.Groups[3].Value; }
            else if (nar.StartsWith("PESALINK~", StringComparison.Ordinal))
            { l.Channel = "Pesalink"; l.Payer = p.Length > 2 ? p[2].Trim() : ""; }
            else if (nar.Contains("Inward EFT", StringComparison.Ordinal))
            { l.Channel = "EFT"; l.DocNo = Trunc(p.Length > 1 ? p[1].Trim() : "", 20); l.Payer = p.Length > 2 ? p[2].Trim() : ""; }
            if (string.IsNullOrEmpty(l.DocNo)) l.DocNo = "CO" + l.Date.ToString("yyMMdd") + "-" + Convert.ToHexString(System.Security.Cryptography.SHA1.HashData(Encoding.UTF8.GetBytes(nar)))[..8];
            r.Lines.Add(l);
        }
    }

    // ---------- I&M ----------
    private static void ParseIm(List<string[]> rows, ParseResult r)
    {
        foreach (var row in rows.Skip(1))
        {
            if (row.Length < 6 || !TryDate(row[0], "dd-MMM-yyyy", out var date)) continue;
            var desc = row[2].Trim();
            var l = new ParsedLine { Date = date, ValueDate = TryDate(row[1], "dd-MMM-yyyy", out var vd) ? vd : date, Details = desc, BankRef = row[3].Trim(), MoneyOut = Amount(row[4]), MoneyIn = Amount(row[5]) };
            var m = ImMpesa().Match(desc);
            if (m.Success) { l.Ref = m.Groups[1].Value; l.Channel = "M-Pesa"; l.DocNo = m.Groups[2].Value; l.Payer = m.Groups[3].Value.Trim(); }
            else l.DocNo = l.BankRef;
            r.Lines.Add(l);
        }
    }

    // ---------- Equity (7 header lines, footer) ----------
    private static void ParseEquity(List<string[]> rows, ParseResult r)
    {
        var started = false;
        foreach (var row in rows)
        {
            if (!started) { if (row.Length > 0 && row[0].Trim() == "Transaction Date") started = true; continue; }
            if (row.Length < 8 || !TryDate(row[0], "dd/MM/yyyy", out var date)) continue;
            var det = row[2].Trim();
            var l = new ParsedLine { Date = date, ValueDate = TryDate(row[1], "dd/MM/yyyy", out var vd) ? vd : date, Details = det, BankRef = row[3].Trim(), MoneyOut = Amount(row[5]), MoneyIn = Amount(row[6]) };
            var m = EquityMpesa().Match(det);
            if (m.Success) { l.Channel = "M-Pesa"; l.DocNo = m.Groups[1].Value; l.Ref = m.Groups[2].Value; l.Payer = m.Groups[3].Value.Trim(); }
            else
            {
                var head = det.Split('/', ' ')[0];
                l.Channel = head switch { "APP" => "Equity app", "USSD" => "Equity USSD", "EAZZY-FUNDS" => "Eazzy transfer", "EOB" => "Internal transfer", "CHARGES" => "Charge", _ => "Other" };
                l.DocNo = l.BankRef;
                l.Payer = Regex.Replace(Regex.Replace(det, @"^(APP|USSD)/", ""), @"/.*$", "");
            }
            r.Lines.Add(l);
        }
    }

    /// <summary>Pairs reversals (same payment code, debited back) and unpaid cheques with their receipts.</summary>
    public static void Classify(List<ParsedLine> lines)
    {
        var receiptsByDoc = lines.Where(l => l.MoneyIn > 0 && l.DocNo != "").GroupBy(l => l.DocNo).ToDictionary(g => g.Key, g => g.ToList());
        foreach (var l in lines)
        {
            if (l.MoneyOut <= 0) continue;
            if ((l.Details.Contains("M-PESA") || l.Details.Contains("VOOMA") || l.Details.StartsWith("Unpaid", StringComparison.Ordinal))
                && receiptsByDoc.TryGetValue(l.DocNo, out var cands)
                && cands.FirstOrDefault(o => o.MoneyIn == l.MoneyOut && o.Class != LineClass.Reversed) is { } orig)
            {
                l.Class = LineClass.Reversal; l.PairedIndex = orig.Index;
                orig.Class = LineClass.Reversed; orig.PairedIndex = l.Index;
            }
            else l.Class = LineClass.MoneyOut;
        }
        foreach (var l in lines.Where(l => l.MoneyIn > 0 && l.Class != LineClass.Reversed))
            l.Class = l.Ref != "" ? LineClass.RouteReference : LineClass.NoReference;
    }

    // ---------- helpers ----------
    private static void SplitPayer(string s, ParsedLine l)
    {
        var m = Regex.Match(s.Trim(), @"^(254\d{9}|\d{9})\s*(.*)$");
        if (m.Success) { l.Phone = m.Groups[1].Value; l.Payer = m.Groups[2].Value.Trim(); }
        else l.Payer = s.Trim();
    }

    public static decimal Amount(string? s)
    {
        s = (s ?? "").Replace(",", "").Replace("\"", "").Trim();
        return s.Length == 0 ? 0 : decimal.TryParse(s, NumberStyles.Number, CultureInfo.InvariantCulture, out var v) ? v : 0;
    }

    private static bool TryDate(string s, string format, out DateOnly d) =>
        DateOnly.TryParseExact((s ?? "").Trim(), format, CultureInfo.InvariantCulture, DateTimeStyles.None, out d);

    private static string Trunc(string s, int n) => s.Length <= n ? s : s[..n];

    /// <summary>Minimal RFC 4180 CSV reader (quoted fields, doubled quotes, CR/LF).</summary>
    public static List<string[]> Csv(string text)
    {
        var rows = new List<string[]>();
        var row = new List<string>();
        var f = new StringBuilder();
        var q = false;
        if (text.Length > 0 && text[0] == '﻿') text = text[1..];
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (q)
            {
                if (c == '"') { if (i + 1 < text.Length && text[i + 1] == '"') { f.Append('"'); i++; } else q = false; }
                else f.Append(c);
            }
            else if (c == '"') q = true;
            else if (c == ',') { row.Add(f.ToString()); f.Clear(); }
            else if (c is '\n' or '\r')
            {
                if (c == '\r' && i + 1 < text.Length && text[i + 1] == '\n') i++;
                row.Add(f.ToString()); f.Clear();
                if (row.Any(x => x.Trim() != "")) rows.Add([.. row]);
                row.Clear();
            }
            else f.Append(c);
        }
        if (f.Length > 0 || row.Count > 0) { row.Add(f.ToString()); if (row.Any(x => x.Trim() != "")) rows.Add([.. row]); }
        return rows;
    }

    [GeneratedRegex("\"?Transaction Date\"?,\"?Value Date\"?,\"?Transaction Details\"?")] private static partial Regex KcbHeader();
    // Two Co-op downloads: "Posting Date,Narration,Debit Amount,Credit Amount,Running Balance" and (from 26 Nov 2026)
    // "Posting Date,Value Date,Core Ref,Narration,Channel REF,Debit Amount,Credit Amount,Running Balance".
    // Co-op downloads seen so far: "Posting Date,Narration,…", "Posting Date,Value Date,Core Ref,Narration,…" (26 Nov) and
    // "Posting Date,Value Date,Narration,Channel REF,…" (paybill, 27 Nov): up to three optional columns before Narration.
    [GeneratedRegex(@"^﻿?Posting Date,(?:[^,\r\n]*,){0,3}Narration", RegexOptions.Multiline)] private static partial Regex CoopHeader();
    [GeneratedRegex(@"^Transfer (\d{7}) (M-PESA|VOOMA|Airtel Money)\s+([A-Z0-9]+)-?\s+(.*?)\s*/\s*$")] private static partial Regex KcbWallet();
    [GeneratedRegex(@"^BillPay\s+(\d{7})-")] private static partial Regex KcbBillPay();
    [GeneratedRegex(@"(CHQ\d+)")] private static partial Regex Cheque();
    [GeneratedRegex(@"^Pesalink Incomi\s+(\S+)\s+(.*)")] private static partial Regex Pesalink();
    [GeneratedRegex(@"^Agent Deposit\s+(\S+)")] private static partial Regex AgentDeposit();
    [GeneratedRegex(@"^Mobi 522522\s+M-PESA\s+(\S+)\s+(.*?)\s*/")] private static partial Regex Mobi();
    [GeneratedRegex(@"^MMP/Mpesa (\d+) Ref (\S+) From (.*)$")] private static partial Regex ImMpesa();
    [GeneratedRegex(@"^([A-Z0-9]{10}) (?:(0?\d{6,10}#?)\s+)?(.*?)(?:\s+(?:0080283098764))?/")] private static partial Regex EquityMpesa();
}
