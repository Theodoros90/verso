/// <reference types="node" />
// Test fixtures written the way Microsoft Word 2016+ saves files (namespaces, rsid attributes, styles with docDefaults,
// numbering, tables with tblPr / tcPr, a text box inside mc:AlternateContent, nested RTF field groups and the row
// definition Word repeats before \row). The simpler builders in testFiles.ts don't show these shapes.
import { PNG_BASE64, zip } from './testFiles'

const NS =
  'xmlns:wpc="http://schemas.microsoft.com/office/word/2010/wordprocessingCanvas" xmlns:mc="http://schemas.openxmlformats.org/markup-compatibility/2006" xmlns:o="urn:schemas-microsoft-com:office:office" xmlns:r="http://schemas.openxmlformats.org/officeDocument/2006/relationships" xmlns:v="urn:schemas-microsoft-com:vml" xmlns:wp14="http://schemas.microsoft.com/office/word/2010/wordprocessingDrawing" xmlns:wp="http://schemas.openxmlformats.org/drawingml/2006/wordprocessingDrawing" xmlns:w10="urn:schemas-microsoft-com:office:word" xmlns:w="http://schemas.openxmlformats.org/wordprocessingml/2006/main" xmlns:w14="http://schemas.microsoft.com/office/word/2010/wordml" xmlns:wpg="http://schemas.microsoft.com/office/word/2010/wordprocessingGroup" xmlns:wps="http://schemas.microsoft.com/office/word/2010/wordprocessingShape" xmlns:a="http://schemas.openxmlformats.org/drawingml/2006/main" xmlns:pic="http://schemas.openxmlformats.org/drawingml/2006/picture" mc:Ignorable="w14 wp14"'

const run = (text: string, rPr = '') => `<w:r w:rsidRPr="00A1B2C3"><w:rPr>${rPr}</w:rPr><w:t xml:space="preserve">${text}</w:t></w:r>`
const p = (content: string, pPr = '') => `<w:p w14:paraId="1A2B3C4D" w14:textId="77777777" w:rsidR="00A1B2C3" w:rsidRDefault="00A1B2C3"><w:pPr>${pPr}</w:pPr>${content}</w:p>`

const inlinePicture = (rid: string) =>
  `<w:r><w:rPr><w:noProof/></w:rPr><w:drawing><wp:inline distT="0" distB="0" distL="0" distR="0" wp14:anchorId="1F2E3D4C"><wp:extent cx="1524000" cy="571500"/><wp:effectExtent l="0" t="0" r="0" b="0"/><wp:docPr id="1" name="Picture 1"/><wp:cNvGraphicFramePr><a:graphicFrameLocks noChangeAspect="1"/></wp:cNvGraphicFramePr><a:graphic><a:graphicData uri="http://schemas.openxmlformats.org/drawingml/2006/picture"><pic:pic><pic:nvPicPr><pic:cNvPr id="1" name="logo.png"/><pic:cNvPicPr/></pic:nvPicPr><pic:blipFill><a:blip r:embed="${rid}"/><a:stretch><a:fillRect/></a:stretch></pic:blipFill><pic:spPr><a:xfrm><a:off x="0" y="0"/><a:ext cx="1524000" cy="571500"/></a:xfrm><a:prstGeom prst="rect"><a:avLst/></a:prstGeom></pic:spPr></pic:pic></a:graphicData></a:graphic></wp:inline></w:drawing></w:r>`

