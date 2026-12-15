import { describe, expect, it } from 'vitest'

// Shared synthetic fixtures (also used by the .NET renderer tests).
import layoutRaw from '../../../../../../tests/fixtures/invoice/layout.json?raw'
import sampleRaw from '../../../../../../tests/fixtures/invoice/sample.json?raw'

import { bindingsOf, parseText, usedPaths } from './bindings'
import { commitFrom, createHistory, push, redo, replace, undo } from '@/lib/history'
import { asPageVisibility, DEFAULT_PAGE_SETTINGS, emptyLayout, type Layout, type PositionedElement } from './layout'
import {
  addElement,
  allElements,
  duplicateElement,
  findElement,
  moveBlock,
  nudge,
  removeElement,
  setBandHeight,
  setBandShowOn,
  updatePlacement,
  updateProps,
  updateStyle,
} from './ops'
import { DEFAULT_FORMATS, formatValue, resolvePath } from './sampleValues'
import { arrayPaths, inferSchema, rowFields, scalarPaths, schemaFields } from './schema'
import { elementIdForServerPath, validateDesign } from './validate'

const invoiceLayout = JSON.parse(layoutRaw) as Layout
const sample = JSON.parse(sampleRaw) as Record<string, unknown>
const page = DEFAULT_PAGE_SETTINGS

describe('page-number tokens', () => {
  const footerWith = (text: string): Layout => ({
    layoutSchemaVersion: 1,
    footer: { heightMm: 10, elements: [{ id: 'f', type: 'text', xMm: 0, yMm: 0, widthMm: 60, heightMm: 6, props: { text } }] },
  })

  it('are not data bindings in a header or footer, so they are never "not in the data model"', () => {
    const layout = footerWith('Page {{page}} of {{pages}} · {{invoice.number}}')
    const element = layout.footer!.elements[0]!

    expect(bindingsOf(element).map((b) => b.path)).toEqual(['invoice.number'])
    expect(usedPaths([element])).toEqual(new Set(['invoice.number']))
    const issues = validateDesign(footerWith('Page {{page}} of {{pages}}'), DEFAULT_PAGE_SETTINGS, { type: 'object' })
    expect(issues.filter((i) => i.severity === 'error')).toEqual([])
  })

  it('are ordinary data paths in the body, and with a filter', () => {
    const body: Layout = { layoutSchemaVersion: 1, body: { blocks: [{ id: 'b', type: 'text', props: { text: 'Page {{page}}' } }] } }
    expect(bindingsOf(body.body!.blocks[0]!).map((b) => b.path)).toEqual(['page'])
    expect(bindingsOf(footerWith('{{page|upper}}').footer!.elements[0]!).map((b) => b.path)).toEqual(['page'])
    expect(validateDesign(body, DEFAULT_PAGE_SETTINGS, { type: 'object' }).some((i) => i.code === 'binding.unmapped')).toBe(true)
  })
})

describe('header and footer page rule', () => {
  it('stores the rule on the band, and removes it again for "all" so older layouts round-trip unchanged', () => {
    const base: Layout = { layoutSchemaVersion: 1, footer: { heightMm: 12, elements: [] } }
    const last = setBandShowOn(base, 'footer', 'last')
    expect(last.footer).toEqual({ heightMm: 12, elements: [], showOn: 'last' })
    expect(setBandShowOn(last, 'footer', 'all')).toEqual(base)
    expect(base.footer).not.toHaveProperty('showOn') // the input is never changed
  })

  it('keeps the rule when the band is resized or gets elements, and ignores a band that does not exist', () => {
    const base = setBandShowOn({ layoutSchemaVersion: 1, header: { heightMm: 20, elements: [] } }, 'header', 'not-first')
    expect(setBandHeight(base, 'header', 30).header).toMatchObject({ heightMm: 30, showOn: 'not-first' })
    expect(setBandShowOn({ layoutSchemaVersion: 1 }, 'header', 'first')).toEqual({ layoutSchemaVersion: 1 })
  })

  it('reads an unknown rule as every page', () => {
    expect(asPageVisibility('sometimes')).toBe('all')
    expect(asPageVisibility(undefined)).toBe('all')
    expect(asPageVisibility('not-last')).toBe('not-last')
  })
})

