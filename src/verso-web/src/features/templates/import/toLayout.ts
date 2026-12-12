import {
  contentWidthMm,
  DEFAULT_PAGE_SETTINGS,
  FILTERS,
  LAYOUT_SCHEMA_VERSION,
  MAX_ELEMENTS,
  MAX_GRID_CELL_CHARS,
  MAX_GRID_CELLS,
  MAX_GRID_COLUMNS,
  MAX_GRID_ROWS,
  MAX_REGION_HEIGHT_MM,
  MAX_TEXT_CHARS,
  type Filter,
  type FixedRegion,
  type FlowBlock,
  type GridProps,
  type Layout,
  type PageSettings,
  type PageVisibility,
  type PositionedElement,
  type TableColumn,
  type TextStyle,
} from '../model/layout'
import type { ParaStyle, ParsedBlock, ParsedCell, ParsedDoc } from './types'

export interface ImportedDesign {
  layout: Layout
  pageSettings: PageSettings
  /** What the author should know: approximations, things left out, what to do next. */
  report: string[]
  summary: { text: number; tables: number; images: number; header: number; footer: number }
}

const PT_MM = 0.3528
const BLANK_LINE_MM = 4
/** Space between columns of a header or footer table laid out side by side. */
const CELL_GAP_MM = 2
/** A fixed table column narrower than this (in percent) is joined with a neighbour. */
const MIN_COLUMN_PCT = 3
const TOKEN = /^\{\{\s*([A-Za-z_][A-Za-z0-9_]*(?:\.[A-Za-z_][A-Za-z0-9_]*)*)\s*(?:\|\s*([a-z]+)\s*)?\}\}$/
const NUMERIC = /^[€$£]?\s*-?\(?[\d.,\s]+\)?\s*%?$/

const clamp = (v: number, min: number, max: number) => Math.min(max, Math.max(min, v))
const round1 = (v: number) => Math.round(v * 10) / 10

function fontFamily(name?: string): TextStyle['font'] | undefined {
  if (!name) return undefined
  if (/mono|courier|consolas|lucida console/i.test(name)) return 'mono'
  if (/serif|times|georgia|cambria|garamond|palatino|book antiqua/i.test(name) && !/sans/i.test(name)) return 'serif'
  return undefined
}

/** Verso's text style from a file's: only what differs from the defaults is written. */
function textStyle(s: ParaStyle, withAlign = true): TextStyle | undefined {
  const out: TextStyle = {}
  if (s.fontSizePt && Math.abs(s.fontSizePt - 10) > 0.01) out.fontSizePt = clamp(Math.round(s.fontSizePt * 2) / 2, 5, 48)
  if (s.bold) out.bold = true
  if (s.italic) out.italic = true
  if (withAlign && (s.align === 'center' || s.align === 'right')) out.align = s.align
  if (s.color && s.color !== '#000000') out.color = s.color
  const font = fontFamily(s.fontName)
  if (font) out.font = font
  return Object.keys(out).length > 0 ? out : undefined
}

function cleanText(text: string): string {
  return (
    text
      // eslint-disable-next-line no-control-regex
      .replace(/[\u0000-\u0008\u000b\u000c\u000e-\u001f\u007f]/g, '')
      .replace(/\r\n?/g, '\n')
      .split('\n')
      .map((l) => l.replace(/[ \t ]+$/g, '').replace(/^[ \t]+/, (m) => (m.length > 8 ? '' : m)))
      .join('\n')
      .trim()
  )
}

/** A word-processor table's heading as a data field name: "Unit price" becomes `unitPrice`. */
function fieldName(header: string, index: number): string {
  const words = header.replace(/[^A-Za-z0-9]+/g, ' ').trim().split(' ').filter(Boolean)
  const name = words.map((w, i) => (i === 0 ? w.charAt(0).toLowerCase() + w.slice(1) : w.charAt(0).toUpperCase() + w.slice(1))).join('')
  return /^[A-Za-z_]/.test(name) ? name.slice(0, 60) : `col${index + 1}`
}

interface GridCell {
  widthPct?: number
  fill?: string
  units: Unit[]
}

