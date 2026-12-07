using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Xml.Linq;
using Abadare.Recon.Core.Statements;

namespace Abadare.Recon.Core.Ledger;

/// <summary>
/// Reads the first sheet of an .xlsx file (Business Central "Open in Excel" exports) or a CSV file into rows of text.
/// Dates stored as Excel serial numbers are returned as yyyy-MM-dd when the cell style is a date format.
/// No external library: an .xlsx is a zip of XML parts.
/// </summary>
public static class SheetReader
{
    public static List<string[]> Read(byte[] content, string fileName)
    {
        if (fileName.EndsWith(".csv", StringComparison.OrdinalIgnoreCase) || !(content.Length > 4 && content[0] == 'P' && content[1] == 'K'))
            return StatementParser.Csv(Encoding.UTF8.GetString(content));
        return ReadXlsx(content);
    }

    private static readonly XNamespace Ns = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
    private static readonly XNamespace Rel = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
    private static readonly XNamespace PkgRel = "http://schemas.openxmlformats.org/package/2006/relationships";

    public static List<string[]> ReadXlsx(byte[] content)
    {
        using var zip = new ZipArchive(new MemoryStream(content), ZipArchiveMode.Read);
        XDocument? Load(string name) { var e = zip.GetEntry(name); if (e is null) return null; using var s = e.Open(); return XDocument.Load(s); }

        var shared = Load("xl/sharedStrings.xml")?.Root?.Elements(Ns + "si").Select(si => string.Concat(si.Descendants(Ns + "t").Select(t => t.Value))).ToList() ?? [];
        var dateStyles = DateStyles(Load("xl/styles.xml"));

        // First sheet in workbook order (BC puts the data on the first sheet).
        var wb = Load("xl/workbook.xml") ?? throw new FormatException("Not an Excel workbook.");
        var firstSheet = wb.Root?.Element(Ns + "sheets")?.Elements(Ns + "sheet").FirstOrDefault() ?? throw new FormatException("The workbook has no sheets.");
        var rid = (string?)firstSheet.Attribute(Rel + "id");
        var rels = Load("xl/_rels/workbook.xml.rels");
        var target = rels?.Root?.Elements(PkgRel + "Relationship").FirstOrDefault(r => (string?)r.Attribute("Id") == rid)?.Attribute("Target")?.Value ?? "worksheets/sheet1.xml";
        target = target.TrimStart('/');
        if (!target.StartsWith("xl/", StringComparison.Ordinal)) target = "xl/" + target;
        var sheet = Load(target) ?? throw new FormatException("The first sheet could not be read.");

        var rows = new List<string[]>();
        foreach (var r in sheet.Descendants(Ns + "row"))
        {
            var cells = new SortedDictionary<int, string>();
            var next = 0;
            foreach (var c in r.Elements(Ns + "c"))
            {
                var refAttr = (string?)c.Attribute("r");
                var col = refAttr is null ? next : ColumnIndex(refAttr);
                next = col + 1;
                var type = (string?)c.Attribute("t");
                var style = int.TryParse((string?)c.Attribute("s"), out var st) ? st : 0;
                var v = c.Element(Ns + "v")?.Value;
                string text = type switch
                {
                    "s" => int.TryParse(v, out var i) && i < shared.Count ? shared[i] : "",
                    "inlineStr" => string.Concat(c.Descendants(Ns + "t").Select(t => t.Value)),
                    "b" => v == "1" ? "TRUE" : "FALSE",
                    "str" => v ?? "",
                    _ => v is null ? "" : dateStyles.Contains(style) && double.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out var oa)
                        ? DateOnly.FromDateTime(DateTime.FromOADate(oa)).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) : v
                };
                cells[col] = text;
            }
            if (cells.Count == 0) continue;
            var arr = new string[cells.Keys.Max() + 1];
            for (var i = 0; i < arr.Length; i++) arr[i] = cells.GetValueOrDefault(i, "");
            if (arr.Any(x => x.Trim() != "")) rows.Add(arr);
        }
        return rows;
    }

    private static int ColumnIndex(string cellRef)
    {
        var n = 0;
        foreach (var ch in cellRef) { if (!char.IsAsciiLetter(ch)) break; n = n * 26 + (char.ToUpperInvariant(ch) - 'A' + 1); }
        return n - 1;
    }

    /// <summary>Cell style indexes whose number format is a date.</summary>
    private static HashSet<int> DateStyles(XDocument? styles)
    {
        var result = new HashSet<int>();
        if (styles?.Root is null) return result;
        var custom = styles.Root.Element(Ns + "numFmts")?.Elements(Ns + "numFmt")
            .GroupBy(f => (int)f.Attribute("numFmtId")!).ToDictionary(g => g.Key, g => ((string?)g.First().Attribute("formatCode") ?? "").ToLowerInvariant())
            ?? new Dictionary<int, string>();
        var xfs = styles.Root.Element(Ns + "cellXfs")?.Elements(Ns + "xf").ToList() ?? [];
        for (var i = 0; i < xfs.Count; i++)
        {
            var id = (int?)xfs[i].Attribute("numFmtId") ?? 0;
            var isDate = id is >= 14 and <= 22 or >= 45 and <= 47
                || (custom.TryGetValue(id, out var code) && (code.Contains('d') || code.Contains('y')) && !code.Contains('#') && !code.Contains('0'));
            if (isDate) result.Add(i);
        }
        return result;
    }
}
