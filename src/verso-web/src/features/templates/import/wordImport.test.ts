import { describe, expect, it } from 'vitest'

import { validateDesign } from '../model/validate'
import type { FlowBlock, GridProps, PositionedElement } from '../model/layout'
import { importDocument } from './index'
import { asFile, docx, imagePara, para, table, zip } from './testFiles'
import { wordDocx, wordRtf } from './wordFixtures'

type Design = Awaited<ReturnType<typeof importDocument>>

const structuralErrors = (design: Design) =>
  validateDesign(design.layout, design.pageSettings, { type: 'object' }).filter((i) => i.severity === 'error' && i.code !== 'binding.unmapped')
const texts = (items: (FlowBlock | PositionedElement)[] | undefined) => (items ?? []).filter((b) => b.type === 'text').map((b) => (b.props as { text: string }).text)
const allText = (design: Design) => [...texts(design.layout.header?.elements), ...texts(design.layout.body?.blocks), ...texts(design.layout.footer?.elements)].join('\n')

/** What a trade confirmation letter as Word saves it (DOCX and RTF alike) must become. */
function expectLetter(design: Design) {
  const body = design.layout.body!.blocks

  // The letterhead table: logo on the left, the bank's address on the right, side by side.
  const header = design.layout.header!.elements
  const logo = header.find((e) => e.type === 'image')!
  const address = header.find((e) => e.type === 'text' && (e.props as { text: string }).text.includes('Example Bank Ltd'))!
  expect(logo).toBeDefined()
  expect(address).toBeDefined()
  expect(address.xMm).toBeGreaterThan(logo.xMm + logo.widthMm)
  expect(address.yMm).toBe(logo.yMm)
  expect(address.props).toMatchObject({ style: { align: 'right' } })

  // Page numbers count on every page; no field code is left in the text.
  expect(texts(design.layout.footer!.elements)).toEqual(['Page {{page}} of {{pages}}'])
  expect(allText(design)).not.toMatch(/MERGEFORMAT|HYPERLINK|PAGE\s/)
  expect(allText(design)).toContain('Visit https://example.com for terms.')

  // The label / value table stays a table (a fixed one), every row, with the borders it draws.
  const grid = body.find((b) => b.type === 'grid')!
  const gridProps = grid.props as GridProps
  expect(gridProps.columns).toHaveLength(2)
  expect(gridProps.rows.map((r) => r.cells.map((c) => c.text))).toEqual([
    ['Trade date', '{{trade.date|date}}'],
    ['Settlement date', '{{trade.settlementDate|date}}'],
    ['ISIN', '{{trade.isin}}'],
    ['Quantity', '{{trade.quantity|number}}'],
  ])
  expect(gridProps.borders).toBeUndefined()

  // The charges table repeats over a list; its rows are not bold like its headings; the total row stays below it.
  const tables = body.filter((b) => b.type === 'table')
  expect(tables).toHaveLength(1)
  expect(tables[0]!.props).toMatchObject({ binding: 'items', columns: [{ header: 'Description' }, { header: 'Rate', align: 'right' }, { header: 'Amount', align: 'right' }] })
  expect((tables[0]!.props as { style?: { bold?: boolean } }).style?.bold).toBeUndefined()
  const after = body[body.indexOf(tables[0]!) + 1]!
  expect(after).toMatchObject({ type: 'text', props: { text: 'Total: 200.00', style: { bold: true, align: 'right' } } })

  // Lists keep their bullets and numbers, in one block.
  expect(texts(body)).toContain('• First bullet\n• Second bullet\n1. Step one\n2. Step two')

  // A text box's text is kept.
  expect(allText(design)).toContain('Reference: {{trade.reference}}')

  // Paragraph spacing comes across instead of every paragraph running together.
  const intro = body.find((b) => b.type === 'text' && (b.props as { text: string }).text.startsWith('We confirm'))!
  expect(intro.spaceBeforeMm).toBeCloseTo(2.8, 1)

  expect(design.layout.header?.showOn).toBeUndefined()
  expect(structuralErrors(design)).toEqual([])
}

