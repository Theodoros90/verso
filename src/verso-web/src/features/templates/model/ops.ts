/**
 * Pure layout edits. Every function returns a new layout and leaves the input untouched, so the
 * designer can keep old layouts for undo. Untouched parts keep their identity and exact content,
 * which is what makes save → reload round-trip exactly.
 */
import {
  ALLOWED_TYPES,
  EMAIL_TYPES,
  contentWidthMm,
  MAX_COORDINATE_MM,
  MAX_REGION_HEIGHT_MM,
  type ElementContent,
  type ElementType,
  type FlowBlock,
  type GridCell,
  type GridProps,
  type GridRow,
  type Layout,
  type LayoutElement,
  type PageSettings,
  type PageVisibility,
  type PositionedElement,
  type Region,
  type Condition,
} from './layout'

export interface Located {
  region: Region
  index: number
  element: LayoutElement
}

export function regionItems(layout: Layout, region: Region): LayoutElement[] {
  if (region === 'body') return layout.body?.blocks ?? []
  return layout[region]?.elements ?? []
}

export function allElements(layout: Layout): Located[] {
  const result: Located[] = []
  for (const region of ['header', 'body', 'footer'] as Region[]) {
    regionItems(layout, region).forEach((element, index) => result.push({ region, index, element }))
  }
  return result
}

export function findElement(layout: Layout, id: string): Located | undefined {
  return allElements(layout).find((l) => l.element.id === id)
}

function withRegionItems(layout: Layout, region: Region, items: LayoutElement[]): Layout {
  if (region === 'body') return { ...layout, body: { ...(layout.body ?? {}), blocks: items as FlowBlock[] } }
  const existing = layout[region]
  return { ...layout, [region]: { heightMm: existing?.heightMm ?? defaultBandHeight(region), ...existing, elements: items as PositionedElement[] } }
}

export function defaultBandHeight(region: Region): number {
  return region === 'header' ? 40 : 12
}

const ID_PATTERN = /^[A-Za-z0-9_-]{1,64}$/

export function isValidId(id: string): boolean {
  return ID_PATTERN.test(id)
}

export function uniqueId(layout: Layout, base: string): string {
  const taken = new Set(allElements(layout).map((l) => l.element.id))
  const stem = base.replace(/[^A-Za-z0-9_-]/g, '-').slice(0, 56) || 'element'
  if (!taken.has(stem)) return stem
  for (let n = 2; ; n++) {
    const candidate = `${stem}-${n}`
    if (!taken.has(candidate)) return candidate
  }
}

/** Default content for a new element of a type. */
export function defaultContent(type: ElementType, binding?: string, email = false): ElementContent {
  switch (type) {
    case 'text':
      return { type, props: { text: 'Text' } }
    case 'field':
      return { type, props: { binding: binding ?? '' } }
    case 'table':
      return { type, props: { binding: binding ?? '', columns: [{ header: 'Column', binding: '' }] } }
    case 'grid':
      return {
        type,
        props: {
          columns: [{ widthPct: 40 }, {}],
          rows: [
            { cells: [{ text: 'Label', style: { bold: true } }, { text: 'Value' }] },
            { cells: [{ text: 'Label', style: { bold: true } }, { text: 'Value' }] },
          ],
        },
      }
    case 'divider':
      return { type, props: {} }
    case 'box':
      return { type, props: {} }
    case 'image':
      return { type, props: email ? { src: '', alt: '', widthPx: 160 } : { src: '' } }
    case 'button':
      return { type, props: { label: 'Open', link: 'https://' } }
    case 'barcode':
      return { type, props: { format: 'code128', value: binding ? `{{${binding}}}` : '' } }
    case 'signature':
      return { type, props: {} }
  }
}

