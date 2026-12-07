using System.Text.RegularExpressions;

namespace Abadare.Recon.Core.Matching;

/// <summary>An open invoice (or credit memo, payment …) that a receipt or payment can be applied to.</summary>
public sealed record OpenDoc(string PartyNo, string DocType, string DocNo, DateOnly PostingDate, DateOnly? DueDate, decimal Remaining, string? ExternalDocNo = null, string Currency = "");

public sealed record Party(string No, string Name);

/// <summary>A remembered link from a payer (phone, name or typed account reference) to a party, learned from accountants' choices.</summary>
public sealed record PayerLink(string Key, string PartyNo);

public sealed record Application(string DocType, string DocNo, decimal Amount);

/// <summary>How the matcher found the party.</summary>
public enum MatchBasis { None, PartyNo, InvoiceNo, LearnedPayer, PayerName }

public sealed record MatchSuggestion(string? PartyNo, MatchBasis Basis, string Explanation, List<Application> Applications, decimal OnAccount);

/// <summary>
/// Suggests the customer (or vendor) and the invoices a bank line pays. Order of evidence, decided at the Abadare scrum
/// (7 Dec 2026) because what customers type as the paybill account number is not fixed:
/// 1. the typed reference (or a word in the narration) is a customer number;
/// 2. it is an invoice number (or an External Document No.) → that invoice's customer, applied to that invoice first;
/// 3. the payer's phone / name / reference was linked to a customer before (learned from earlier choices);
/// 4. the payer name matches one customer name exactly;
/// otherwise nothing is suggested and the accountant picks. The accountant confirms every suggestion.
/// </summary>
public static class ReceiptMatcher
{
    public static MatchSuggestion Suggest(decimal amount, string? reference, string? details, string? phone, string? payer,
        IReadOnlyCollection<Party> parties, IReadOnlyCollection<OpenDoc> openDocs, IReadOnlyCollection<PayerLink> links)
    {
        var byNo = parties.GroupBy(p => Key(p.No)).ToDictionary(g => g.Key, g => g.First());
        var docsByNo = openDocs.GroupBy(d => Key(d.DocNo)).ToDictionary(g => g.Key, g => g.ToList());
        var docsByExt = openDocs.Where(d => !string.IsNullOrWhiteSpace(d.ExternalDocNo)).GroupBy(d => Key(d.ExternalDocNo!)).ToDictionary(g => g.Key, g => g.ToList());

        var tokens = Tokens(reference).Concat(Tokens(details)).Distinct().ToList();

        // 1. A customer number.
        foreach (var t in tokens)
            if (byNo.TryGetValue(t, out var p))
                return Build(p.No, MatchBasis.PartyNo, $"Reference {t} is customer {p.No} {p.Name}", amount, openDocs, null);

        // 2. An invoice number or external document number.
        foreach (var t in tokens)
        {
            if ((docsByNo.TryGetValue(t, out var ds) || docsByExt.TryGetValue(t, out ds)) && ds.Select(d => d.PartyNo).Distinct().Count() == 1)
            {
                var d = ds[0];
                var name = byNo.TryGetValue(Key(d.PartyNo), out var pp) ? pp.Name : "";
                return Build(d.PartyNo, MatchBasis.InvoiceNo, $"Reference {t} is invoice {d.DocNo} of {d.PartyNo} {name}".TrimEnd(), amount, openDocs, d.DocNo);
            }
        }

        // 3. Learned payer links: phone first, then the typed reference, then the payer name.
        var linkMap = links.GroupBy(l => Key(l.Key)).ToDictionary(g => g.Key, g => g.Last().PartyNo);
        foreach (var k in new[] { PhoneKey(phone), RefKey(reference), NameKey(payer) })
        {
            if (k is null || !linkMap.TryGetValue(Key(k), out var partyNo)) continue;
            var name = byNo.TryGetValue(Key(partyNo), out var pp) ? pp.Name : "";
            var what = k.StartsWith("PHONE:", StringComparison.Ordinal) ? "phone" : k.StartsWith("REF:", StringComparison.Ordinal) ? "reference" : "payer name";
            return Build(partyNo, MatchBasis.LearnedPayer, $"Same {what} as an earlier receipt from {partyNo} {name}".TrimEnd(), amount, openDocs, null);
        }

        // 4. Payer name equals one party name.
        if (!string.IsNullOrWhiteSpace(payer))
        {
            var n = Squash(payer);
            var hits = parties.Where(p => Squash(p.Name) == n).ToList();
            if (hits.Count == 1)
                return Build(hits[0].No, MatchBasis.PayerName, $"Payer name matches {hits[0].No} {hits[0].Name}", amount, openDocs, null);
        }

        return new MatchSuggestion(null, MatchBasis.None, "No customer found from the reference, narration or payer. Pick one.", [], amount);
    }