function luminance(color: string | undefined): number | undefined {
  const m = color ? /^#([0-9a-f]{2})([0-9a-f]{2})([0-9a-f]{2})$/i.exec(color) : null
  if (!m) return undefined
  const [r, g, b] = [m[1]!, m[2]!, m[3]!].map((h) => parseInt(h, 16) / 255)
  return 0.2126 * r! + 0.7152 * g! + 0.0722 * b!
}
/** Whether a `#RRGGBB` colour is light, such as white text meant for a dark cell. */
const isLight = (color: string | undefined) => (luminance(color) ?? 0) > 0.75
const isDark = (color: string | undefined) => (luminance(color) ?? 1) < 0.45

/** Text in automatic colour on a dark cell: Word draws it white, so it is written white on the cell's box. */
function autoColorOnFill(blocks: ParsedBlock[], fill: string | undefined): ParsedBlock[] {
  if (!isDark(fill)) return blocks
  return blocks.map((b) => (b.kind === 'para' && !b.style.color ? { ...b, style: { ...b.style, color: '#FFFFFF' } } : b))
}

/**
 * The page body has no shaded areas, so light text on a shaded cell (white on navy) would vanish: it takes the
 * shading's colour instead, or the default colour when the shading is light too.
 */
function readableCells(rows: ParsedCell[][], report: Set<string>): ParsedCell[][] {
  return rows.map((row) =>
    row.map((c) => {
      if (!c.fill) return c
      const blocks = c.blocks.map((b) => {
        if (b.kind !== 'para' || !isLight(b.style.color)) return b
        report.add('Light text on a shaded table cell was given the shading’s colour, because the page body has no shaded areas.')
        const { color: _color, ...rest } = b.style
        return { ...b, style: isLight(c.fill) ? rest : { ...rest, color: c.fill } }
      })
      return { ...c, blocks }
    }),
  )
}

type Unit =
  | { kind: 'text'; text: string; style?: TextStyle; spaceBefore: number }
  | { kind: 'image'; src: string; widthMm?: number; heightMm?: number; spaceBefore: number }
  | { kind: 'table'; columns: TableColumn[]; style?: TextStyle; spaceBefore: number }
  /** A header or footer table: its cells are placed side by side. */
  | { kind: 'grid'; rows: GridCell[][]; spaceBefore: number }
  /** A body table that is page layout rather than a list: a fixed table (ADR 0037). */
  | { kind: 'fixed'; props: GridProps; spaceBefore: number }

interface Placed {
  start: number
  end: number
  cell: ParsedCell
}

/**
 * A table's cells on a column grid: from the file's grid when it gives one (merged cells keep their span), otherwise one
 * column per cell of the widest row. Never more columns than a fixed table allows: the narrowest neighbours are joined.
 */
function cellGrid(block: Extract<ParsedBlock, { kind: 'table' }>, rows: ParsedCell[][]): { widths?: number[]; rows: Placed[][] } {
  const fromFile = !!block.columnsPct && rows.every((r) => r.every((c) => c.col !== undefined && c.span !== undefined))
  let widths: number[] | undefined
  let placed: Placed[][]
  if (fromFile) {
    widths = [...block.columnsPct!]
    placed = rows.map((r) => r.map((cell) => ({ start: cell.col!, end: cell.col! + cell.span!, cell })))
  } else {
    const n = Math.max(1, ...rows.map((r) => r.length))
    const model = rows.find((r) => r.length === n && r.every((c) => c.widthPct))
    widths = model?.map((c) => c.widthPct!)
    placed = rows.map((r) => r.map((cell, k) => ({ start: k, end: k === r.length - 1 ? n : k + 1, cell })))
  }
  let count = widths?.length ?? Math.max(1, ...placed.map((r) => Math.max(0, ...r.map((p) => p.end))))
  // Join columns until the table fits: the narrowest pair of neighbours while there are too many, then any sliver Word's
  // grid leaves (a column narrower than MIN_COLUMN_PCT) with its narrower neighbour. Joining columns joinAt - 1 and joinAt
  // removes the boundary between them; the cells only in the narrower one are left with no width and join the cell before.
  for (;;) {
    const sliver = widths && count > 1 ? widths.findIndex((w) => w < MIN_COLUMN_PCT) : -1
    if (count <= MAX_GRID_COLUMNS && sliver < 0) break
    let joinAt = 1
    let dropRight = true
    if (widths && count > MAX_GRID_COLUMNS) {
      let best = Infinity
      for (let k = 1; k < widths.length; k++)
        if (widths[k - 1]! + widths[k]! < best) {
          best = widths[k - 1]! + widths[k]!
          joinAt = k
        }
      dropRight = widths[joinAt]! <= widths[joinAt - 1]!
    } else if (widths) {
      joinAt = sliver === 0 ? 1 : sliver === count - 1 || widths[sliver - 1]! <= widths[sliver + 1]! ? sliver : sliver + 1
      dropRight = joinAt === sliver
    } else joinAt = count - 1
    if (widths) widths = [...widths.slice(0, joinAt - 1), widths[joinAt - 1]! + widths[joinAt]!, ...widths.slice(joinAt + 1)]
    const shift = dropRight ? (x: number) => (x > joinAt ? x - 1 : x) : (x: number) => (x >= joinAt ? x - 1 : x)
    placed = placed.map((r) => r.map((p) => ({ ...p, start: shift(p.start), end: shift(p.end) })))
    count--
  }
  return { widths, rows: placed.map((r) => fitRow(r, count)) }
}