function defaultSize(type: ElementType, page: PageSettings): { widthMm: number; heightMm: number } {
  const full = contentWidthMm(page)
  switch (type) {
    case 'text':
      return { widthMm: 60, heightMm: 10 }
    case 'field':
      return { widthMm: 60, heightMm: 6 }
    case 'divider':
      return { widthMm: full, heightMm: 1 }
    case 'box':
      return { widthMm: 60, heightMm: 24 }
    case 'image':
      return { widthMm: 24, heightMm: 16 }
    case 'barcode':
      return { widthMm: 50, heightMm: 15 }
    case 'signature':
    case 'button': // emails only, which have no positioned elements
      return { widthMm: 60, heightMm: 16 }
    case 'table':
    case 'grid':
      return { widthMm: full, heightMm: 20 }
  }
}

export interface AddOptions {
  /** Top-left position in mm for header/footer elements. */
  at?: { xMm: number; yMm: number }
  /** Insertion index for body blocks (default: end). */
  index?: number
  binding?: string
  /** Label for a new data field (e.g. derived from the bound field name). */
  label?: string
  /** A "Show when" for the new element (the palette's Conditional block, ADR 0062). */
  showWhen?: Condition
}

export function canPlace(type: ElementType, region: Region, email = false): boolean {
  return email ? region === 'body' && EMAIL_TYPES.includes(type) : ALLOWED_TYPES[region].includes(type)
}

/** Adds a new element and returns the new layout plus the new id. */
export function addElement(
  layout: Layout,
  page: PageSettings,
  region: Region,
  type: ElementType,
  options: AddOptions = {},
): { layout: Layout; id: string } {
  if (!canPlace(type, region, !!layout.email)) throw new Error(`'${type}' isn't allowed in ${layout.email ? 'an email' : `the ${region}`}.`)

  const base = options.binding ? options.binding.split('.').pop()! : type
  const id = uniqueId(layout, base)
  const content = defaultContent(type, options.binding, !!layout.email)
  if (content.type === 'field' && options.label) content.props.label = options.label
  if (content.type === 'text' && options.showWhen) content.props.text = 'Shown only when the rule holds.'
  const rule = options.showWhen ? { showWhen: options.showWhen } : {}

  const items = regionItems(layout, region)
  if (region === 'body') {
    // An email's blocks have no space of their own, so one that isn't first starts a little below the block above it.
    const space = layout.email && options.index !== 0 && items.length > 0 ? { spaceBeforeMm: 4 } : {}
    const block = { id, ...space, ...rule, ...content } as FlowBlock
    const index = Math.max(0, Math.min(options.index ?? items.length, items.length))
    const next = [...items.slice(0, index), block, ...items.slice(index)]
    return { layout: withRegionItems(layout, region, next), id }
  }

  const bandHeight = layout[region]?.heightMm ?? defaultBandHeight(region)
  const size = defaultSize(type, page)
  const heightMm = Math.min(size.heightMm, bandHeight)
  const widthMm = Math.min(size.widthMm, contentWidthMm(page))
  // Without a drop position, stack below the lowest element so new elements don't cover existing ones.
  const below = items.reduce((max, e) => Math.max(max, (e as PositionedElement).yMm + (e as PositionedElement).heightMm), 0)
  const defaultY = items.length > 0 && below + 1 + heightMm <= bandHeight ? below + 1 : 0
  const xMm = round(clamp(options.at?.xMm ?? 0, 0, Math.max(0, contentWidthMm(page) - widthMm)))
  const yMm = round(clamp(options.at?.yMm ?? defaultY, 0, Math.max(0, bandHeight - heightMm)))
  const element = { id, xMm, yMm, widthMm, heightMm, ...rule, ...content } as PositionedElement
  return { layout: withRegionItems(layout, region, [...items, element]), id }
}

function replaceElement(layout: Layout, id: string, map: (element: LayoutElement) => LayoutElement): Layout {
  const found = findElement(layout, id)
  if (!found) return layout
  const items = regionItems(layout, found.region)
  const next = items.map((e, i) => (i === found.index ? map(e) : e))
  return withRegionItems(layout, found.region, next)
}