const textBoxRun = (text: string) =>
  `<w:r><w:rPr><w:noProof/></w:rPr><mc:AlternateContent><mc:Choice Requires="wps"><w:drawing><wp:anchor distT="45720" distB="45720" distL="114300" distR="114300" simplePos="0" relativeHeight="251659264" behindDoc="0" locked="0" layoutInCell="1" allowOverlap="1"><wp:simplePos x="0" y="0"/><wp:positionH relativeFrom="column"><wp:posOffset>3810000</wp:posOffset></wp:positionH><wp:positionV relativeFrom="paragraph"><wp:posOffset>0</wp:posOffset></wp:positionV><wp:extent cx="2360930" cy="635000"/><wp:effectExtent l="0" t="0" r="22860" b="11430"/><wp:wrapSquare wrapText="bothSides"/><wp:docPr id="217" name="Text Box 2"/><wp:cNvGraphicFramePr/><a:graphic><a:graphicData uri="http://schemas.microsoft.com/office/word/2010/wordprocessingShape"><wps:wsp><wps:cNvSpPr txBox="1"><a:spLocks noChangeArrowheads="1"/></wps:cNvSpPr><wps:spPr bwMode="auto"><a:xfrm><a:off x="0" y="0"/><a:ext cx="2360930" cy="635000"/></a:xfrm><a:prstGeom prst="rect"><a:avLst/></a:prstGeom></wps:spPr><wps:txbx><w:txbxContent>${p(run(text))}</w:txbxContent></wps:txbx><wps:bodyPr rot="0" vert="horz" wrap="square"><a:spAutoFit/></wps:bodyPr></wps:wsp></a:graphicData></a:graphic></wp:anchor></w:drawing></mc:Choice><mc:Fallback><w:pict><v:shape id="Text Box 2" o:spid="_x0000_s1026" type="#_x0000_t202" style="position:absolute;margin-left:300pt;width:185.9pt;height:50pt"><v:textbox style="mso-fit-shape-to-text:t"><w:txbxContent>${p(run(text))}</w:txbxContent></v:textbox></v:shape></w:pict></mc:Fallback></mc:AlternateContent></w:r>`

const cell = (content: string, width: number, tcPr = '') => `<w:tc><w:tcPr><w:tcW w:w="${width}" w:type="dxa"/>${tcPr}</w:tcPr>${content}</w:tc>`
const tblPr = (style = 'TableGrid') => `<w:tblPr><w:tblStyle w:val="${style}"/><w:tblW w:w="0" w:type="auto"/><w:tblLook w:val="04A0" w:firstRow="1" w:lastRow="0" w:firstColumn="1" w:lastColumn="0" w:noHBand="0" w:noVBand="1"/></w:tblPr>`
const tr = (cells: string, trPr = '') => `<w:tr w:rsidR="00A1B2C3" w14:paraId="0B1C2D3E" w14:textId="77777777">${trPr ? `<w:trPr>${trPr}</w:trPr>` : ''}${cells}</w:tr>`

const keyValueTable = `<w:tbl>${tblPr()}<w:tblGrid><w:gridCol w:w="4508"/><w:gridCol w:w="4508"/></w:tblGrid>${[
  ['Trade date', '{{trade.date|date}}'],
  ['Settlement date', '{{trade.settlementDate|date}}'],
  ['ISIN', '{{trade.isin}}'],
  ['Quantity', '{{trade.quantity|number}}'],
]
  .map(([k, v]) => tr(cell(p(run(k!)), 4508) + cell(p(run(v!)), 4508)))
  .join('')}</w:tbl>`

const chargesTable = `<w:tbl>${tblPr()}<w:tblGrid><w:gridCol w:w="4508"/><w:gridCol w:w="2254"/><w:gridCol w:w="2254"/></w:tblGrid>${tr(
  cell(p(run('Description', '<w:b/><w:bCs/>')), 4508) + cell(p(run('Rate', '<w:b/><w:bCs/>')), 2254) + cell(p(run('Amount', '<w:b/><w:bCs/>'), '<w:jc w:val="right"/>'), 2254),
  '<w:tblHeader/>',
)}${[
  ['Brokerage', '0.25%', '125.00'],
  ['Custody', '0.05%', '25.00'],
  ['Stamp duty', '0.10%', '50.00'],
]
  .map(([a, b, c]) => tr(cell(p(run(a!)), 4508) + cell(p(run(b!)), 2254) + cell(p(run(c!), '<w:jc w:val="right"/>'), 2254)))
  .join('')}${tr(cell(p(run('Total', '<w:b/>')), 6762, '<w:gridSpan w:val="2"/>') + cell(p(run('200.00', '<w:b/>'), '<w:jc w:val="right"/>'), 2254))}</w:tbl>`

const listPara = (text: string, numId: number) => p(run(text), `<w:pStyle w:val="ListParagraph"/><w:numPr><w:ilvl w:val="0"/><w:numId w:val="${numId}"/></w:numPr>`)