describe('layout operations', () => {
  it('adds header elements inside the band with a unique id', () => {
    const a = addElement(emptyLayout(), page, 'header', 'text', { at: { xMm: 10, yMm: 5 } })
    const b = addElement(a.layout, page, 'header', 'text')
    expect(a.id).toBe('text')
    expect(b.id).toBe('text-2')
    expect(b.layout.header?.heightMm).toBe(40)
    expect(findElement(b.layout, 'text')?.element).toMatchObject({ xMm: 10, yMm: 5, widthMm: 60, heightMm: 10 })
  })

  it('stacks new header elements below existing ones when no position is given', () => {
    let l = addElement(emptyLayout(), page, 'header', 'text').layout // y 0, height 10
    l = addElement(l, page, 'header', 'field', { binding: 'invoice.number' }).layout
    l = addElement(l, page, 'header', 'box').layout // 24 mm: no room below (band 40) → back to the top
    expect(allElements(l).map((e) => (e.element as PositionedElement).yMm)).toEqual([0, 11, 0])
  })

  it('names a new data field after its binding and keeps it inside the band', () => {
    const { layout, id } = addElement(emptyLayout(), page, 'footer', 'field', { binding: 'invoice.number', at: { xMm: 500, yMm: 500 } })
    const el = findElement(layout, id)!.element as PositionedElement
    expect(id).toBe('number')
    expect(el.props).toEqual({ binding: 'invoice.number' })
    expect(el.yMm + el.heightMm).toBeLessThanOrEqual(12)
    expect(el.xMm + el.widthMm).toBeLessThanOrEqual(178)
  })

  it('refuses types a region does not allow', () => {
    expect(() => addElement(emptyLayout(), page, 'body', 'box')).toThrow()
    expect(() => addElement(emptyLayout(), page, 'header', 'table')).toThrow()
  })

  it('inserts body blocks at an index and reorders them', () => {
    let l = addElement(emptyLayout(), page, 'body', 'text').layout
    l = addElement(l, page, 'body', 'divider').layout
    l = addElement(l, page, 'body', 'signature', { index: 0 }).layout
    expect(l.body!.blocks.map((b) => b.id)).toEqual(['signature', 'text', 'divider'])
    l = moveBlock(l, 'signature', 2)
    expect(l.body!.blocks.map((b) => b.id)).toEqual(['text', 'divider', 'signature'])
  })

  it('removes optional props and empty styles instead of storing undefined', () => {
    let l = addElement(emptyLayout(), page, 'body', 'field', { binding: 'a.b' }).layout
    l = updateProps(l, 'b', { filter: 'money' })
    l = updateStyle(l, 'b', { bold: true })
    l = updateProps(l, 'b', { filter: undefined })
    l = updateStyle(l, 'b', { bold: undefined })
    expect(JSON.parse(JSON.stringify(l.body!.blocks[0]))).toEqual({ id: 'b', type: 'field', props: { binding: 'a.b' } })
  })

  it('nudges within the band and rounds to 0.1 mm', () => {
    let l = addElement(emptyLayout(), page, 'header', 'field', { binding: 'x' }).layout
    l = nudge(l, page, 'x', 1.234, 100)
    expect(findElement(l, 'x')!.element).toMatchObject({ xMm: 1.2, yMm: 34 })
  })

  it('duplicates next to the original and deletes', () => {
    const d = duplicateElement(invoiceLayout, 'net')
    expect(d.id).toBe('net-copy')
    expect(d.layout.body!.blocks.map((b) => b.id).slice(1, 3)).toEqual(['net', 'net-copy'])
    expect(findElement(removeElement(d.layout, 'net-copy'), 'net-copy')).toBeUndefined()
  })

  it('never mutates its input', () => {
    const before = JSON.stringify(invoiceLayout)
    updatePlacement(invoiceLayout, 'title', { xMm: 3 })
    setBandHeight(invoiceLayout, 'header', 80)
    removeElement(invoiceLayout, 'lines')
    expect(JSON.stringify(invoiceLayout)).toBe(before)
  })
})