/** Sets or (with `undefined`) removes an element's "Show when" (ADR 0062). */
export function setShowWhen(layout: Layout, id: string, condition: Condition | undefined): Layout {
  return replaceElement(layout, id, (e) => {
    const next = { ...e } as LayoutElement
    if (condition) next.showWhen = condition
    else delete next.showWhen
    return next
  })
}

/** Merges props into an element. `undefined` values remove the property (so optional props stay absent). */
export function updateProps(layout: Layout, id: string, patch: Record<string, unknown>): Layout {
  return replaceElement(layout, id, (e) => {
    const props: Record<string, unknown> = { ...(e.props as Record<string, unknown>) }
    for (const [k, v] of Object.entries(patch)) {
      if (v === undefined) delete props[k]
      else props[k] = v
    }
    return { ...e, props } as LayoutElement
  })
}

/** Merges style properties into an element's props.style; removes the style object when it becomes empty. */
export function updateStyle(layout: Layout, id: string, patch: Record<string, unknown>): Layout {
  const found = findElement(layout, id)
  if (!found) return layout
  const style: Record<string, unknown> = { ...((found.element.props as { style?: object }).style ?? {}) }
  for (const [k, v] of Object.entries(patch)) {
    if (v === undefined) delete style[k]
    else style[k] = v
  }
  return updateProps(layout, id, { style: Object.keys(style).length ? style : undefined })
}

/** Updates placement fields (xMm, yMm, widthMm, heightMm, spaceBeforeMm). `undefined` removes the field. */
export function updatePlacement(layout: Layout, id: string, patch: Partial<Record<'xMm' | 'yMm' | 'widthMm' | 'heightMm' | 'spaceBeforeMm', number | undefined>>): Layout {
  return replaceElement(layout, id, (e) => {
    const next: Record<string, unknown> = { ...e }
    for (const [k, v] of Object.entries(patch)) {
      if (v === undefined) delete next[k]
      else next[k] = round(v)
    }
    return next as unknown as LayoutElement
  })
}

/** Moves a header/footer element by a delta, keeping it inside its band and the content width. */
export function nudge(layout: Layout, page: PageSettings, id: string, dxMm: number, dyMm: number): Layout {
  const found = findElement(layout, id)
  if (!found || found.region === 'body') return layout
  const e = found.element as PositionedElement
  const band = layout[found.region]!.heightMm
  const xMm = clamp(e.xMm + dxMm, 0, Math.max(0, contentWidthMm(page) - e.widthMm))
  const yMm = clamp(e.yMm + dyMm, 0, Math.max(0, band - e.heightMm))
  return updatePlacement(layout, id, { xMm, yMm })
}

export function resize(layout: Layout, id: string, widthMm: number, heightMm: number): Layout {
  return updatePlacement(layout, id, {
    widthMm: clamp(widthMm, 1, MAX_COORDINATE_MM),
    heightMm: clamp(heightMm, 0.5, MAX_COORDINATE_MM),
  })
}

export function renameElement(layout: Layout, id: string, newId: string): Layout {
  if (id === newId) return layout
  return replaceElement(layout, id, (e) => ({ ...e, id: newId }))
}

export function removeElement(layout: Layout, id: string): Layout {
  const found = findElement(layout, id)
  if (!found) return layout
  return withRegionItems(layout, found.region, regionItems(layout, found.region).filter((_, i) => i !== found.index))
}

export function duplicateElement(layout: Layout, id: string): { layout: Layout; id: string } {
  const found = findElement(layout, id)
  if (!found) return { layout, id }
  const newId = uniqueId(layout, `${id}-copy`)
  const copy = structuredClone(found.element) as LayoutElement
  copy.id = newId
  if (found.region !== 'body') {
    const p = copy as PositionedElement
    const band = layout[found.region]!.heightMm
    p.yMm = round(clamp(p.yMm + 4, 0, Math.max(0, band - p.heightMm)))
    p.xMm = round(p.xMm + 4)
  }
  const items = regionItems(layout, found.region)
  const next = [...items.slice(0, found.index + 1), copy, ...items.slice(found.index + 1)]
  return { layout: withRegionItems(layout, found.region, next), id: newId }
}