const body = [
  p(run('Security Trade Confirmation'), '<w:pStyle w:val="Heading1"/>'),
  p(run('Dear {{customer.name}},')),
  p(run('We confirm the following trade executed on your behalf. Please check the details below.')),
  p(run('This is a paragraph with ') + run('one bold phrase', '<w:b/><w:bCs/>') + run(' in the middle.')),
  p(textBoxRun('Reference: {{trade.reference}}') + run('Our reference is shown in the box.')),
  p(run('Trade details'), '<w:pStyle w:val="Heading2"/>'),
  keyValueTable,
  p(''),
  p(run('Charges')),
  chargesTable,
  p(''),
  listPara('First bullet', 1),
  listPara('Second bullet', 1),
  listPara('Step one', 2),
  listPara('Step two', 2),
  p(
    run('Visit ') +
      `<w:hyperlink r:id="rId20" w:history="1"><w:r><w:rPr><w:rStyle w:val="Hyperlink"/></w:rPr><w:t>https://example.com</w:t></w:r></w:hyperlink>` +
      run(' for terms.'),
  ),
  p(run('Yours sincerely,')),
  p(run('Operations Department')),
].join('')

const sectPr = `<w:sectPr w:rsidR="00A1B2C3"><w:headerReference w:type="default" r:id="rId8"/><w:footerReference w:type="default" r:id="rId9"/><w:pgSz w:w="11906" w:h="16838"/><w:pgMar w:top="1440" w:right="1440" w:bottom="1440" w:left="1440" w:header="708" w:footer="708" w:gutter="0"/><w:cols w:space="708"/><w:docGrid w:linePitch="360"/></w:sectPr>`

const headerXml = `<w:tbl>${tblPr()}<w:tblGrid><w:gridCol w:w="4508"/><w:gridCol w:w="4508"/></w:tblGrid>${tr(
  cell(p(inlinePicture('rId1')), 4508) + cell(p(run('Example Bank Ltd', '<w:b/>'), '<w:pStyle w:val="Header"/><w:jc w:val="right"/>') + p(run('1 Synthetic Street, Nicosia'), '<w:pStyle w:val="Header"/><w:jc w:val="right"/>'), 4508),
)}</w:tbl>${p('', '<w:pStyle w:val="Header"/>')}`

const fieldRuns = (instr: string) =>
  `<w:r><w:fldChar w:fldCharType="begin"/></w:r><w:r><w:instrText xml:space="preserve"> ${instr} </w:instrText></w:r><w:r><w:fldChar w:fldCharType="separate"/></w:r><w:r><w:rPr><w:noProof/></w:rPr><w:t>1</w:t></w:r><w:r><w:fldChar w:fldCharType="end"/></w:r>`
const footerXml = p(run('Page ') + fieldRuns('PAGE   \\* MERGEFORMAT') + run(' of ') + fieldRuns('NUMPAGES   \\* MERGEFORMAT'), '<w:pStyle w:val="Footer"/><w:jc w:val="center"/>')

