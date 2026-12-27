using System.IO.Compression;
using System.Text;

namespace Verso.UnitTests.Ingestion;

/// <summary>
/// A statement workbook written part by part the way Excel lays a file out (shared strings, a table, a chart with saved values, named ranges, a conditional
/// format, data validation, a note, printer settings, file properties, a calculation chain), so tests can change one part. Synthetic, not saved by Excel.
/// Also compiled into the API tests.
/// </summary>
internal sealed class ExcelTemplateSample
{
    private const string Head = "<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>\n";
    private const string Main = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
    private const string Rel = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
    private const string Pkg = "http://schemas.openxmlformats.org/package/2006/relationships";
    private const string Sml = "application/vnd.openxmlformats-officedocument.spreadsheetml.";

    public Dictionary<string, string> Parts { get; } = new(StringComparer.Ordinal);

    /// <summary>Row 6 of sheet Statement repeats once per item of <c>lines</c>; A1 is the title, C2 the total.</summary>
    public ExcelTemplateSample(string title = "Statement for {{customer.name}}")
    {
        Parts["[Content_Types].xml"] = Head + $"""
            <Types xmlns="http://schemas.openxmlformats.org/package/2006/content-types"><Default Extension="bin" ContentType="{Sml}printerSettings"/><Default Extension="rels" ContentType="application/vnd.openxmlformats-package.relationships+xml"/><Default Extension="xml" ContentType="application/xml"/><Default Extension="vml" ContentType="application/vnd.openxmlformats-officedocument.vmlDrawing"/><Override PartName="/xl/workbook.xml" ContentType="{Sml}sheet.main+xml"/><Override PartName="/xl/worksheets/sheet1.xml" ContentType="{Sml}worksheet+xml"/><Override PartName="/xl/worksheets/sheet2.xml" ContentType="{Sml}worksheet+xml"/><Override PartName="/xl/styles.xml" ContentType="{Sml}styles+xml"/><Override PartName="/xl/sharedStrings.xml" ContentType="{Sml}sharedStrings+xml"/><Override PartName="/xl/tables/table1.xml" ContentType="{Sml}table+xml"/><Override PartName="/xl/drawings/drawing1.xml" ContentType="application/vnd.openxmlformats-officedocument.drawing+xml"/><Override PartName="/xl/charts/chart1.xml" ContentType="application/vnd.openxmlformats-officedocument.drawingml.chart+xml"/><Override PartName="/xl/comments1.xml" ContentType="{Sml}comments+xml"/><Override PartName="/xl/calcChain.xml" ContentType="{Sml}calcChain+xml"/><Override PartName="/docProps/core.xml" ContentType="application/vnd.openxmlformats-package.core-properties+xml"/></Types>
            """;
        Parts["_rels/.rels"] = Relations(("rId1", Rel + "/officeDocument", "xl/workbook.xml"), ("rId2", Pkg + "/metadata/core-properties", "docProps/core.xml"));
        Parts["docProps/core.xml"] = Head + """
            <cp:coreProperties xmlns:cp="http://schemas.openxmlformats.org/package/2006/metadata/core-properties" xmlns:dc="http://purl.org/dc/elements/1.1/"><dc:creator>Template Author</dc:creator></cp:coreProperties>
            """;
        Parts["xl/workbook.xml"] = Head + $"""
            <workbook xmlns="{Main}" xmlns:r="{Rel}"><workbookPr defaultThemeVersion="124226"/><sheets><sheet name="Statement" sheetId="1" r:id="rId1"/><sheet name="Summary" sheetId="2" r:id="rId2"/></sheets><definedNames><definedName name="_xlnm.Print_Area" localSheetId="0">Statement!$A$1:$D$6</definedName><definedName name="_xlnm.Print_Titles" localSheetId="0">Statement!$5:$5</definedName><definedName name="Amounts">Statement!$C$6:$C$6</definedName></definedNames><calcPr calcId="191029" calcMode="manual"/></workbook>
            """;
        Parts["xl/_rels/workbook.xml.rels"] = Relations(("rId1", Rel + "/worksheet", "worksheets/sheet1.xml"), ("rId2", Rel + "/worksheet", "worksheets/sheet2.xml"),
            ("rId3", Rel + "/styles", "styles.xml"), ("rId4", Rel + "/sharedStrings", "sharedStrings.xml"), ("rId5", Rel + "/calcChain", "calcChain.xml"));
        Parts["xl/calcChain.xml"] = Head + $"""<calcChain xmlns="{Main}"><c r="C2" i="1"/></calcChain>""";
        // Cell styles: 1 a date format, 2 money, 3 bold.
        Parts["xl/styles.xml"] = Head + $"""
            <styleSheet xmlns="{Main}"><numFmts count="1"><numFmt numFmtId="164" formatCode="&quot;€&quot;#,##0.00"/></numFmts><fonts count="2"><font><sz val="11"/><name val="Calibri"/></font><font><b/><sz val="11"/><name val="Calibri"/></font></fonts><fills count="2"><fill><patternFill patternType="none"/></fill><fill><patternFill patternType="gray125"/></fill></fills><borders count="1"><border><left/><right/><top/><bottom/><diagonal/></border></borders><cellStyleXfs count="1"><xf numFmtId="0" fontId="0" fillId="0" borderId="0"/></cellStyleXfs><cellXfs count="4"><xf numFmtId="0" fontId="0" fillId="0" borderId="0" xfId="0"/><xf numFmtId="14" fontId="0" fillId="0" borderId="0" xfId="0" applyNumberFormat="1"/><xf numFmtId="164" fontId="0" fillId="0" borderId="0" xfId="0" applyNumberFormat="1"/><xf numFmtId="0" fontId="1" fillId="0" borderId="0" xfId="0" applyFont="1"/></cellXfs><cellStyles count="1"><cellStyle name="Normal" xfId="0" builtinId="0"/></cellStyles><dxfs count="1"><dxf><font><b/></font></dxf></dxfs></styleSheet>
            """;
        // 0 the title (rich text split across runs, as Excel does when part of it is formatted), 1 "Total", 2-5 headings, 6-8 the repeating row's placeholders.
        var cut = title.Length / 2;
        Parts["xl/sharedStrings.xml"] = Head + $$$"""
            <sst xmlns="{{{Main}}}" count="9" uniqueCount="9"><si><r><rPr><b/></rPr><t xml:space="preserve">{{{title[..cut]}}}</t></r><r><t xml:space="preserve">{{{title[cut..]}}}</t></r></si><si><t>Total</t></si><si><t>Date</t></si><si><t>Description</t></si><si><t>Amount</t></si><si><t>Net</t></si><si><t>{{lines[].date | date}}</t></si><si><t>{{lines[].description}}</t></si><si><t>{{lines[].amount}}</t></si></sst>
            """;
        Parts["xl/worksheets/sheet1.xml"] = Head + $"""
            <worksheet xmlns="{Main}" xmlns:r="{Rel}"><dimension ref="A1:D6"/><sheetViews><sheetView workbookViewId="0"/></sheetViews><cols><col min="1" max="4" width="18" customWidth="1"/></cols><sheetData><row r="1" ht="24" customHeight="1"><c r="A1" s="3" t="s"><v>0</v></c></row><row r="2"><c r="A2" t="s"><v>1</v></c><c r="C2" s="2"><f>SUM(Lines[Amount])</f><v>999.5</v></c></row><row r="5"><c r="A5" s="3" t="s"><v>2</v></c><c r="B5" s="3" t="s"><v>3</v></c><c r="C5" s="3" t="s"><v>4</v></c><c r="D5" s="3" t="s"><v>5</v></c></row><row r="6" ht="18" customHeight="1"><c r="A6" s="1" t="s"><v>6</v></c><c r="B6" t="s"><v>7</v></c><c r="C6" s="2" t="s"><v>8</v></c><c r="D6" s="2"><f>Lines[[#This Row],[Amount]]*0.81</f><v>777.25</v></c></row></sheetData><conditionalFormatting sqref="C6"><cfRule type="expression" dxfId="0" priority="1"><formula>$C6&gt;100</formula></cfRule></conditionalFormatting><dataValidations count="1"><dataValidation type="decimal" operator="greaterThan" allowBlank="1" sqref="C6:C6"><formula1>-1000000</formula1></dataValidation></dataValidations><pageMargins left="0.7" right="0.7" top="0.75" bottom="0.75" header="0.3" footer="0.3"/><pageSetup paperSize="9" orientation="portrait" r:id="rId1"/><legacyDrawing r:id="rId3"/><tableParts count="1"><tablePart r:id="rId2"/></tableParts></worksheet>
            """;
        Parts["xl/worksheets/_rels/sheet1.xml.rels"] = Relations(("rId1", Rel + "/printerSettings", "../printerSettings/printerSettings1.bin"), ("rId2", Rel + "/table", "../tables/table1.xml"),
            ("rId3", Rel + "/vmlDrawing", "../drawings/vmlDrawing1.vml"), ("rId4", Rel + "/comments", "../comments1.xml"));
        Parts["xl/printerSettings/printerSettings1.bin"] = "HQ-PRINTER-7";
        Parts["xl/drawings/vmlDrawing1.vml"] = """<xml xmlns:v="urn:schemas-microsoft-com:vml" xmlns:x="urn:schemas-microsoft-com:office:excel"><v:shape id="s1" type="#t202"><x:ClientData ObjectType="Note"><x:Row>0</x:Row><x:Column>0</x:Column></x:ClientData></v:shape></xml>""";
        Parts["xl/comments1.xml"] = Head + $"""<comments xmlns="{Main}"><authors><author>Note Writer</author></authors><commentList><comment ref="A1" authorId="0"><text><t>Kept for the reader</t></text></comment></commentList></comments>""";
        Parts["xl/tables/table1.xml"] = Head + $"""
            <table xmlns="{Main}" id="1" name="Lines" displayName="Lines" ref="A5:D6" totalsRowShown="0"><autoFilter ref="A5:D6"/><tableColumns count="4"><tableColumn id="1" name="Date"/><tableColumn id="2" name="Description"/><tableColumn id="3" name="Amount"/><tableColumn id="4" name="Net"><calculatedColumnFormula>Lines[[#This Row],[Amount]]*0.81</calculatedColumnFormula></tableColumn></tableColumns><tableStyleInfo name="TableStyleMedium2" showFirstColumn="0" showLastColumn="0" showRowStripes="1" showColumnStripes="0"/></table>
            """;
        Parts["xl/worksheets/sheet2.xml"] = Head + $"""
            <worksheet xmlns="{Main}" xmlns:r="{Rel}"><sheetData><row r="1"><c r="A1" t="inlineStr"><is><t>Lines</t></is></c><c r="B1"><f>COUNTA(Statement!B:B)-1</f><v>1</v></c></row></sheetData><drawing r:id="rId1"/></worksheet>
            """;
        Parts["xl/worksheets/_rels/sheet2.xml.rels"] = Relations(("rId1", Rel + "/drawing", "../drawings/drawing1.xml"));
        Parts["xl/drawings/drawing1.xml"] = Head + $"""
            <xdr:wsDr xmlns:xdr="http://schemas.openxmlformats.org/drawingml/2006/spreadsheetDrawing" xmlns:a="http://schemas.openxmlformats.org/drawingml/2006/main"><xdr:twoCellAnchor><xdr:from><xdr:col>1</xdr:col><xdr:colOff>0</xdr:colOff><xdr:row>9</xdr:row><xdr:rowOff>0</xdr:rowOff></xdr:from><xdr:to><xdr:col>8</xdr:col><xdr:colOff>0</xdr:colOff><xdr:row>25</xdr:row><xdr:rowOff>0</xdr:rowOff></xdr:to><xdr:graphicFrame macro=""><xdr:nvGraphicFramePr><xdr:cNvPr id="2" name="Chart 1"/><xdr:cNvGraphicFramePr/></xdr:nvGraphicFramePr><xdr:xfrm><a:off x="0" y="0"/><a:ext cx="0" cy="0"/></xdr:xfrm><a:graphic><a:graphicData uri="http://schemas.openxmlformats.org/drawingml/2006/chart"><c:chart xmlns:c="http://schemas.openxmlformats.org/drawingml/2006/chart" xmlns:r="{Rel}" r:id="rId1"/></a:graphicData></a:graphic></xdr:graphicFrame><xdr:clientData/></xdr:twoCellAnchor></xdr:wsDr>
            """;
        Parts["xl/drawings/_rels/drawing1.xml.rels"] = Relations(("rId1", Rel + "/chart", "../charts/chart1.xml"));
        Parts["xl/charts/chart1.xml"] = Head + """
            <c:chartSpace xmlns:c="http://schemas.openxmlformats.org/drawingml/2006/chart" xmlns:a="http://schemas.openxmlformats.org/drawingml/2006/main"><c:chart><c:plotArea><c:layout/><c:barChart><c:barDir val="col"/><c:grouping val="clustered"/><c:varyColors val="0"/><c:ser><c:idx val="0"/><c:order val="0"/><c:tx><c:strRef><c:f>Statement!$C$5</c:f><c:strCache><c:ptCount val="1"/><c:pt idx="0"><c:v>Amount</c:v></c:pt></c:strCache></c:strRef></c:tx><c:cat><c:strRef><c:f>Statement!$B$6</c:f><c:strCache><c:ptCount val="1"/><c:pt idx="0"><c:v>{{lines[].description}}</c:v></c:pt></c:strCache></c:strRef></c:cat><c:val><c:numRef><c:f>Statement!$C$6:$C$6</c:f><c:numCache><c:formatCode>General</c:formatCode><c:ptCount val="1"/><c:pt idx="0"><c:v>12345</c:v></c:pt></c:numCache></c:numRef></c:val></c:ser><c:axId val="1"/><c:axId val="2"/></c:barChart><c:catAx><c:axId val="1"/><c:scaling><c:orientation val="minMax"/></c:scaling><c:delete val="0"/><c:axPos val="b"/><c:crossAx val="2"/></c:catAx><c:valAx><c:axId val="2"/><c:scaling><c:orientation val="minMax"/></c:scaling><c:delete val="0"/><c:axPos val="l"/><c:crossAx val="1"/></c:valAx></c:plotArea></c:chart></c:chartSpace>
            """;
    }