/** Moves a body block to a new index (0-based, among the blocks after removal). */
export function moveBlock(layout: Layout, id: string, toIndex: number): Layout {
  const found = findElement(layout, id)
  if (!found || found.region !== 'body') return layout
  const items = [...regionItems(layout, 'body')]
  const [block] = items.splice(found.index, 1)
  const index = clamp(toIndex, 0, items.length)
  items.splice(index, 0, block!)
  return withRegionItems(layout, 'body', items)
}

/** Brings a header/footer element forward or back in drawing order (later = on top). */
export function reorderInRegion(layout: Layout, id: string, delta: number): Layout {
  const found = findElement(layout, id)
  if (!found) return layout
  if (found.region === 'body') return moveBlock(layout, id, found.index + delta)
  const items = [...regionItems(layout, found.region)]
  const target = clamp(found.index + delta, 0, items.length - 1)
  const [el] = items.splice(found.index, 1)
  items.splice(target, 0, el!)
  return withRegionItems(layout, found.region, items)
}

export function setBandHeight(layout: Layout, region: 'header' | 'footer', heightMm: number): Layout {
  const existing = layout[region]
  return { ...layout, [region]: { ...(existing ?? { elements: [] }), heightMm: round(clamp(heightMm, 0, MAX_REGION_HEIGHT_MM)) } }
}

/** Sets the pages a band is printed on. 'all' is the default and is stored as no `showOn` at all, so older layouts round-trip unchanged. */
export function setBandShowOn(layout: Layout, region: 'header' | 'footer', showOn: PageVisibility): Layout {
  const existing = layout[region]
  if (!existing) return layout
  const { showOn: _old, ...rest } = existing
  return { ...layout, [region]: showOn === 'all' ? rest : { ...rest, showOn } }
}

export function removeBand(layout: Layout, region: 'header' | 'footer'): Layout {
  const next = { ...layout }
  delete next[region]
  return next
}

export function addBand(layout: Layout, region: 'header' | 'footer'): Layout {
  if (layout[region]) return layout
  return { ...layout, [region]: { heightMm: defaultBandHeight(region), elements: [] } }
}

// ---- Fixed table (grid) edits: pure functions over the element's props (ADR 0037). ----

/** The index of the cell in a row that covers a column, or -1 when the row is shorter. */
export function cellAtColumn(row: GridRow, column: number): number {
  let start = 0
  for (let i = 0; i < row.cells.length; i++) {
    const span = row.cells[i]!.span ?? 1
    if (column < start + span) return i
    start += span
  }
  return -1
}

/** The first column a cell covers. */
export function columnOfCell(row: GridRow, cell: number): number {
  return row.cells.slice(0, cell).reduce((n, c) => n + (c.span ?? 1), 0)
}

const spanOf = (span: number) => (span > 1 ? span : undefined)

function withSpan(cell: GridCell, span: number): GridCell {
  const { span: _old, ...rest } = cell
  return spanOf(span) ? { ...rest, span } : rest
}

/** Inserts an empty row at `index`; its cells copy the styles of the row above (or below) when their columns line up. */
export function gridInsertRow(props: GridProps, index: number): GridProps {
  const model = props.rows[index - 1] ?? props.rows[index]
  const cells: GridCell[] = model
    ? model.cells.map((c) => ({ text: '', ...(c.style ? { style: c.style } : {}), ...(c.span && c.span > 1 ? { span: c.span } : {}) }))
    : props.columns.map(() => ({ text: '' }))
  const rows = [...props.rows.slice(0, index), { cells }, ...props.rows.slice(index)]
  return { ...props, rows }
}