const stylesXml = `<?xml version="1.0" encoding="UTF-8" standalone="yes"?>
<w:styles ${NS}><w:docDefaults><w:rPrDefault><w:rPr><w:rFonts w:asciiTheme="minorHAnsi" w:eastAsiaTheme="minorHAnsi" w:hAnsiTheme="minorHAnsi" w:cstheme="minorBidi"/><w:sz w:val="22"/><w:szCs w:val="22"/><w:lang w:val="en-GB" w:eastAsia="en-US" w:bidi="ar-SA"/></w:rPr></w:rPrDefault><w:pPrDefault><w:pPr><w:spacing w:after="160" w:line="259" w:lineRule="auto"/></w:pPr></w:pPrDefault></w:docDefaults>
<w:style w:type="paragraph" w:default="1" w:styleId="Normal"><w:name w:val="Normal"/><w:qFormat/></w:style>
<w:style w:type="paragraph" w:styleId="Heading1"><w:name w:val="heading 1"/><w:basedOn w:val="Normal"/><w:next w:val="Normal"/><w:link w:val="Heading1Char"/><w:uiPriority w:val="9"/><w:qFormat/><w:pPr><w:keepNext/><w:keepLines/><w:spacing w:before="240" w:after="0"/><w:outlineLvl w:val="0"/></w:pPr><w:rPr><w:rFonts w:asciiTheme="majorHAnsi" w:eastAsiaTheme="majorEastAsia" w:hAnsiTheme="majorHAnsi" w:cstheme="majorBidi"/><w:color w:val="2F5496" w:themeColor="accent1" w:themeShade="BF"/><w:sz w:val="32"/><w:szCs w:val="32"/></w:rPr></w:style>
<w:style w:type="paragraph" w:styleId="Heading2"><w:name w:val="heading 2"/><w:basedOn w:val="Normal"/><w:next w:val="Normal"/><w:uiPriority w:val="9"/><w:unhideWhenUsed/><w:qFormat/><w:pPr><w:keepNext/><w:keepLines/><w:spacing w:before="40" w:after="0"/><w:outlineLvl w:val="1"/></w:pPr><w:rPr><w:rFonts w:asciiTheme="majorHAnsi" w:eastAsiaTheme="majorEastAsia" w:hAnsiTheme="majorHAnsi" w:cstheme="majorBidi"/><w:color w:val="2F5496" w:themeColor="accent1" w:themeShade="BF"/><w:sz w:val="26"/><w:szCs w:val="26"/></w:rPr></w:style>
<w:style w:type="paragraph" w:styleId="ListParagraph"><w:name w:val="List Paragraph"/><w:basedOn w:val="Normal"/><w:uiPriority w:val="34"/><w:qFormat/><w:pPr><w:ind w:left="720"/><w:contextualSpacing/></w:pPr></w:style>
<w:style w:type="paragraph" w:styleId="Header"><w:name w:val="header"/><w:basedOn w:val="Normal"/><w:pPr><w:tabs><w:tab w:val="center" w:pos="4513"/><w:tab w:val="right" w:pos="9026"/></w:tabs><w:spacing w:after="0" w:line="240" w:lineRule="auto"/></w:pPr></w:style>
<w:style w:type="paragraph" w:styleId="Footer"><w:name w:val="footer"/><w:basedOn w:val="Normal"/><w:pPr><w:tabs><w:tab w:val="center" w:pos="4513"/><w:tab w:val="right" w:pos="9026"/></w:tabs><w:spacing w:after="0" w:line="240" w:lineRule="auto"/></w:pPr></w:style>
<w:style w:type="character" w:styleId="Hyperlink"><w:name w:val="Hyperlink"/><w:rPr><w:color w:val="0563C1" w:themeColor="hyperlink"/><w:u w:val="single"/></w:rPr></w:style>
<w:style w:type="table" w:styleId="TableGrid"><w:name w:val="Table Grid"/><w:basedOn w:val="TableNormal"/><w:pPr><w:spacing w:after="0" w:line="240" w:lineRule="auto"/></w:pPr><w:tblPr><w:tblBorders><w:top w:val="single" w:sz="4" w:space="0" w:color="auto"/></w:tblBorders></w:tblPr></w:style>
</w:styles>`

const numberingXml = `<?xml version="1.0" encoding="UTF-8" standalone="yes"?>
<w:numbering ${NS}><w:abstractNum w:abstractNumId="0"><w:multiLevelType w:val="hybridMultilevel"/><w:lvl w:ilvl="0"><w:start w:val="1"/><w:numFmt w:val="bullet"/><w:lvlText w:val="&#61623;"/><w:lvlJc w:val="left"/><w:pPr><w:ind w:left="720" w:hanging="360"/></w:pPr><w:rPr><w:rFonts w:ascii="Symbol" w:hAnsi="Symbol" w:hint="default"/></w:rPr></w:lvl></w:abstractNum><w:abstractNum w:abstractNumId="1"><w:multiLevelType w:val="hybridMultilevel"/><w:lvl w:ilvl="0"><w:start w:val="1"/><w:numFmt w:val="decimal"/><w:lvlText w:val="%1."/><w:lvlJc w:val="left"/><w:pPr><w:ind w:left="720" w:hanging="360"/></w:pPr></w:lvl></w:abstractNum><w:num w:numId="1"><w:abstractNumId w:val="0"/></w:num><w:num w:numId="2"><w:abstractNumId w:val="1"/></w:num></w:numbering>`