describe('importing documents as Word saves them', () => {
  it('reads a Word DOCX letter: letterhead, label / value table, list table with total, lists, text box, page numbers', async () => {
    const design = await importDocument(asFile(wordDocx(), 'letter.docx'))
    expectLetter(design)
    expect(design.layout.body!.blocks[0]).toMatchObject({ props: { text: 'Security Trade Confirmation', style: { fontSizePt: 16, color: '#2F5496' } } })
    expect(design.report.join(' ')).toMatch(/text boxes/)
  })

  it('reads the same letter saved by Word as RTF', async () => {
    const design = await importDocument(asFile(wordRtf(), 'letter.rtf'))
    expectLetter(design)
  })
})

describe('telling list tables from layout tables', () => {
  const columnsOf = async (rows: string[][], header = '') => {
    const design = await importDocument(asFile(docx({ body: header + table(rows, [3000, 3000, 3000].slice(0, rows[0]!.length)) }), 't.docx'))
    return design.layout.body?.blocks ?? []
  }

  it('keeps a two-column label / value table as a fixed table, every row', async () => {
    const blocks = await columnsOf([
      ['Account', '{{account.number}}'],
      ['Currency:', 'EUR'],
      ['Branch', 'Nicosia'],
    ])
    expect(blocks).toHaveLength(1)
    expect(blocks[0]).toMatchObject({ id: 'grid1', type: 'grid' })
    const props = blocks[0]!.props as GridProps
    expect(props.columns).toEqual([{ widthPct: 50 }, { widthPct: 50 }])
    expect(props.rows.map((r) => r.cells.map((c) => c.text))).toEqual([
      ['Account', '{{account.number}}'],
      ['Currency:', 'EUR'],
      ['Branch', 'Nicosia'],
    ])
  })

  it('treats a bold heading row above plain rows as a list', async () => {
    const bold = (t: string) => `<w:p><w:r><w:rPr><w:b/></w:rPr><w:t>${t}</w:t></w:r></w:p>`
    const plain = (t: string) => `<w:p><w:r><w:t>${t}</w:t></w:r></w:p>`
    const row = (cells: string[]) => `<w:tr>${cells.map((c) => `<w:tc>${c}</w:tc>`).join('')}</w:tr>`
    const xml = `<w:tbl>${row([bold('Date'), bold('Amount')])}${row([plain('01/12/2026'), plain('10.00')])}${row([plain('02/12/2026'), plain('20.00')])}</w:tbl>`
    const design = await importDocument(asFile(docx({ body: xml }), 'b.docx'))
    expect(design.layout.body!.blocks).toMatchObject([{ type: 'table', props: { columns: [{ header: 'Date', binding: 'date' }, { header: 'Amount', binding: 'amount', align: 'right' }] } }])
  })

  it('treats a heading row marked "Repeat as header row" as a list, also in RTF', async () => {
    const row = (cells: string[], hdr = '') => `\\trowd${hdr}\\cellx3000\\cellx6000 ${cells.map((c) => `\\pard\\intbl ${c}\\cell`).join('')}\\row`
    const design = await importDocument(asFile(`{\\rtf1\\ansi ${row(['Name', 'City'], '\\trhdr')}${row(['Anna', 'Limassol'])}\\pard\\par}`, 'h.rtf'))
    expect(design.layout.body!.blocks).toMatchObject([{ type: 'table', props: { columns: [{ header: 'Name' }, { header: 'City' }] } }])
  })

  it('keeps the cells of a one-row layout table side by side', async () => {
    const blocks = await columnsOf([['From: Example Bank', 'To: {{customer.name}}']])
    expect(blocks).toMatchObject([{ type: 'grid', props: { rows: [{ cells: [{ text: 'From: Example Bank' }, { text: 'To: {{customer.name}}' }] }] } }])
  })

  it('puts a picture inside a body table cell above the table', async () => {
    const xml = `<w:tbl><w:tr><w:tc>${imagePara}</w:tc><w:tc>${para('Example Bank Ltd')}</w:tc></w:tr></w:tbl>`
    const design = await importDocument(asFile(docx({ body: xml, withImage: true }), 'img.docx'))
    expect(design.layout.body!.blocks.map((b) => b.type)).toEqual(['image', 'grid'])
  })
})