/** Puts a row's cells one after another across `count` columns: gaps get empty cells, a cell left without room joins the one before. */
function fitRow(row: Placed[], count: number): Placed[] {
  const out: Placed[] = []
  const empty = (start: number, end: number): Placed => ({ start, end, cell: { text: '', blocks: [] } })
  let pos = 0
  for (const p of row) {
    const start = Math.max(p.start, pos)
    const end = Math.min(Math.max(p.end, start + 1), count)
    if (p.end <= p.start || start >= count || end <= start) {
      const prev = out[out.length - 1]
      if (prev && p.cell.text) prev.cell = { ...prev.cell, text: [prev.cell.text, p.cell.text].filter(Boolean).join('\n'), blocks: [...prev.cell.blocks, ...p.cell.blocks] }
      continue
    }
    if (start > pos) out.push(empty(pos, start))
    out.push({ start, end, cell: p.cell })
    pos = end
  }
  if (pos < count) out.push(empty(pos, count))
  return out
}

/** A body table that is page layout, as fixed tables of at most 200 rows and 1,200 cells each. */
function fixedTables(block: Extract<ParsedBlock, { kind: 'table' }>, rows: ParsedCell[][], report: Set<string>): GridProps[] {
  const grid = cellGrid(block, rows)
  const count = grid.rows[0] ? grid.rows[0][grid.rows[0].length - 1]!.end : 1
  let columns: GridProps['columns'] = Array.from({ length: count }, () => ({}))
  if (grid.widths && grid.widths.length === count) {
    const pct = grid.widths.map((w) => Math.max(1, Math.floor(w)))
    if (pct.reduce((a, b) => a + b, 0) <= 100) columns = pct.map((widthPct) => ({ widthPct }))
  }
  const cells = grid.rows.map((row) =>
    row.map(({ start, end, cell }): GridProps['rows'][number]['cells'][number] => {
      const para = cellParas(cell)[0]
      const auto = para && !para.style.color && isDark(cell.fill) ? { ...para.style, color: '#FFFFFF' } : para?.style
      const style = auto ? textStyle(auto) : undefined
      const text = cleanText(cell.text)
      if (text.length > MAX_GRID_CELL_CHARS) report.add(`A table cell longer than ${MAX_GRID_CELL_CHARS} characters was cut short.`)
      return {
        text: text.slice(0, MAX_GRID_CELL_CHARS),
        ...(style ? { style } : {}),
        ...(cell.fill ? { fill: cell.fill } : {}),
        ...(end - start > 1 ? { span: end - start } : {}),
      }
    }),
  )
  // What every cell with text shares (size, font, colour) is the table's style, so each cell keeps only its own.
  const shared: TextStyle = {}
  const written = cells.flat().filter((c) => c.text)
  for (const key of ['fontSizePt', 'font', 'color'] as const) {
    const values = new Set(written.map((c) => c.style?.[key]))
    const [only] = [...values]
    if (values.size === 1 && only !== undefined) (shared as Record<string, unknown>)[key] = only
  }
  for (const c of cells.flat()) {
    if (!c.style) continue
    for (const key of Object.keys(shared) as (keyof TextStyle)[]) if (c.style[key] === shared[key]) delete c.style[key]
    if (Object.keys(c.style).length === 0) delete c.style
  }

  const out: GridProps[] = []
  let chunk: GridProps['rows'] = []
  let chunkCells = 0
  const flush = () => {
    if (chunk.length === 0) return
    out.push({ columns, rows: chunk, ...(block.borders ? {} : { borders: 'none' }), ...(Object.keys(shared).length ? { style: { ...shared } } : {}) })
    chunk = []
    chunkCells = 0
  }
  for (const r of cells) {
    if (chunk.length >= MAX_GRID_ROWS || chunkCells + r.length > MAX_GRID_CELLS) flush()
    chunk.push({ cells: r })
    chunkCells += r.length
  }
  flush()
  return out
}