/** A trade confirmation letter as Word 2016 saves it to .docx (synthetic content). */
export function wordDocx(): ArrayBuffer {
  const png = Uint8Array.from(atob(PNG_BASE64), (c) => c.charCodeAt(0))
  return zip({
    '[Content_Types].xml': '<?xml version="1.0" encoding="UTF-8" standalone="yes"?><Types xmlns="http://schemas.openxmlformats.org/package/2006/content-types"/>',
    'word/document.xml': `<?xml version="1.0" encoding="UTF-8" standalone="yes"?>\n<w:document ${NS}><w:body>${body}${sectPr}</w:body></w:document>`,
    'word/styles.xml': stylesXml,
    'word/numbering.xml': numberingXml,
    'word/_rels/document.xml.rels': `<?xml version="1.0" encoding="UTF-8" standalone="yes"?>\n<Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships"><Relationship Id="rId3" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/settings" Target="settings.xml"/><Relationship Id="rId2" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/styles" Target="styles.xml"/><Relationship Id="rId1" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/numbering" Target="numbering.xml"/><Relationship Id="rId8" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/header" Target="header1.xml"/><Relationship Id="rId9" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/footer" Target="footer1.xml"/><Relationship Id="rId20" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/hyperlink" Target="https://example.com" TargetMode="External"/></Relationships>`,
    'word/header1.xml': `<?xml version="1.0" encoding="UTF-8" standalone="yes"?>\n<w:hdr ${NS}>${headerXml}</w:hdr>`,
    'word/_rels/header1.xml.rels': `<?xml version="1.0" encoding="UTF-8" standalone="yes"?>\n<Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships"><Relationship Id="rId1" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/image" Target="media/image1.png"/></Relationships>`,
    'word/footer1.xml': `<?xml version="1.0" encoding="UTF-8" standalone="yes"?>\n<w:ftr ${NS}>${footerXml}</w:ftr>`,
    'word/media/image1.png': png,
  })
}

const pngHex = () => [...atob(PNG_BASE64)].map((c) => c.charCodeAt(0).toString(16).padStart(2, '0')).join('')

const rtfRowDef = (cellx: number[]) => `\\trowd \\irow0\\irowband0\\ltrrow\\ts15\\trgaph108\\trleft-108\\trbrdrt\\brdrs\\brdrw10 \\trftsWidth1\\tblind0\\tblindtype3 ${cellx.map((x) => `\\clvertalt\\clbrdrt\\brdrs\\brdrw10 \\cltxlrtb\\clftsWidth3\\clwWidth${x} \\cellx${x}`).join('')}`
const rtfCell = (text: string, pard = '\\ql') => `\\pard\\plain \\ltrpar${pard} \\li0\\ri0\\widctlpar\\intbl\\wrapdefault\\aspalpha\\aspnum\\faauto\\adjustright\\rin0\\lin0 \\rtlch\\fcs1 \\af31507\\afs22\\alang1025 \\ltrch\\fcs0 \\f31506\\fs22\\lang2057\\langfe1033\\cgrid\\langnp2057\\langfenp1033 {\\rtlch\\fcs1 \\af31507 \\ltrch\\fcs0 \\insrsid10842535 ${text}}\\cell `
/** A table row as Word writes it: the row definition first, the cells, then the definition again in front of \row. */
const rtfRow = (cells: string[], cellx: number[]) =>
  `${rtfRowDef(cellx)}${cells.map((c) => rtfCell(c)).join('')}\\pard\\plain \\ltrpar\\ql \\li0\\ri0\\sa160\\sl259\\slmult1\\widctlpar\\intbl\\wrapdefault\\aspalpha\\aspnum\\faauto\\adjustright\\rin0\\lin0 \\rtlch\\fcs1 \\af31507\\afs22\\alang1025 \\ltrch\\fcs0 \\f31506\\fs22\\lang2057\\langfe1033\\cgrid\\langnp2057\\langfenp1033 {\\rtlch\\fcs1 \\af31507 \\ltrch\\fcs0 \\insrsid10842535 ${rtfRowDef(cellx)}\\row }`
const rtfPara = (text: string, extra = '') =>
  `\\pard\\plain \\ltrpar\\ql \\li0\\ri0\\sa160\\sl259\\slmult1\\widctlpar\\wrapdefault\\aspalpha\\aspnum\\faauto\\adjustright\\rin0\\lin0\\itap0 ${extra}\\rtlch\\fcs1 \\af31507\\afs22\\alang1025 \\ltrch\\fcs0 \\f31506\\fs22\\lang2057\\langfe1033\\cgrid\\langnp2057\\langfenp1033 {\\rtlch\\fcs1 \\af31507 \\ltrch\\fcs0 \\insrsid10842535 ${text}}{\\rtlch\\fcs1 \\af31507 \\ltrch\\fcs0 \\insrsid10842535 \\par }`