describe('data schema', () => {
  const schema = inferSchema(sample)
  const fields = schemaFields(schema)

  it('infers a schema from sample data, skipping _comment keys and detecting dates and decimals', () => {
    expect(fields.map((f) => f.name)).toEqual(['issuer', 'invoice', 'customer', 'lines', 'totals', 'payment'])
    expect(scalarPaths(fields).find((f) => f.path === 'invoice.date')?.kind).toBe('date')
    // qty is 18450 in one row and 1 in others → integer; unitPrice mixes 0.2185 and 592.04 → number
    expect(rowFields(fields, 'lines').map((f) => `${f.path}:${f.kind}`)).toEqual([
      'description:string',
      'qty:integer',
      'unit:string',
      'unitPrice:number',
      'vatRate:integer',
      'amount:number',
    ])
    expect(arrayPaths(fields).map((f) => f.path)).toEqual(['lines'])
  })

  it('maps every binding of the invoice fixture against the inferred schema', () => {
    const issues = validateDesign(invoiceLayout, page, schema)
    expect(issues.filter((i) => i.severity === 'error')).toEqual([])
  })

  it('reports unmapped bindings as errors, including text tokens and table columns', () => {
    let l = updateProps(invoiceLayout, 'inv-po', { binding: 'invoice.purchaseOrder' })
    l = updateProps(l, 'payment', { text: 'Ref {{payment.ref}}' })
    const lines = findElement(l, 'lines')!.element
    if (lines.type !== 'table') throw new Error()
    l = updateProps(l, 'lines', { columns: [...lines.props.columns, { header: 'X', binding: 'nope' }] })
    const unmapped = validateDesign(l, page, schema).filter((i) => i.code === 'binding.unmapped')
    expect(unmapped.map((i) => i.elementId)).toEqual(['inv-po', 'lines', 'payment'])
    expect(unmapped[1]!.message).toContain('lines[].nope')
  })

  it('treats a new template with an empty schema as having every binding unmapped', () => {
    const { layout } = addElement(emptyLayout(), page, 'body', 'field', { binding: 'invoice.number' })
    expect(validateDesign(layout, page, { type: 'object' }).map((i) => i.code)).toEqual(['binding.unmapped'])
  })
})

describe('structural validation (mirrors LayoutParser)', () => {
  it('reports duplicate ids, malformed tokens, missing bindings, bad images and column widths', () => {
    const l: Layout = {
      layoutSchemaVersion: 1,
      body: {
        blocks: [
          { id: 'a', type: 'text', props: { text: 'Hi {{bad path}}' } },
          { id: 'a', type: 'field', props: { binding: '' } },
          { id: 'img', type: 'image', props: { src: 'https://example.com/x.png' } },
          { id: 't', type: 'table', props: { binding: 'lines', columns: [{ header: 'A', binding: 'x', widthPct: 70 }, { header: 'B', binding: 'y', widthPct: 40 }] } },
        ],
      },
    }
    const codes = validateDesign(l, page, inferSchema({ lines: [{ x: 1, y: 2 }] })).map((i) => `${i.elementId}:${i.code}`)
    expect(codes).toEqual(['a:token.malformed', 'a:id.duplicate', 'a:binding.required', 'img:image.format', 't:columns.width'])
  })

  it('accepts a shared image by key, and refuses a bad key or a picture of its own as well (ADR 0050)', () => {
    const l: Layout = {
      layoutSchemaVersion: 1,
      body: {
        blocks: [
          { id: 'ok', type: 'image', props: { shared: 'logo' } },
          { id: 'empty', type: 'image', props: { shared: '' } },
          { id: 'upper', type: 'image', props: { shared: 'Logo' } },
          { id: 'both', type: 'image', props: { shared: 'logo', src: 'data:image/png;base64,AAAA' } },
        ],
      },
    }
    const codes = validateDesign(l, page, { type: 'object' }).map((i) => `${i.elementId}:${i.code}`)
    expect(codes).toEqual(['empty:image.shared', 'upper:image.shared', 'both:image.both'])
  })

  it('warns when a header element is cut off by its band', () => {
    const l = setBandHeight(invoiceLayout, 'header', 30)
    const clipped = validateDesign(l, page, inferSchema(sample)).filter((i) => i.code === 'position.clipped')
    expect(clipped.every((i) => i.severity === 'warning')).toBe(true)
    expect(clipped.map((i) => i.elementId)).toContain('billto-box')
  })

  it('maps server error paths to element ids', () => {
    expect(elementIdForServerPath(invoiceLayout, 'layout.header.elements[2].props.text')).toBe('title')
    expect(elementIdForServerPath(invoiceLayout, 'layout.body.blocks[0].props.columns')).toBe('lines')
    expect(elementIdForServerPath(invoiceLayout, 'pageSettings.marginsMm.top')).toBeUndefined()
  })
})

