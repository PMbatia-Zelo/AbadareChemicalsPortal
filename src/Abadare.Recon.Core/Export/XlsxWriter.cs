using System.IO.Compression;
using System.Security;
using System.Text;

namespace Abadare.Recon.Core.Export;

/// <summary>Writes a simple one-sheet .xlsx (header row + values). Strings, numbers and dates only; no external library.</summary>
public static class XlsxWriter
{
    public sealed record Sheet(string Name, IReadOnlyList<string> Header, IEnumerable<IReadOnlyList<object?>> Rows);

    public static byte[] Write(string sheetName, IReadOnlyList<string> header, IEnumerable<IReadOnlyList<object?>> rows) =>
        Write([new Sheet(sheetName, header, rows)]);

    /// <summary>A workbook with several sheets (e.g. Sales Header + Sales Line for a BC configuration package).</summary>
    public static byte[] Write(IReadOnlyList<Sheet> sheets)
    {
        using var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, true))
        {
            var n = sheets.Count;
            Add(zip, "[Content_Types].xml", """<?xml version="1.0" encoding="UTF-8" standalone="yes"?><Types xmlns="http://schemas.openxmlformats.org/package/2006/content-types"><Default Extension="rels" ContentType="application/vnd.openxmlformats-package.relationships+xml"/><Default Extension="xml" ContentType="application/xml"/><Override PartName="/xl/workbook.xml" ContentType="application/vnd.openxmlformats-officedocument.spreadsheetml.sheet.main+xml"/>"""
                + string.Concat(Enumerable.Range(1, n).Select(i => $"""<Override PartName="/xl/worksheets/sheet{i}.xml" ContentType="application/vnd.openxmlformats-officedocument.spreadsheetml.worksheet+xml"/>"""))
                + """<Override PartName="/xl/styles.xml" ContentType="application/vnd.openxmlformats-officedocument.spreadsheetml.styles+xml"/></Types>""");
            Add(zip, "_rels/.rels", """<?xml version="1.0" encoding="UTF-8" standalone="yes"?><Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships"><Relationship Id="rId1" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument" Target="xl/workbook.xml"/></Relationships>""");
            Add(zip, "xl/workbook.xml", """<?xml version="1.0" encoding="UTF-8" standalone="yes"?><workbook xmlns="http://schemas.openxmlformats.org/spreadsheetml/2006/main" xmlns:r="http://schemas.openxmlformats.org/officeDocument/2006/relationships"><sheets>"""
                + string.Concat(sheets.Select((sh, i) => $"""<sheet name="{Esc(sh.Name.Length > 31 ? sh.Name[..31] : sh.Name)}" sheetId="{i + 1}" r:id="rId{i + 1}"/>""")) + "</sheets></workbook>");
            Add(zip, "xl/_rels/workbook.xml.rels", """<?xml version="1.0" encoding="UTF-8" standalone="yes"?><Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships">"""
                + string.Concat(Enumerable.Range(1, n).Select(i => $"""<Relationship Id="rId{i}" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/worksheet" Target="worksheets/sheet{i}.xml"/>"""))
                + $"""<Relationship Id="rId{n + 1}" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/styles" Target="styles.xml"/></Relationships>""");
            Add(zip, "xl/styles.xml", """<?xml version="1.0" encoding="UTF-8" standalone="yes"?><styleSheet xmlns="http://schemas.openxmlformats.org/spreadsheetml/2006/main"><numFmts count="1"><numFmt numFmtId="164" formatCode="dd/mm/yyyy"/></numFmts><fonts count="2"><font><sz val="11"/><name val="Calibri"/></font><font><b/><sz val="11"/><name val="Calibri"/></font></fonts><fills count="2"><fill><patternFill patternType="none"/></fill><fill><patternFill patternType="gray125"/></fill></fills><borders count="1"><border/></borders><cellStyleXfs count="1"><xf/></cellStyleXfs><cellXfs count="4"><xf/><xf numFmtId="164" applyNumberFormat="1"/><xf fontId="1" applyFont="1"/><xf numFmtId="4" applyNumberFormat="1"/></cellXfs></styleSheet>""");
            for (var i = 0; i < n; i++)
            {
                var sb = new StringBuilder("""<?xml version="1.0" encoding="UTF-8" standalone="yes"?><worksheet xmlns="http://schemas.openxmlformats.org/spreadsheetml/2006/main"><sheetViews><sheetView workbookViewId="0"><pane ySplit="1" topLeftCell="A2" activePane="bottomLeft" state="frozen"/></sheetView></sheetViews><sheetData>""");
                var r = 1;
                Row(sb, r++, sheets[i].Header.Cast<object?>().ToList(), bold: true);
                foreach (var row in sheets[i].Rows) Row(sb, r++, row, false);
                sb.Append("</sheetData></worksheet>");
                Add(zip, $"xl/worksheets/sheet{i + 1}.xml", sb.ToString());
            }
        }
        return ms.ToArray();
    }

    private static void Row(StringBuilder sb, int r, IReadOnlyList<object?> vals, bool bold)
    {
        sb.Append($"<row r=\"{r}\">");
        for (var c = 0; c < vals.Count; c++)
        {
            var refc = Col(c) + r;
            switch (vals[c])
            {
                case null: break;
                case DateOnly d: sb.Append($"<c r=\"{refc}\" s=\"1\"><v>{d.ToDateTime(TimeOnly.MinValue).ToOADate()}</v></c>"); break;
                case decimal m: sb.Append($"<c r=\"{refc}\" s=\"3\"><v>{m.ToString(System.Globalization.CultureInfo.InvariantCulture)}</v></c>"); break;
                case int or long or double: sb.Append($"<c r=\"{refc}\"><v>{Convert.ToString(vals[c], System.Globalization.CultureInfo.InvariantCulture)}</v></c>"); break;
                case bool b: sb.Append($"<c r=\"{refc}\" t=\"b\"><v>{(b ? 1 : 0)}</v></c>"); break;
                default: sb.Append($"<c r=\"{refc}\" t=\"inlineStr\"{(bold ? " s=\"2\"" : "")}><is><t xml:space=\"preserve\">{Esc(vals[c]!.ToString()!)}</t></is></c>"); break;
            }
        }
        sb.Append("</row>");
    }

    private static string Col(int i) { var s = ""; i++; while (i > 0) { var m = (i - 1) % 26; s = (char)('A' + m) + s; i = (i - m) / 26; } return s; }
    private static string Esc(string s) => SecurityElement.Escape(s) ?? "";
    private static void Add(ZipArchive z, string name, string content)
    {
        using var w = new StreamWriter(z.CreateEntry(name, CompressionLevel.Optimal).Open(), new UTF8Encoding(false));
        w.Write(content);
    }
}