const rtfField = (instr: string, shown: string) =>
  `{\\field{\\*\\fldinst {\\rtlch\\fcs1 \\af31507 \\ltrch\\fcs0 \\insrsid10842535  ${instr} }}{\\fldrslt {\\rtlch\\fcs1 \\af31507 \\ltrch\\fcs0 \\lang1024\\langfe1024\\noproof\\insrsid10842535 ${shown}}}}`

/** The same letter as Word 2016 saves it to .rtf (synthetic content). */
export function wordRtf(): string {
  const head =
    '{\\rtf1\\adeflang1025\\ansi\\ansicpg1252\\uc1\\adeff31507\\deff0\\stshfdbch31505\\stshfloch31506\\stshfhich31506\\stshfbi31507\\deflang2057\\deflangfe1033\\themelang2057\\themelangfe0\\themelangcs0' +
    '{\\fonttbl{\\f0\\fbidi \\froman\\fcharset0\\fprq2{\\*\\panose 02020603050405020304}Times New Roman;}{\\f3\\fbidi \\froman\\fcharset2\\fprq2{\\*\\panose 05050102010706020507}Symbol;}{\\f37\\fbidi \\fswiss\\fcharset0\\fprq2{\\*\\panose 020f0502020204030204}Calibri;}' +
    '{\\flomajor\\f31500\\fbidi \\froman\\fcharset0\\fprq2{\\*\\panose 02020603050405020304}Times New Roman;}{\\fhimajor\\f31502\\fbidi \\fswiss\\fcharset0\\fprq2{\\*\\panose 020f0302020204030204}Calibri Light;}{\\flominor\\f31506\\fbidi \\fswiss\\fcharset0\\fprq2{\\*\\panose 020f0502020204030204}Calibri;}{\\fbiminor\\f31507\\fbidi \\froman\\fcharset0\\fprq2{\\*\\panose 02020603050405020304}Times New Roman;}}' +
    '{\\colortbl;\\red0\\green0\\blue0;\\red0\\green0\\blue255;\\red47\\green84\\blue150;\\red5\\green99\\blue193;}' +
    '{\\*\\defchp \\f31506\\fs22\\lang2057\\langfe1033\\langfenp1033 }{\\*\\defpap \\ql \\li0\\ri0\\sa160\\sl259\\slmult1\\widctlpar\\wrapdefault\\aspalpha\\aspnum\\faauto\\adjustright\\rin0\\lin0\\itap0 }' +
    '{\\stylesheet{\\ql \\li0\\ri0\\sa160\\sl259\\slmult1\\widctlpar\\wrapdefault\\aspalpha\\aspnum\\faauto\\adjustright\\rin0\\lin0\\itap0 \\rtlch\\fcs1 \\af31507\\afs22\\alang1025 \\ltrch\\fcs0 \\f31506\\fs22\\lang2057\\langfe1033\\cgrid\\langnp2057\\langfenp1033 \\snext0 \\sqformat \\spriority0 Normal;}{\\s1\\ql \\li0\\ri0\\sb240\\keep\\keepn \\b\\fs32 \\sbasedon0 \\snext0 heading 1;}}' +
    '{\\*\\listtable{\\list\\listtemplateid1{\\listlevel\\levelnfc23\\leveltext\\\'01\\u-3913 ?;}{\\listname ;}\\listid1}}{\\*\\listoverridetable{\\listoverride\\listid1\\listoverridecount0\\ls1}}' +
    '{\\*\\rsidtbl \\rsid10842535}{\\mmathPr\\mmathFont34\\mbrkBin0}{\\info{\\title Synthetic}{\\author Verso}{\\creatim\\yr2026\\mo12\\dy6\\hr10\\min0}}' +
    '{\\*\\xmlnstbl {\\xmlns1 http://schemas.microsoft.com/office/word/2003/wordml}}\\paperw11906\\paperh16838\\margl1440\\margr1440\\margt1440\\margb1440\\gutter0\\ltrsect \\widowctrl\\ftnbj\\aenddoc\\trackmoves0\\trackformatting1\\donotembedsysfont1\\relyonvml0\\donotembedlingdata0\\grfdocevents0\\validatexml1\\showplaceholdtext0\\ignoremixedcontent0\\saveinvalidxml0\\showxmlerrors1\\noxlattoyen\\expshrtn\\noultrlspc\\dntblnsbdb\\nospaceforul\\formshade\\horzdoc\\dgmargin\\dghspace180\\dgvspace180\\dghorigin1440\\dgvorigin1440\\dghshow1\\dgvshow1\\jexpand\\viewkind1\\viewscale100\\pgbrdrhead\\pgbrdrfoot\\splytwnine\\ftnlytwnine\\htmautsp\\nolnhtadjtbl\\useltbaln\\alntblind\\lytcalctblwd\\lyttblrtgr\\lnbrkrule\\nobrkwrptbl\\snaptogridincell\\allowfieldendsel\\wrppunct\\asianbrkrule\\rsidroot10842535\\newtblstyruls\\nogrowautofit\\usenormstyforlist\\noindnmbrts\\felnbrelev\\nocxsptable\\indrlsweleven\\noafcnsttbl\\afelev\\utinl\\hwelev\\spltpgpar\\notcvasp\\notbrkcnstfrctbl\\notvatxbx\\krnprsnet\\cachedcolbal \\nouicompat \\fet0{\\*\\wgrffmtfilter 2450}\\nofeaturethrottle1\\ilfomacatclnup0' +
    '\\ltrpar \\sectd \\ltrsect\\linex0\\headery708\\footery708\\colsx708\\endnhere\\sectlinegrid360\\sectdefaultcl\\sftnbj '
  const header =
    '{\\headerr \\ltrpar ' +
    rtfRowDef([4508, 9016]) +
    rtfCell(`{\\*\\shppict{\\pict{\\*\\picprop\\shplid1025{\\sp{\\sn shapeType}{\\sv 75}}}\\picscalex100\\picscaley100\\piccropl0\\piccropr0\\piccropt0\\piccropb0\\picw2540\\pich952\\picwgoal1440\\pichgoal540\\pngblip\\bliptag-1{\\*\\blipuid 0123456789abcdef0123456789abcdef}${pngHex()}}}{\\nonshppict{\\pict\\picscalex100\\picscaley100\\picw2540\\pich952\\picwgoal1440\\pichgoal540\\wmetafile8\\bliptag-1 0100090000}}`) +
    rtfCell('\\b Example Bank Ltd\\b0\\par 1 Synthetic Street, Nicosia', '\\qr') +
    `\\pard\\plain \\ltrpar\\ql \\li0\\ri0\\widctlpar\\intbl\\wrapdefault {\\rtlch\\fcs1 \\af31507 \\ltrch\\fcs0 \\insrsid10842535 ${rtfRowDef([4508, 9016])}\\row }` +
    '\\pard \\ltrpar\\s15\\ql \\li0\\ri0\\widctlpar\\tqc\\tx4513\\tqr\\tx9026\\wrapdefault\\itap0 {\\rtlch\\fcs1 \\af31507 \\ltrch\\fcs0 \\insrsid10842535 \\par }}'
  const footer =
    '{\\footerr \\ltrpar \\pard\\plain \\ltrpar\\s16\\qc \\li0\\ri0\\widctlpar\\tqc\\tx4513\\tqr\\tx9026\\wrapdefault\\itap0 \\rtlch\\fcs1 \\af31507\\afs22\\alang1025 \\ltrch\\fcs0 \\f31506\\fs22 {\\rtlch\\fcs1 \\af31507 \\ltrch\\fcs0 \\insrsid10842535 Page }' +
    rtfField('PAGE   \\\\* MERGEFORMAT', '1') +
    '{\\rtlch\\fcs1 \\af31507 \\ltrch\\fcs0 \\insrsid10842535  of }' +
    rtfField('NUMPAGES   \\\\* MERGEFORMAT', '1') +
    '{\\rtlch\\fcs1 \\af31507 \\ltrch\\fcs0 \\insrsid10842535 \\par }}'
  const listText = (marker: string) => `{\\listtext\\pard\\plain\\ltrpar \\rtlch\\fcs1 \\af31507 \\ltrch\\fcs0 \\f3\\insrsid10842535 \\loch\\af3\\dbch\\af31505\\hich\\f3 ${marker}\\tab}`
  const bodyText =
    rtfPara('Security Trade Confirmation', '\\s1\\keep\\keepn\\sb240 \\b\\fs32\\cf3 ').replace('\\f31506\\fs22', '\\f31502\\fs32\\cf3') +
    rtfPara('Dear \\{\\{customer.name\\}\\},') +
    rtfPara('We confirm the following trade executed on your behalf. Please check the details below.') +
    rtfPara('This is a paragraph with }{\\rtlch\\fcs1 \\ab\\af31507 \\ltrch\\fcs0 \\b\\insrsid10842535 one bold phrase}{\\rtlch\\fcs1 \\af31507 \\ltrch\\fcs0 \\insrsid10842535  in the middle.') +
    rtfPara(
      '{\\shp{\\*\\shpinst\\shpleft6000\\shptop0\\shpright9718\\shpbottom1000\\shpfhdr0\\shpbxcolumn\\shpbxignore\\shpbypara\\shpbyignore\\shpwr2\\shpwrk0\\shpfblwtxt0\\shpz0\\shplid1026{\\sp{\\sn shapeType}{\\sv 202}}{\\sp{\\sn fFitShapeToText}{\\sv 1}}{\\shptxt \\ltrpar \\pard\\plain \\ltrpar\\ql \\li0\\ri0\\widctlpar\\wrapdefault\\itap0 {\\rtlch\\fcs1 \\af31507 \\ltrch\\fcs0 \\insrsid10842535 Reference: \\{\\{trade.reference\\}\\}\\par }}}{\\shprslt{\\*\\do\\dobxcolumn\\dobypara\\dodhgt8192\\dptxbx\\dptxlrtb{\\dptxbxtext\\ltrpar \\pard\\plain Reference: \\{\\{trade.reference\\}\\}\\par }\\dpx6000\\dpy0\\dpxsize3718\\dpysize1000}}}Our reference is shown in the box.',
    ) +
    rtfPara('Trade details', '\\b\\fs26\\cf3 ') +
    rtfRow(['Trade date', '\\{\\{trade.date|date\\}\\}'], [4508, 9016]) +
    rtfRow(['Settlement date', '\\{\\{trade.settlementDate|date\\}\\}'], [4508, 9016]) +
    rtfRow(['ISIN', '\\{\\{trade.isin\\}\\}'], [4508, 9016]) +
    rtfRow(['Quantity', '\\{\\{trade.quantity|number\\}\\}'], [4508, 9016]) +
    rtfPara('') +
    rtfPara('Charges') +
    rtfRow(['\\b Description', '\\b Rate', '\\b Amount'], [4508, 6762, 9016]) +
    rtfRow(['Brokerage', '0.25%', '125.00'], [4508, 6762, 9016]) +
    rtfRow(['Custody', '0.05%', '25.00'], [4508, 6762, 9016]) +
    rtfRow(['Stamp duty', '0.10%', '50.00'], [4508, 6762, 9016]) +
    rtfRow(['\\b Total', '\\b 200.00'], [6762, 9016]) +
    rtfPara('') +
    `${listText("\\'b7")}${rtfPara('First bullet', '\\s34\\fi-360\\li720\\contextualspace\\ls1 ')}` +
    `${listText("\\'b7")}${rtfPara('Second bullet', '\\s34\\fi-360\\li720\\contextualspace\\ls1 ')}` +
    `${listText('1.')}${rtfPara('Step one', '\\s34\\fi-360\\li720\\contextualspace\\ls2 ')}` +
    `${listText('2.')}${rtfPara('Step two', '\\s34\\fi-360\\li720\\contextualspace\\ls2 ')}` +
    rtfPara(
      'Visit }' +
        '{\\field{\\*\\fldinst {\\rtlch\\fcs1 \\af31507 \\ltrch\\fcs0 \\insrsid10842535  HYPERLINK "https://example.com" }{\\rtlch\\fcs1 \\af31507 \\ltrch\\fcs0 \\insrsid10842535 {\\*\\datafield 00d0c9ea79f9bace118c8200aa004ba90b02000000}}}{\\fldrslt {\\rtlch\\fcs1 \\af31507 \\ltrch\\fcs0 \\cs15\\ul\\cf4\\insrsid10842535 https://example.com}}}' +
        '{\\rtlch\\fcs1 \\af31507 \\ltrch\\fcs0 \\insrsid10842535  for terms.',
    ) +
    rtfPara('Yours sincerely,') +
    rtfPara('Operations Department')
  return `${head}${header}${footer}${bodyText}{\\*\\themedata 504b0304}{\\*\\colorschememapping 3c3f786d6c}{\\*\\datastore 0105000002000000}}`
}