export function gridRemoveRow(props: GridProps, index: number): GridProps {
  if (props.rows.length <= 1) return props
  return { ...props, rows: props.rows.filter((_, i) => i !== index) }
}

/** Inserts a column at `index` (0..columns). A cell merged across the new position grows instead of being split. */
export function gridInsertColumn(props: GridProps, index: number): GridProps {
  const columns = [...props.columns.slice(0, index), {}, ...props.columns.slice(index)]
  const rows = props.rows.map((row) => {
    const inside = index > 0 ? cellAtColumn(row, index - 1) : -1
    if (inside >= 0 && cellAtColumn(row, index) === inside) {
      return { cells: row.cells.map((c, i) => (i === inside ? withSpan(c, (c.span ?? 1) + 1) : c)) }
    }
    const at = index === 0 ? 0 : inside + 1
    return { cells: [...row.cells.slice(0, at), { text: '' }, ...row.cells.slice(at)] }
  })
  return { ...props, columns, rows }
}

/** Removes a column. A cell merged across it shrinks; a cell only in it is removed. */
export function gridRemoveColumn(props: GridProps, index: number): GridProps {
  if (props.columns.length <= 1) return props
  const columns = props.columns.filter((_, i) => i !== index)
  const rows = props.rows.map((row) => {
    const at = cellAtColumn(row, index)
    if (at < 0) return row
    const cell = row.cells[at]!
    return (cell.span ?? 1) > 1
      ? { cells: row.cells.map((c, i) => (i === at ? withSpan(c, (c.span ?? 1) - 1) : c)) }
      : { cells: row.cells.filter((_, i) => i !== at) }
  })
  return { ...props, columns, rows }
}

/** Changes one cell. `undefined` values remove the property. */
export function gridSetCell(props: GridProps, row: number, cell: number, patch: Partial<Record<keyof GridCell, unknown>>): GridProps {
  const rows = props.rows.map((r, ri) => {
    if (ri !== row) return r
    return {
      cells: r.cells.map((c, ci) => {
        if (ci !== cell) return c
        const next: Record<string, unknown> = { ...c }
        for (const [k, v] of Object.entries(patch)) {
          if (v === undefined) delete next[k]
          else next[k] = v
        }
        return next as unknown as GridCell
      }),
    }
  })
  return { ...props, rows }
}

/** Merges a cell with the one to its right; the right cell's text, if any, goes on a new line. */
export function gridMergeRight(props: GridProps, row: number, cell: number): GridProps {
  const r = props.rows[row]
  const left = r?.cells[cell]
  const right = r?.cells[cell + 1]
  if (!r || !left || !right) return props
  const text = [left.text, right.text].filter((t) => t !== '').join('\n')
  const merged = withSpan({ ...left, text }, (left.span ?? 1) + (right.span ?? 1))
  const cells = [...r.cells.slice(0, cell), merged, ...r.cells.slice(cell + 2)]
  return { ...props, rows: props.rows.map((x, i) => (i === row ? { cells } : x)) }
}

/** Splits one column off the right of a merged cell, as a new empty cell. */
export function gridSplitCell(props: GridProps, row: number, cell: number): GridProps {
  const r = props.rows[row]
  const target = r?.cells[cell]
  if (!r || !target || (target.span ?? 1) <= 1) return props
  const cells = [...r.cells.slice(0, cell), withSpan(target, (target.span ?? 1) - 1), { text: '' }, ...r.cells.slice(cell + 1)]
  return { ...props, rows: props.rows.map((x, i) => (i === row ? { cells } : x)) }
}

export function clamp(v: number, min: number, max: number): number {
  return Math.min(max, Math.max(min, v))
}

/** Rounds to 0.1 mm so dragging doesn't store long fractions. */
export function round(v: number): number {
  return Math.round(v * 10) / 10
}