    /// <summary>
    /// Applies an amount to a party's open documents: the named invoice first (if any), then the oldest open invoices by
    /// due date (posting date when there is no due date). What is left is on account.
    /// </summary>
    public static (List<Application> Apps, decimal OnAccount) Allocate(decimal amount, IEnumerable<OpenDoc> partyDocs, string? firstDocNo = null)
    {
        var apps = new List<Application>();
        var left = amount;
        var docs = partyDocs.Where(d => Math.Abs(d.Remaining) > 0 && IsInvoice(d.DocType))
            .OrderBy(d => firstDocNo != null && Key(d.DocNo) == Key(firstDocNo) ? 0 : 1)
            .ThenBy(d => d.DueDate ?? d.PostingDate).ThenBy(d => d.PostingDate).ThenBy(d => d.DocNo, StringComparer.Ordinal).ToList();
        foreach (var d in docs)
        {
            if (left <= 0) break;
            var take = Math.Min(left, Math.Abs(d.Remaining));
            apps.Add(new Application(d.DocType == "" ? "Invoice" : d.DocType, d.DocNo, take));
            left -= take;
        }
        return (apps, left);
    }

    public static bool IsInvoice(string docType) => docType is "" || docType.Equals("Invoice", StringComparison.OrdinalIgnoreCase);

    private static MatchSuggestion Build(string partyNo, MatchBasis basis, string why, decimal amount, IEnumerable<OpenDoc> openDocs, string? firstDoc)
    {
        var (apps, onAccount) = Allocate(amount, openDocs.Where(d => Key(d.PartyNo) == Key(partyNo)), firstDoc);
        return new MatchSuggestion(partyNo, basis, why, apps, onAccount);
    }

    /// <summary>Keys under which a payer is remembered.</summary>
    public static IEnumerable<string> LinkKeys(string? phone, string? reference, string? payer) =>
        new[] { PhoneKey(phone), RefKey(reference), NameKey(payer) }.Where(k => k != null).Select(k => k!);

    public static string? PhoneKey(string? phone)
    {
        var d = new string((phone ?? "").Where(char.IsAsciiDigit).ToArray());
        if (d.StartsWith("254", StringComparison.Ordinal)) d = d[3..]; else if (d.StartsWith('0')) d = d[1..];
        return d.Length == 9 ? "PHONE:" + d : null;
    }
    public static string? RefKey(string? reference)
    {
        var r = Squash(reference);
        return r.Length >= 3 ? "REF:" + r : null;
    }
    public static string? NameKey(string? payer)
    {
        var n = Squash(payer);
        return n.Length >= 4 ? "NAME:" + n : null;
    }

    public static string Key(string s) => (s ?? "").Trim().ToUpperInvariant();
    private static string Squash(string? s) => Regex.Replace((s ?? "").ToUpperInvariant(), @"[^A-Z0-9]", "");

    /// <summary>Words that could be a customer or document number: letters/digits with at least one digit, 3–20 long.</summary>
    public static IEnumerable<string> Tokens(string? s) =>
        Regex.Matches((s ?? "").ToUpperInvariant(), @"[A-Z0-9][A-Z0-9\-/]{1,19}").Select(m => m.Value.Trim('-', '/'))
            .Where(t => t.Length >= 3 && t.Any(char.IsAsciiDigit));
}