const filled = (row: ParsedCell[]) => row.filter((c) => c.text.trim())
const hasToken = (row: ParsedCell[]) => row.some((c) => c.text.includes('{{'))
const cellParas = (c: ParsedCell) => c.blocks.filter((b): b is Extract<ParsedBlock, { kind: 'para' }> => b.kind === 'para' && b.text.trim() !== '')
const allBold = (row: ParsedCell[]) => filled(row).length > 0 && filled(row).every((c) => cellParas(c).every((p) => p.style.bold))
const firstStyle = (row: ParsedCell[]): ParaStyle | undefined => filled(row).flatMap(cellParas)[0]?.style

/**
 * Whether a table is a list of records (a heading row, then one row per item) rather than page layout such as label / value
 * pairs. Only a list becomes a repeating table. A list is recognised by a heading row marked to repeat, by a heading row
 * without `{{fields}}` above a row with them, or by a bold heading row above a row that isn't bold.
 */
function isList(block: Extract<ParsedBlock, { kind: 'table' }>, rows: ParsedCell[][]): boolean {
  const cols = Math.max(0, ...rows.map((r) => r.length))
  if (rows.length < 2 || cols < 2) return false
  const [head, data] = [rows[0]!, rows[1]!]
  if (filled(head).length < 2) return false
  if (block.headerRow) return true
  if (!hasToken(head) && hasToken(data)) return true
  return allBold(head) && !allBold(data)
}

/** A row of a layout table as one line: "Label: value" for a pair, the cells separated by " · " otherwise. */
function rowLine(row: ParsedCell[]): string {
  const texts = filled(row).map((c) => c.text.replace(/\s*\n\s*/g, ' ').trim())
  if (texts.length === 2) return /[:：]$/.test(texts[0]!) ? `${texts[0]} ${texts[1]}` : `${texts[0]}: ${texts[1]}`
  return texts.join(' · ')
}

/**
 * Turns blocks into layout units: paragraphs keep the spacing the file gives them, neighbouring paragraphs in one style with
 * no space between them are merged, and blank paragraphs become spacing.
 */