    /// <summary>Changes one part; the text to replace must be there.</summary>
    public ExcelTemplateSample With(string part, string old, string changed)
    {
        if (!Parts[part].Contains(old, StringComparison.Ordinal))
        {
            throw new InvalidOperationException($"'{old}' is not in {part}.");
        }

        Parts[part] = Parts[part].Replace(old, changed, StringComparison.Ordinal);
        return this;
    }

    public ExcelTemplateSample Add(string part, string contentType, string content)
    {
        Parts[part] = content;
        return With("[Content_Types].xml", "</Types>", $"""<Override PartName="/{part}" ContentType="{contentType}"/></Types>""");
    }

    public ExcelTemplateSample Relate(string rels, string attributes) => With(rels, "</Relationships>", $"<Relationship {attributes}/></Relationships>");

    public byte[] ToBytes()
    {
        using var memory = new MemoryStream();
        using (var zip = new ZipArchive(memory, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (name, text) in Parts)
            {
                using var stream = zip.CreateEntry(name, CompressionLevel.Optimal).Open();
                stream.Write(Encoding.UTF8.GetBytes(text));
            }
        }

        return memory.ToArray();
    }

    private static string Relations(params (string Id, string Type, string Target)[] items) =>
        Head + $"""<Relationships xmlns="{Pkg}">{string.Concat(items.Select(i => $"<Relationship Id=\"{i.Id}\" Type=\"{i.Type}\" Target=\"{i.Target}\"/>"))}</Relationships>""";
}