describe('bindings', () => {
  it('parses text tokens like the server', () => {
    expect(parseText('Due {{ invoice.dueDate | date }}!{{x|nope}}')).toEqual([
      { kind: 'literal', text: 'Due ' },
      { kind: 'token', path: 'invoice.dueDate', filter: 'date', raw: '{{ invoice.dueDate | date }}' },
      { kind: 'literal', text: '!' },
      { kind: 'malformed', raw: '{{x|nope}}' },
    ])
  })

  it('collects absolute paths, with table columns under their array', () => {
    const paths = usedPaths(allElements(invoiceLayout).map((l) => l.element))
    expect(paths).toContain('lines.unitPrice')
    expect(paths).toContain('issuer.vatNumber')
    expect(bindingsOf(findElement(invoiceLayout, 'logo')!.element)).toEqual([])
  })
})

describe('sample values', () => {
  it('formats with given format settings like the server (ADR 0049)', () => {
    const european = {
      ...DEFAULT_FORMATS,
      datePattern: 'dd/MM/yyyy',
      timePattern: 'hh:mm tt',
      dateTimePattern: 'dd.MM.yyyy HH:mm',
      decimalSeparator: ',',
      thousandsSeparator: '.',
      currencyPosition: 'after',
      currencySpaced: true,
    }
    expect(formatValue(1234.5, 'money', european)).toBe('1.234,50 €')
    expect(formatValue(-12, 'money', european)).toBe('-12,00 €')
    expect(formatValue(18450.25, 'number', european)).toBe('18.450,25')
    expect(formatValue('2026-11-02', 'date', european)).toBe('02/11/2026')
    expect(formatValue('2026-11-02T14:05:00+02:00', 'time', european)).toBe('02:05 PM')
    expect(formatValue('2026-11-02T23:30:00Z', 'datetime', european)).toBe('02.11.2026 23:30')
    expect(formatValue('2026-11-02', 'date', { ...DEFAULT_FORMATS, datePattern: 'MMMM yy' })).toBe('November 26')
  })

  it('formats like the server filters', () => {
    expect(formatValue(5516.69, 'money')).toBe('€5,516.69')
    expect(formatValue(-12, 'money')).toBe('-€12.00')
    expect(formatValue('2026-11-02', 'date')).toBe('02 Nov 2026')
    expect(formatValue(18450, 'number')).toBe('18,450')
    expect(formatValue({}, undefined)).toBeUndefined()
    expect(formatValue('2026-11-02T14:05:00+02:00', 'time')).toBe('14:05')
    expect(formatValue('2026-11-02', 'datetime')).toBe('02 Nov 2026 00:00')
    expect(formatValue('2026-11-02', 'time')).toBe('2026-11-02')
    expect(formatValue('14:05', 'time')).toBe('14:05')
    expect(formatValue('14:05', 'datetime')).toBe('14:05')
    expect(resolvePath(sample, 'customer.name')).toBe('Kestrel Logistics Ltd')
    expect(resolvePath(sample, 'customer.missing')).toBeUndefined()
  })
})

describe('history', () => {
  it('undoes and redoes, and records a drag as one step', () => {
    let h = createHistory(1)
    h = push(h, 2)
    h = push(h, 3)
    h = undo(h)
    expect(h.present).toBe(2)
    h = redo(h)
    expect(h.present).toBe(3)

    const origin = h.present
    h = replace(h, 4)
    h = replace(h, 5)
    h = commitFrom(h, origin)
    expect(h.present).toBe(5)
    expect(undo(h).present).toBe(3)
    expect(push(h, 5)).toBe(h)
  })
})