function toUnits(blocks: ParsedBlock[], report: Set<string>, region: 'body' | 'band'): Unit[] {
  const units: Unit[] = []
  let pending = 0
  let prevAfter = 0
  let prevStyleId: string | undefined
  let lastText: Extract<Unit, { kind: 'text' }> | null = null
  let lastStyle = ''

  /** The space above something new: blank lines, plus the paragraph spacing, which is not used at the top of a region. */
  const spaceAbove = (gap: number) => (units.length === 0 ? pending : pending + gap)

  const addText = (raw: string, style: ParaStyle, styleId?: string) => {
    const before = style.spaceBeforeMm ?? 0
    const gap = style.contextual && styleId !== undefined && styleId === prevStyleId ? 0 : prevAfter + before
    const text = cleanText(raw)
    if (!text) {
      pending = Math.min(60, pending + gap + BLANK_LINE_MM)
      prevAfter = style.spaceAfterMm ?? 0
      prevStyleId = styleId
      lastText = null
      return
    }
    const space = spaceAbove(gap)
    const ts = textStyle(style)
    const key = JSON.stringify(ts ?? {})
    if (lastText && space < 0.5 && key === lastStyle && lastText.text.length + text.length < MAX_TEXT_CHARS - 10) {
      lastText.text += `\n${text}`
    } else {
      const unit: Extract<Unit, { kind: 'text' }> = { kind: 'text', text: text.slice(0, MAX_TEXT_CHARS), style: ts, spaceBefore: space }
      units.push(unit)
      lastText = unit
      lastStyle = key
    }
    pending = 0
    prevAfter = style.spaceAfterMm ?? 0
    prevStyleId = styleId
  }

  const addUnit = (unit: Exclude<Unit, { kind: 'text' }>) => {
    unit.spaceBefore = spaceAbove(prevAfter)
    units.push(unit)
    pending = 0
    prevAfter = 0
    prevStyleId = undefined
    lastText = null
  }

  const addTable = (block: Extract<ParsedBlock, { kind: 'table' }>) => {
    const kept = block.rows.filter((r) => r.some((c) => c.text.trim() || c.blocks.some((b) => b.kind === 'image')))
    if (kept.length === 0) return

    if (region === 'band') {
      const toCell = (c: ParsedCell): GridCell => ({ ...(c.widthPct ? { widthPct: c.widthPct } : {}), ...(c.fill ? { fill: c.fill } : {}), units: toUnits(autoColorOnFill(c.blocks, c.fill), report, 'band') })
      const rows = kept
      addUnit({ kind: 'grid', rows: rows.map((r) => r.map(toCell)), spaceBefore: 0 })
      return
    }

    if (!isList(block, kept)) {
      // Page layout (labels and values, a form, an address block) stays a table, with its merged cells and shading. Its
      // empty rows are kept too: in a form they are space to write in. Pictures in its cells go above it.
      for (const row of block.rows) for (const c of row) for (const b of c.blocks) if (b.kind === 'image') handle(b)
      const rows = block.rows.filter((r) => r.length > 0)
      if (rows.some((r) => r.some((c) => c.text.trim()))) {
        report.add('A table that is page layout rather than a list (for example labels and values) became a fixed table: edit its cells in the Fixed table settings.')
        for (const props of fixedTables(block, rows, report)) addUnit({ kind: 'fixed', props, spaceBefore: 0 })
      }
      return
    }
    const rows = readableCells(kept, report)

    const [head, data] = [rows[0]!, rows[1]!]
    const used = new Set<string>()
    const columns: TableColumn[] = head.map((cell, j) => {
      const header = cell.text.replace(/\s+/g, ' ').trim().slice(0, 100)
      const sample = (data[j]?.text ?? '').trim()
      const token = TOKEN.exec(sample)
      let binding = token ? token[1]!.split('.').pop()! : fieldName(header, j)
      for (let n = 2; used.has(binding); n++) binding = `${binding.replace(/\d+$/, '')}${n}`
      used.add(binding)
      const col: TableColumn = { header, binding }
      if (token?.[2] && (FILTERS as readonly string[]).includes(token[2])) col.filter = token[2] as Filter
      if (NUMERIC.test(sample) && sample && !token) col.align = 'right'
      return col
    })
    if (head.every((c) => c.widthPct)) head.forEach((c, j) => (columns[j]!.widthPct = Math.max(1, Math.floor(c.widthPct!))))
    // The rows' style, not the heading's: Verso draws the heading row in its own style.
    addUnit({ kind: 'table', columns, style: textStyle(firstStyle(data) ?? block.style, false), spaceBefore: 0 })

    // Below the first data row: more sample rows are dropped (the table repeats one row per record); rows with fewer
    // cells, such as a total, are not records and are kept as text under the table.
    const rest = rows.slice(2)
    const summary = rest.filter((r) => filled(r).length < filled(head).length)
    if (rest.length > summary.length) report.add('Sample rows of a list table below its first data row were dropped: a Verso table repeats one row for every record in the data.')
    if (summary.length > 0) report.add('Rows under a list table that are not records (such as a total) were kept as text below the table.')
    for (const row of summary) addText(rowLine(row), { ...(firstStyle(row) ?? {}), align: 'right', spaceBeforeMm: 0, spaceAfterMm: 0 })
  }

  const handle = (block: ParsedBlock) => {
    if (block.kind === 'para') addText(block.text, block.style, block.styleId)
    else if (block.kind === 'image') addUnit({ kind: 'image', src: block.src, widthMm: block.widthMm, heightMm: block.heightMm, spaceBefore: 0 })
    else addTable(block)
  }
  for (const block of blocks) handle(block)
  return units
}

function estimateHeightMm(text: string, style: TextStyle | undefined, widthMm: number): number {
  const pt = style?.fontSizePt ?? 10
  const perLine = Math.max(4, widthMm / (pt * PT_MM * 0.52))
  const lines = text.split('\n').reduce((n, line) => n + Math.max(1, Math.ceil(line.length / perLine)), 0)
  return lines * pt * PT_MM * 1.3 + 1
}