describe('layout tables become fixed tables', () => {
  const cell = (text: string, tcPr = '') => `<w:tc>${tcPr ? `<w:tcPr>${tcPr}</w:tcPr>` : ''}${para(text)}</w:tc>`
  const grid = (widths: number[]) => `<w:tblGrid>${widths.map((w) => `<w:gridCol w:w="${w}"/>`).join('')}</w:tblGrid>`
  const gridOf = (design: Design) => design.layout.body!.blocks.find((b) => b.type === 'grid')!.props as GridProps

  it('keeps cells merged across columns (DOCX gridSpan), without borders when the table has none', async () => {
    const xml = `<w:tbl>${grid([3000, 6000])}<w:tr>${cell('Banner', '<w:gridSpan w:val="2"/>')}</w:tr><w:tr>${cell('Reference')}${cell('{{trade.reference}}')}</w:tr></w:tbl>`
    const design = await importDocument(asFile(docx({ body: xml }), 'm.docx'))
    const props = gridOf(design)
    expect(props.columns).toEqual([{ widthPct: 33 }, { widthPct: 66 }])
    expect(props.rows).toEqual([{ cells: [{ text: 'Banner', span: 2 }] }, { cells: [{ text: 'Reference' }, { text: '{{trade.reference}}' }] }])
    expect(props.borders).toBe('none')
    expect(structuralErrors(design)).toEqual([])
  })

  it('works out merged cells from RTF cell edges, and reads cell borders', async () => {
    const rtf =
      '{\\rtf1\\ansi \\trowd\\clbrdrb\\brdrs\\cellx9000 \\pard\\intbl Banner\\cell\\row' +
      '\\trowd\\clbrdrb\\brdrs\\cellx3000\\clbrdrb\\brdrs\\cellx9000 \\pard\\intbl Reference\\cell\\pard\\intbl Value\\cell\\row\\pard\\par}'
    const design = await importDocument(asFile(rtf, 'm.rtf'))
    const props = gridOf(design)
    expect(props.columns).toEqual([{ widthPct: 33 }, { widthPct: 66 }])
    expect(props.rows.map((r) => r.cells.map((c) => [c.text, c.span ?? 1]))).toEqual([[['Banner', 2]], [['Reference', 1], ['Value', 1]]])
    expect(props.borders).toBeUndefined()
    expect(structuralErrors(design)).toEqual([])
  })

  it('joins the sliver columns Word leaves in its grid with a neighbour', async () => {
    const xml = `<w:tbl>${grid([3000, 100, 6000])}<w:tr>${cell('Label')}${cell('')}${cell('Value')}</w:tr><w:tr>${cell('Banner', '<w:gridSpan w:val="3"/>')}</w:tr></w:tbl>`
    const design = await importDocument(asFile(docx({ body: xml }), 's.docx'))
    const props = gridOf(design)
    expect(props.columns).toHaveLength(2)
    expect(props.rows.map((r) => r.cells.map((c) => [c.text, c.span ?? 1]))).toEqual([[['Label', 1], ['Value', 1]], [['Banner', 2]]])
  })

  it('fills a row that is short of the grid, and joins columns beyond the twelve a fixed table has', async () => {
    const wide = Array.from({ length: 14 }, (_, k) => `C${k + 1}`)
    const xml = `<w:tbl>${grid(wide.map(() => 600))}<w:tr>${wide.map((t) => cell(t)).join('')}</w:tr><w:tr>${cell('Only one')}</w:tr></w:tbl>`
    const design = await importDocument(asFile(docx({ body: xml }), 'w.docx'))
    const props = gridOf(design)
    expect(props.columns).toHaveLength(12)
    expect(props.rows[0]!.cells.map((c) => c.text).join(' ')).toContain('C14')
    expect(props.rows[1]!.cells.reduce((n, c) => n + (c.span ?? 1), 0)).toBe(12)
    expect(structuralErrors(design)).toEqual([])
  })
})

