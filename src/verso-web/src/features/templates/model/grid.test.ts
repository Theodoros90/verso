import { describe, expect, it } from 'vitest'

import { bindingsOf } from './bindings'
import { DEFAULT_PAGE_SETTINGS, emptyLayout, type GridProps, type Layout } from './layout'
import {
  addElement,
  canPlace,
  cellAtColumn,
  gridInsertColumn,
  gridInsertRow,
  gridMergeRight,
  gridRemoveColumn,
  gridRemoveRow,
  gridSetCell,
  gridSplitCell,
} from './ops'
import { inferSchema } from './schema'
import { validateDesign } from './validate'

const page = DEFAULT_PAGE_SETTINGS

function gridLayout(props: GridProps): Layout {
  return { layoutSchemaVersion: 1, body: { blocks: [{ id: 'g', type: 'grid', props }] } }
}

const twoByTwo: GridProps = {
  columns: [{ widthPct: 40 }, {}],
  rows: [
    { cells: [{ text: 'Banner', span: 2, fill: '#1F3864' }] },
    { cells: [{ text: 'Reference' }, { text: '{{trade.ref}}' }] },
  ],
}

describe('fixed table (grid)', () => {
  it('is a body-only element with a default two-column table', () => {
    expect(canPlace('grid', 'body')).toBe(true)
    expect(canPlace('grid', 'header')).toBe(false)
    expect(canPlace('grid', 'footer')).toBe(false)
    const { layout, id } = addElement(emptyLayout(), page, 'body', 'grid')
    const block = layout.body!.blocks.find((b) => b.id === id)!
    expect(block.type).toBe('grid')
    expect(validateDesign(layout, page, {}).filter((i) => i.severity === 'error')).toEqual([])
  })

  it('binds the tokens of its cells, page tokens included (the body has no page numbers)', () => {
    const layout = gridLayout({ columns: [{}], rows: [{ cells: [{ text: '{{trade.ref}} of {{page}}' }] }] })
    expect(bindingsOf(layout.body!.blocks[0]!).map((b) => [b.path, b.where])).toEqual([
      ['trade.ref', 'row 1, cell 1'],
      ['page', 'row 1, cell 1'],
    ])
  })

  it('is valid when the spans cover the columns and the bindings are mapped', () => {
    const schema = inferSchema({ trade: { ref: 'T-1' } })
    expect(validateDesign(gridLayout(twoByTwo), page, schema)).toEqual([])
    const unmapped = validateDesign(gridLayout(twoByTwo), page, inferSchema({}))
    expect(unmapped).toContainEqual(expect.objectContaining({ code: 'binding.unmapped', elementId: 'g', field: 'rows' }))
  })

  it('mirrors the server rules for spans, widths, colours, tokens and limits', () => {
    const codes = (props: GridProps) => validateDesign(gridLayout(props), page, inferSchema({ a: 1 })).map((i) => i.code)
    expect(codes({ columns: [{}, {}], rows: [{ cells: [{ text: 'only one' }] }] })).toContain('grid.cells')
    expect(codes({ columns: [], rows: [{ cells: [] }] })).toContain('grid.columns')
    expect(codes({ columns: [{}], rows: [] })).toContain('grid.rows')
    expect(codes({ columns: [{ widthPct: 60 }, { widthPct: 50 }], rows: [{ cells: [{ text: 'a' }, { text: 'b' }] }] })).toContain('columns.width')
    expect(codes({ columns: [{}], rows: [{ cells: [{ text: 'a', fill: 'url(x)' }] }] })).toContain('color')
    expect(codes({ columns: [{}, {}], rows: [{ cells: [{ text: 'a', span: 1.5 }, { text: 'b' }] }] })).toContain('grid.span')
    expect(codes({ columns: [{}], rows: [{ cells: [{ text: '{{ bad path }}x{{a|nope}}' }] }] })).toContain('token.malformed')
    expect(codes({ columns: [{}], rows: [{ cells: [{ text: 'x'.repeat(2001) }] }] })).toContain('grid.text')
    expect(codes({ columns: Array.from({ length: 13 }, () => ({})), rows: [{ cells: Array.from({ length: 13 }, () => ({ text: '' })) }] })).toContain('grid.columns')
    const many: GridProps = { columns: Array.from({ length: 12 }, () => ({})), rows: Array.from({ length: 101 }, () => ({ cells: Array.from({ length: 12 }, () => ({ text: '' })) })) }
    expect(codes(many)).toContain('grid.too_many')
  })

  it('inserts and removes columns, growing or shrinking merged cells instead of splitting them', () => {
    const wider = gridInsertColumn(twoByTwo, 1)
    expect(wider.columns).toHaveLength(3)
    expect(wider.rows[0]!.cells).toEqual([{ text: 'Banner', span: 3, fill: '#1F3864' }])
    expect(wider.rows[1]!.cells.map((c) => c.text)).toEqual(['Reference', '', '{{trade.ref}}'])
    const atEnd = gridInsertColumn(twoByTwo, 2)
    expect(atEnd.rows[0]!.cells.map((c) => [c.text, c.span])).toEqual([['Banner', 2], ['', undefined]])
    const narrower = gridRemoveColumn(twoByTwo, 0)
    expect(narrower.columns).toEqual([{}])
    expect(narrower.rows[0]!.cells).toEqual([{ text: 'Banner', fill: '#1F3864' }])
    expect(narrower.rows[1]!.cells).toEqual([{ text: '{{trade.ref}}' }])
    expect(gridRemoveColumn(narrower, 0)).toBe(narrower)
  })

  it('merges, splits and edits cells, and adds rows shaped like their neighbour', () => {
    const merged = gridMergeRight(twoByTwo, 1, 0)
    expect(merged.rows[1]!.cells).toEqual([{ text: 'Reference\n{{trade.ref}}', span: 2 }])
    const split = gridSplitCell(merged, 1, 0)
    expect(split.rows[1]!.cells).toEqual([{ text: 'Reference\n{{trade.ref}}' }, { text: '' }])
    expect(cellAtColumn(twoByTwo.rows[0]!, 1)).toBe(0)
    expect(cellAtColumn(twoByTwo.rows[1]!, 1)).toBe(1)
    const edited = gridSetCell(twoByTwo, 0, 0, { fill: undefined, style: { bold: true } })
    expect(edited.rows[0]!.cells[0]).toEqual({ text: 'Banner', span: 2, style: { bold: true } })
    const added = gridInsertRow(twoByTwo, 2)
    expect(added.rows[2]!.cells).toEqual([{ text: '' }, { text: '' }])
    expect(gridRemoveRow(added, 2)).toEqual(twoByTwo)
    expect(twoByTwo.rows[1]!.cells).toHaveLength(2) // inputs are never changed
  })
})