/** Places units top to bottom in a column at `x`, `width` wide, starting at `y`; returns where the column ends. */
function place(units: Unit[], x: number, width: number, y: number, out: PositionedElement[], idPrefix: string, ids: Ids): number {
  for (const unit of units) {
    if (unit.kind === 'table' || unit.kind === 'fixed') continue
    y += unit.spaceBefore
    if (unit.kind === 'text') {
      const heightMm = round1(estimateHeightMm(unit.text, unit.style, width))
      out.push({ id: ids.next(idPrefix), type: 'text', xMm: round1(x), yMm: round1(y), widthMm: round1(Math.max(1, width)), heightMm, props: { text: unit.text, ...(unit.style ? { style: unit.style } : {}) } })
      y += heightMm
    } else if (unit.kind === 'image') {
      const w = clamp(unit.widthMm ?? 30, 1, Math.max(1, width))
      // Keep the picture's proportions when it has to shrink to fit the column.
      const ratio = unit.widthMm && unit.heightMm ? unit.heightMm / unit.widthMm : 0.6
      const h = clamp(unit.heightMm && unit.widthMm === w ? unit.heightMm : w * ratio, 1, 60)
      out.push({ id: ids.next(idPrefix), type: 'image', xMm: round1(x), yMm: round1(y), widthMm: round1(w), heightMm: round1(h), props: { src: unit.src, alt: 'Imported image', fit: 'contain' } })
      y += h + 1
    } else {
      for (const row of unit.rows) {
        const known = row.every((c) => c.widthPct)
        const total = known ? row.reduce((s, c) => s + c.widthPct!, 0) : row.length
        let cx = x
        let bottom = y
        const shaded: { at: number; x: number; w: number; fill: string }[] = []
        for (const cell of row) {
          const cw = (width * (known ? cell.widthPct! : 1)) / total
          const gap = row.length > 1 && cw > CELL_GAP_MM * 3 ? CELL_GAP_MM / 2 : 0
          if (cell.fill) shaded.push({ at: out.length, x: cx, w: cw, fill: cell.fill })
          bottom = Math.max(bottom, place(cell.units, cx + gap, cw - gap * 2, y, out, idPrefix, ids))
          cx += cw
        }
        // A shaded cell becomes a filled box behind its content (inserted before it, so it is drawn underneath).
        for (const s of shaded.reverse()) {
          const box: PositionedElement = { id: ids.next(idPrefix), type: 'box', xMm: round1(s.x), yMm: round1(y), widthMm: round1(Math.max(1, s.w)), heightMm: round1(Math.max(1, bottom - y)), props: { fill: s.fill, borderColor: s.fill, radiusMm: 0 } }
          out.splice(s.at, 0, box)
        }
        y = bottom
      }
    }
  }
  return y
}

function band(units: Unit[], widthMm: number, idPrefix: 'h' | 'f', ids: Ids, report: Set<string>, showOn?: PageVisibility): FixedRegion | undefined {
  const elements: PositionedElement[] = []
  const y = place(units, 0, widthMm, 0, elements, idPrefix, ids)
  if (elements.length === 0) return undefined
  if (y > MAX_REGION_HEIGHT_MM) report.add(`The ${idPrefix === 'h' ? 'header' : 'footer'} is taller than the 150 mm limit, so its lower part will be cut off.`)
  return { heightMm: round1(clamp(y + 1, 5, MAX_REGION_HEIGHT_MM)), elements, ...(showOn && showOn !== 'all' ? { showOn } : {}) }
}

class Ids {
  private n = new Map<string, number>()
  next(prefix: string) {
    const v = (this.n.get(prefix) ?? 0) + 1
    this.n.set(prefix, v)
    return `${prefix}${v}`
  }
}

const hasContent = (blocks: ParsedBlock[]) => blocks.some((b) => (b.kind === 'para' ? b.text.trim() !== '' : b.kind === 'image' || b.rows.some((r) => r.some((c) => c.text.trim() || c.blocks.length > 0))))

/**
 * Which of a document's headers (or footers) to import. Verso has one header and one footer, printed on every page or on
 * some pages (ADR 0012), so a document with a different first page keeps one of its two.
 */
function pickBand(doc: ParsedDoc, kind: 'header' | 'footer', report: Set<string>): { blocks: ParsedBlock[]; showOn?: PageVisibility } {
  const main = doc[kind]
  const firstPage = kind === 'header' ? doc.headerFirst : doc.footerFirst
  if (!doc.page.differentFirstPage) return { blocks: main }
  if (hasContent(firstPage)) {
    if (hasContent(main)) report.add(`The document has a different ${kind} on its first page. The first page’s ${kind} was imported and set to show on the first page only; add the ${kind} for the other pages by hand.`)
    return { blocks: firstPage, showOn: 'first' }
  }
  return { blocks: main, showOn: hasContent(main) ? 'not-first' : undefined }
}