describe('highlighted placeholders', () => {
  const hl = (t: string) => `<w:r><w:rPr><w:highlight w:val="yellow"/></w:rPr><w:t xml:space="preserve">${t}</w:t></w:r>`
  const run = (t: string) => `<w:r><w:t xml:space="preserve">${t}</w:t></w:r>`

  it('turns a highlighted [label] into a data field in DOCX, also split over runs, and leaves other brackets alone', async () => {
    const body =
      `<w:p>${run('Dear ')}${hl('[Client Name]')}${run(', see [note 1].')}</w:p>` +
      `<w:p>${run('Account ')}${run('[')}${hl('ACCOUNT NO')}${run(']')}</w:p>` +
      `<w:tbl><w:tr>${`<w:tc><w:p>${run('Trade date')}</w:p></w:tc><w:tc><w:p>${hl('[DD/MM/YYYY]')}</w:p></w:tc>`}</w:tr></w:tbl>`
    const design = await importDocument(asFile(docx({ body }), 'p.docx'))
    expect(texts(design.layout.body!.blocks)).toEqual(['Dear {{clientName}}, see [note 1].\nAccount {{accountNo}}'])
    expect((design.layout.body!.blocks[1]!.props as GridProps).rows[0]!.cells[1]!.text).toBe('{{ddMmYyyy}}')
    expect(design.report.join(' ')).toMatch(/Highlighted placeholders .*\{\{clientName\}\}/)
    expect(JSON.stringify(design.layout)).not.toMatch(/[]/)
  })

  it('reads RTF highlighting (\\highlightN)', async () => {
    const design = await importDocument(asFile('{\\rtf1\\ansi \\pard Settles on {\\highlight7 [Settlement Date]} at [10:00].\\par}', 'p.rtf'))
    expect(texts(design.layout.body!.blocks)).toEqual(['Settles on {{settlementDate}} at [10:00].'])
  })
})

describe('shaded table cells', () => {
  const shadedCell = (text: string, rPr = '') =>
    `<w:tc><w:tcPr><w:shd w:val="clear" w:color="auto" w:fill="1F3864"/></w:tcPr><w:p><w:r><w:rPr>${rPr}</w:rPr><w:t>${text}</w:t></w:r></w:p></w:tc>`

  it('draws a shaded footer cell as a filled box behind its text, which Word shows white when its colour is automatic', async () => {
    const footer = `<w:tbl><w:tr>${shadedCell('info@example.com')}${shadedCell('Tel. 123', '<w:color w:val="FFFFFF"/>')}</w:tr></w:tbl>`
    const design = await importDocument(asFile(docx({ body: para('Body'), footer }), 'f.docx'))
    const elements = design.layout.footer!.elements
    expect(elements.map((e) => e.type)).toEqual(['box', 'text', 'box', 'text'])
    expect(elements[0]).toMatchObject({ props: { fill: '#1F3864' } })
    expect(elements[1]).toMatchObject({ props: { text: 'info@example.com', style: { color: '#FFFFFF' } } })
    expect(elements[3]).toMatchObject({ props: { text: 'Tel. 123', style: { color: '#FFFFFF' } } })
    expect(elements[0]!.yMm).toBe(elements[1]!.yMm)
    expect(structuralErrors(design)).toEqual([])
  })

  it('keeps the shading of a body layout table cell, with its white (or automatic) text white', async () => {
    const body = `<w:tbl><w:tr>${shadedCell('TRADE CONFIRMATION', '<w:b/><w:color w:val="FFFFFF"/>')}${shadedCell('Automatic colour')}</w:tr></w:tbl>`
    const design = await importDocument(asFile(docx({ body }), 'b.docx'))
    expect(design.layout.body!.blocks).toMatchObject([
      {
        type: 'grid',
        props: { style: { color: '#FFFFFF' }, rows: [{ cells: [{ text: 'TRADE CONFIRMATION', fill: '#1F3864', style: { bold: true } }, { text: 'Automatic colour', fill: '#1F3864' }] }] },
      },
    ])
    expect(structuralErrors(design)).toEqual([])
  })

  it('gives white text on a shaded cell of a list table the shading colour, so it does not vanish', async () => {
    const row = (cells: string) => `<w:tr>${cells}</w:tr>`
    const plain = (t: string) => `<w:tc>${para(t)}</w:tc>`
    const body = `<w:tbl>${row(plain('Description') + plain('Amount'))}${row(shadedCell('{{description}}', '<w:color w:val="FFFFFF"/>') + plain('{{amount}}'))}</w:tbl>`
    const design = await importDocument(asFile(docx({ body }), 'l.docx'))
    expect(design.layout.body!.blocks[0]).toMatchObject({ type: 'table', props: { style: { color: '#1F3864' } } })
    expect(design.report.join(' ')).toMatch(/shaded table cell/)
  })

  it('reads RTF cell shading (\\clcbpat)', async () => {
    const design = await importDocument(
      asFile('{\\rtf1\\ansi{\\colortbl;\\red255\\green255\\blue255;\\red31\\green56\\blue100;}{\\footer \\trowd\\clcbpat2\\cellx5000 \\pard\\intbl Footer text\\cell\\row\\pard\\par}\\pard Body\\par}', 's.rtf'),
    )
    expect(design.layout.footer!.elements).toMatchObject([{ type: 'box', props: { fill: '#1F3864' } }, { type: 'text', props: { text: 'Footer text', style: { color: '#FFFFFF' } } }])
  })
})

describe('a different first page', () => {
  it('imports a first-page-only letterhead and shows it on the first page only', async () => {
    const ns = 'xmlns:w="http://schemas.openxmlformats.org/wordprocessingml/2006/main" xmlns:r="http://schemas.openxmlformats.org/officeDocument/2006/relationships"'
    const pkg = (refs: string, parts: Record<string, string>) =>
      zip({
        'word/document.xml': `<?xml version="1.0"?><w:document ${ns}><w:body>${para('Body')}<w:sectPr>${refs}<w:titlePg/></w:sectPr></w:body></w:document>`,
        'word/_rels/document.xml.rels': `<?xml version="1.0"?><Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships"><Relationship Id="rId5" Target="header1.xml" Type="x"/><Relationship Id="rId6" Target="header2.xml" Type="x"/></Relationships>`,
        ...Object.fromEntries(Object.entries(parts).map(([k, v]) => [`word/${k}`, `<?xml version="1.0"?><w:hdr ${ns}>${v}</w:hdr>`])),
      })

    const firstOnly = await importDocument(asFile(pkg('<w:headerReference w:type="first" r:id="rId6"/>', { 'header2.xml': para('Letterhead') }), 'a.docx'))
    expect(firstOnly.layout.header).toMatchObject({ showOn: 'first', elements: [{ props: { text: 'Letterhead' } }] })

    const laterPages = await importDocument(asFile(pkg('<w:headerReference w:type="default" r:id="rId5"/>', { 'header1.xml': para('Continued') }), 'b.docx'))
    expect(laterPages.layout.header).toMatchObject({ showOn: 'not-first', elements: [{ props: { text: 'Continued' } }] })

    const both = await importDocument(
      asFile(pkg('<w:headerReference w:type="default" r:id="rId5"/><w:headerReference w:type="first" r:id="rId6"/>', { 'header1.xml': para('Continued'), 'header2.xml': para('Letterhead') }), 'c.docx'),
    )
    expect(both.layout.header).toMatchObject({ showOn: 'first', elements: [{ props: { text: 'Letterhead' } }] })
    expect(both.report.join(' ')).toMatch(/different header on its first page/)
  })

  it('reads an RTF first-page header (\\titlepg, \\headerf)', async () => {
    const design = await importDocument(asFile('{\\rtf1\\ansi \\titlepg{\\headerf\\pard Letterhead\\par}\\pard Body\\par}', 'f.rtf'))
    expect(design.layout.header).toMatchObject({ showOn: 'first', elements: [{ props: { text: 'Letterhead' } }] })
  })
})