/** Builds a Verso layout (header, body, footer, page margins) from a parsed document. */
export function buildDesign(doc: ParsedDoc): ImportedDesign {
  const report = new Set(doc.report)

  const pageSettings: PageSettings = structuredClone(DEFAULT_PAGE_SETTINGS)
  if (doc.page.landscape) pageSettings.orientation = 'landscape'
  if (doc.page.marginsMm) {
    const m = doc.page.marginsMm
    const margins = { top: round1(clamp(m.top, 0, 50)), right: round1(clamp(m.right, 0, 50)), bottom: round1(clamp(m.bottom, 0, 50)), left: round1(clamp(m.left, 0, 50)) }
    pageSettings.marginsMm = margins
    report.add('Page margins and orientation were taken from the file.')
  }
  if (doc.page.sizeMm) {
    const { width, height } = doc.page.sizeMm
    const [a, b] = [Math.min(width, height), Math.max(width, height)]
    if (Math.abs(a - 210) > 3 || Math.abs(b - 297) > 3) report.add(`The document’s page size (${Math.round(a)} × ${Math.round(b)} mm) is not A4; Verso prints on A4.`)
  }

  const width = contentWidthMm(pageSettings)
  const ids = new Ids()
  const headerSource = pickBand(doc, 'header', report)
  const footerSource = pickBand(doc, 'footer', report)
  const headerUnits = toUnits(headerSource.blocks, report, 'band')
  const footerUnits = toUnits(footerSource.blocks, report, 'band')
  const bodyUnits = toUnits(doc.body, report, 'body')

  const header = band(headerUnits, width, 'h', ids, report, headerSource.showOn)
  const footer = band(footerUnits, width, 'f', ids, report, footerSource.showOn)

  const blocks: FlowBlock[] = []
  let tableCount = 0
  let tables = 0
  let images = 0
  let text = 0
  const budget = MAX_ELEMENTS - (header?.elements.length ?? 0) - (footer?.elements.length ?? 0)
  for (const unit of bodyUnits) {
    if (unit.kind === 'grid') continue
    if (blocks.length >= budget) {
      report.add(`The document is longer than Verso allows (${MAX_ELEMENTS} elements); the rest was left out.`)
      break
    }
    const space = unit.spaceBefore >= 0.05 ? { spaceBeforeMm: round1(clamp(unit.spaceBefore, 0, 100)) } : {}
    if (unit.kind === 'text') {
      text++
      blocks.push({ id: ids.next('p'), ...space, type: 'text', props: { text: unit.text, ...(unit.style ? { style: unit.style } : {}) } })
    } else if (unit.kind === 'image') {
      images++
      blocks.push({ id: ids.next('img'), ...space, type: 'image', props: { src: unit.src, alt: 'Imported image', fit: 'contain' } })
    } else if (unit.kind === 'fixed') {
      tables++
      blocks.push({ id: ids.next('grid'), ...space, type: 'grid', props: unit.props })
    } else {
      tables++
      tableCount++
      blocks.push({
        id: ids.next('table'),
        ...space,
        type: 'table',
        props: { binding: tableCount === 1 ? 'items' : `items${tableCount}`, columns: unit.columns, ...(unit.style ? { style: unit.style } : {}) },
      })
    }
  }
  if (tableCount > 0) report.add('Each table repeats over a list: choose the list and map every column to a field in Data model before publishing (the names shown are guesses from the headings).')
  if (blocks.length === 0 && !header && !footer) report.add('No text, images or tables were found in the document.')

  const layout: Layout = { layoutSchemaVersion: LAYOUT_SCHEMA_VERSION }
  if (header) layout.header = header
  if (blocks.length > 0) layout.body = { blocks }
  if (footer) layout.footer = footer
  report.add('The import is editable and approximate, not a copy of how Word or the RTF viewer draws the page: fonts, exact positions, floating objects, columns and mixed formatting inside a paragraph are not kept.')
  return { layout, pageSettings, report: [...report], summary: { text, tables, images, header: header?.elements.length ?? 0, footer: footer?.elements.length ?? 0 } }
}
