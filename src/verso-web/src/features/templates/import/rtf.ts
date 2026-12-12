import {
  blocksText,
  ImportError,
  listMarker,
  markHighlight,
  MAX_IMAGE_BYTES,
  MAX_PARAGRAPHS,
  pageFieldToken,
  resolveHighlights,
  sniffImage,
  toDataUri,
  TWIPS_PER_MM,
  type ParaStyle,
  type ParsedBlock,
  type ParsedCell,
  type ParsedDoc,
} from './types'

const TEXT_BOX_NOTE = 'Text in text boxes was placed as ordinary paragraphs where the box is anchored; move it where it belongs.'

/** Destinations whose content is never text of the document. */
const SKIPPED = new Set([
  'stylesheet', 'info', 'listtable', 'listoverridetable', 'rsidtbl', 'generator', 'xmlnstbl', 'filetbl', 'revtbl', 'themedata', 'colorschememapping',
  'datastore', 'latentstyles', 'object', 'nonshppict', 'headerl', 'footerl', 'pnseclvl', 'private', 'userprops', 'mmathPr',
  // A shape's property names, and the old-style copy of a shape that readers without shapes draw instead.
  'sn', 'shprslt',
])

/** Ignorable (`\*`) destinations that hold text or pictures we read. */
const READ_STARRED = new Set(['shppict', 'fldinst', 'shpinst'])

const SYMBOLS: Record<string, string> = {
  emdash: '—', endash: '–', bullet: '•', lquote: '‘', rquote: '’', ldblquote: '“', rdblquote: '”', emspace: ' ', enspace: ' ', tab: ' ',
}

type Target = 'body' | 'header' | 'footer' | 'headerFirst' | 'footerFirst'

interface Fmt {
  bold: boolean
  italic: boolean
  /** Half-points. */
  size?: number
  color?: number
  font?: number
  /** `\\highlightN` with N > 0. */
  highlight?: boolean
}

/** Two cell edges closer than this (in twips, about 0.5 mm) are one column boundary. */
const EDGE_TOLERANCE = 30

/**
 * The column grid of a table whose rows have their own cell edges: every distinct edge is a column boundary, and each cell
 * covers the columns between its two edges.
 */
function gridColumns(rows: ParsedCell[][], edges: (number[] | null)[]): number[] | undefined {
  if (edges.some((e) => !e)) return undefined
  const all = (edges as number[][]).flat().sort((a, b) => a - b)
  const bounds: number[] = []
  for (const x of all) if (bounds.length === 0 || x - bounds[bounds.length - 1]! > EDGE_TOLERANCE) bounds.push(x)
  if (bounds.length < 2) return undefined
  const at = (x: number) => bounds.reduce((best, b, k) => (Math.abs(b - x) < Math.abs(bounds[best]! - x) ? k : best), 0)
  rows.forEach((row, r) => {
    const e = edges[r]!
    row.forEach((c, k) => {
      c.col = at(e[k]!)
      c.span = Math.max(1, at(e[k + 1]!) - c.col)
    })
  })
  const total = bounds[bounds.length - 1]! - bounds[0]!
  return bounds.slice(1).map((b, k) => ((b - bounds[k]!) / total) * 100)
}

interface Group extends Fmt {
  /** Where paragraphs of this group go. */
  target: Target
  skip: boolean
  /** Characters still to ignore after a `\uN` escape (its ANSI fallback). */
  skipChars: number
  pict?: { hex: string; mime?: 'image/png' | 'image/jpeg'; widthMm?: number; heightMm?: number; unsupported?: boolean }
  fonttbl?: boolean
  colortbl?: boolean
  /**
   * Inside a `\\fldinst` group: the field instruction collected so far (`PAGE`, `NUMPAGES`…). Shared with the groups nested
   * in it, because Word writes the instruction inside an inner group: `{\\*\\fldinst {\\rtlch… PAGE }}`.
   */
  field?: { inst: string }
  /** Inside a list's number text (`\\listtext`, `\\pntext`): "1." or a bullet, written in front of the paragraph. */
  listtext?: boolean
  /** Inside a shape property value (`\\sv`): only a picture in it is read. */
  sv?: boolean
}

interface Run {
  text: string
  fmt: Fmt
}

const codePageLabel = (cp: number) => (cp >= 1250 && cp <= 1258 ? `windows-${cp}` : cp === 28591 ? 'iso-8859-1' : 'windows-1252')

/** Reads an RTF document into blocks. Approximate by design: see the report for what is simplified or left out. */
export function parseRtf(text: string): ParsedDoc {
  if (!/^\s*\{\\rtf/.test(text)) throw new ImportError('That file is not a valid RTF document.')

  const report = new Set<string>()
  const doc: ParsedDoc = { body: [], header: [], footer: [], headerFirst: [], footerFirst: [], page: {}, report: [] }
  const colors: string[] = []
  const fonts = new Map<number, { name: string; family?: string }>()
  let codePage = 1252
  let uc = 1
  let defaultFont: number | undefined
  let titlePage = false

  const stack: Group[] = []
  let g: Group = { target: 'body', skip: false, skipChars: 0, bold: false, italic: false }
  // Paragraph properties: reset by \pard.
  let align: ParaStyle['align']
  let space = { before: 0, after: 0, contextual: false }
  /** The paragraph style number (`\\sN`), so contextual spacing can tell paragraphs of one style apart. */
  let styleNo: number | undefined
  let marker = ''
  let runs: Run[] = []
  let inTable = false
  /** The current paragraph of the current table cell, the cell's finished blocks, and the row's finished cells. */
  let cell: Run[] = []
  let cellBlocks: ParsedBlock[] = []
  let rowCells: ParsedCell[] = []
  let rowCellx: number[] = []
  /** Each cell's background colour (`\\clcbpat`, written before its `\\cellx`), and the one for the cell being defined. */
  let rowFills: (string | undefined)[] = []
  let cellFill: string | undefined
  let rowLeft = 0
  let rowHeader = false
  let table: { rows: ParsedCell[][]; edges: (number[] | null)[]; headerRow?: boolean; borders?: boolean } | null = null
  /** After a cell or row border word (`\\clbrdrt`, `\\trbrdrb`…): the next `\\brdr…` word says whether a line is drawn. */
  let borderWord = false
  let paragraphs = 0
  let fontCapture = null as { index: number; name: string } | null
  let colorBuf = { r: -1, g: -1, b: -1 }
  let pendingBytes: number[] = []
  /** A page field in a header or footer was written as its token: its shown result (`\\fldrslt`) is dropped. */
  let suppressResult = false

  const styleOf = (fmt: Fmt): ParaStyle => {
    const s: ParaStyle = {}
    if (fmt.bold) s.bold = true
    if (fmt.italic) s.italic = true
    if (fmt.size) s.fontSizePt = fmt.size / 2
    if (fmt.color !== undefined && colors[fmt.color]) s.color = colors[fmt.color]
    const font = fmt.font !== undefined ? fonts.get(fmt.font) : defaultFont !== undefined ? fonts.get(defaultFont) : undefined
    if (font) s.fontName = font.family === 'modern' ? `${font.name} monospace` : font.family === 'roman' && !/sans/i.test(font.name) ? `${font.name} serif` : font.name
    if (align) s.align = align
    if (space.before) s.spaceBeforeMm = space.before / TWIPS_PER_MM
    if (space.after) s.spaceAfterMm = space.after / TWIPS_PER_MM
    if (space.contextual) s.contextual = true
    return s
  }
  const flushDecoded = () => {
    if (pendingBytes.length === 0) return
    const decoded = new TextDecoder(codePageLabel(codePage)).decode(new Uint8Array(pendingBytes))
    pendingBytes = []
    add(decoded)
  }
  const add = (s: string) => {
    if (g.skip || g.pict || g.sv || !s) return
    if (g.field) {
      g.field.inst += s
      return
    }
    if (g.listtext) {
      marker += s
      return
    }
    if (g.highlight) s = markHighlight(s)
    const target = inTable ? cell : runs
    const last = target[target.length - 1]
    if (last && last.fmt.bold === g.bold && last.fmt.italic === g.italic && last.fmt.size === g.size && last.fmt.color === g.color && last.fmt.font === g.font) last.text += s
    else target.push({ text: s, fmt: { bold: g.bold, italic: g.italic, size: g.size, color: g.color, font: g.font } })
  }
  const textOf = (rs: Run[]) => rs.map((r) => r.text).join('')
  const blocks = () => doc[g.target]

  /** A paragraph from runs: its style is its first visible run's, and the list marker goes in front. */
  const paragraphOf = (rs: Run[]): ParsedBlock => {
    if (++paragraphs > MAX_PARAGRAPHS) throw new ImportError('The document is too long to import.')
    const lead = rs.find((r) => r.text.trim())
    const raw = textOf(rs)
    if (rs.some((r) => r.text.trim() && lead && (r.fmt.bold !== lead.fmt.bold || r.fmt.italic !== lead.fmt.italic || r.fmt.size !== lead.fmt.size || r.fmt.color !== lead.fmt.color)))
      report.add('Mixed formatting inside a paragraph (for example one bold word) is simplified to the paragraph’s first style.')
    const m = listMarker(marker)
    marker = ''
    const text = m && raw.trim() ? `${m} ${raw.replace(/^\s+/, '')}` : raw
    const style = styleOf(lead?.fmt ?? { bold: g.bold, italic: g.italic, size: g.size, color: g.color, font: g.font })
    return { kind: 'para', text, style, ...(styleNo !== undefined ? { styleId: `s${styleNo}` } : {}) }
  }
  const emitParagraph = () => {
    blocks().push(paragraphOf(runs))
    runs = []
  }
  /** Ends the cell's current paragraph, keeping it in the cell. */
  const endCellParagraph = () => {
    if (cell.length > 0 || marker) cellBlocks.push(paragraphOf(cell))
    cell = []
  }
  const flushTable = () => {
    if (!table) return
    const { rows, edges, headerRow, borders } = table
    table = null
    if (rows.length === 0) return
    const firstPara = rows.flat().flatMap((c) => c.blocks).find((b) => b.kind === 'para')
    const columnsPct = gridColumns(rows, edges)
    blocks().push({
      kind: 'table',
      rows,
      style: firstPara?.kind === 'para' ? firstPara.style : {},
      ...(headerRow ? { headerRow } : {}),
      ...(columnsPct ? { columnsPct } : {}),
      ...(borders ? { borders } : {}),
    })
  }
  const flushRuns = () => {
    flushDecoded()
    if (runs.length > 0) {
      flushTable()
      emitParagraph()
    }
  }

  const finishPict = (p: NonNullable<Group['pict']>) => {
    if (p.unsupported || !p.mime) {
      report.add('Only PNG and JPEG images can be imported; other pictures (EMF, WMF…) were left out.')
      return
    }
    const hex = p.hex.replace(/[^0-9a-fA-F]/g, '')
    const bytes = new Uint8Array(hex.length >> 1)
    for (let i = 0; i < bytes.length; i++) bytes[i] = parseInt(hex.slice(i * 2, i * 2 + 2), 16)
    const mime = sniffImage(bytes)
    if (!mime) {
      report.add('Only PNG and JPEG images can be imported; other pictures (EMF, WMF…) were left out.')
      return
    }
    if (bytes.length > MAX_IMAGE_BYTES) {
      report.add('An image over about 500 KB was left out; add a smaller copy with the Image element.')
      return
    }
    const image: ParsedBlock = { kind: 'image', src: toDataUri(bytes, mime), widthMm: p.widthMm, heightMm: p.heightMm }
    if (inTable) {
      endCellParagraph()
      cellBlocks.push(image)
      return
    }
    flushRuns()
    blocks().push(image)
  }

  const n = text.length
  let i = 0
  while (i < n) {
    const ch = text[i]!
    if (ch === '{') {
      flushDecoded()
      stack.push(g)
      g = { ...g, pict: undefined }
      i++
    } else if (ch === '}') {
      flushDecoded()
      if (g.pict) finishPict(g.pict)
      if (fontCapture && g.fonttbl && stack.length > 0 && !stack[stack.length - 1]!.fonttbl) fontCapture = null
      const closing = g
      const parent = stack.pop()
      if (!parent) throw new ImportError('That RTF document is damaged (unbalanced braces).')
      if (closing.target !== parent.target) {
        // Leaving a header or footer group.
        flushRuns()
        flushTable()
      }
      g = parent
      if (closing.field && closing.field !== parent.field && closing.target !== 'body') {
        const token = pageFieldToken(closing.field.inst)
        if (token) {
          add(token)
          suppressResult = true
        }
      }
      i++
    } else if (ch === '\\') {
      i++
      const c = text[i] ?? ''
      if (!/[A-Za-z]/.test(c)) {
        i++
        if (c === "'") {
          const hex = text.slice(i, i + 2)
          i += 2
          if (g.skipChars > 0) g.skipChars--
          else if (!g.skip && !g.pict && /^[0-9a-fA-F]{2}$/.test(hex)) pendingBytes.push(parseInt(hex, 16))
        } else {
          flushDecoded()
          if (c === '*') {
            // An ignorable destination: skipped unless it is one we read.
            const rest = /^\s*\\([A-Za-z]+)/.exec(text.slice(i))
            if (!rest || !READ_STARRED.has(rest[1]!)) g.skip = true
          } else if (c === '~') add(' ')
          else if (c === '_') add('-')
          else if (c === '\\' || c === '{' || c === '}') add(c)
          else if (c === '\n' || c === '\r') {
            // A backslash before a line break is a paragraph break.
            if (!g.skip) endParagraph()
          }
        }
        continue
      }
      let word = ''
      while (i < n && /[A-Za-z]/.test(text[i]!)) word += text[i++]
      let param: number | undefined
      let sign = 1
      if (text[i] === '-') {
        sign = -1
        i++
      }
      let digits = ''
      while (i < n && /[0-9]/.test(text[i]!)) digits += text[i++]
      if (digits) param = sign * parseInt(digits, 10)
      if (text[i] === ' ') i++
      control(word, param)
    } else if (ch === '\r' || ch === '\n') {
      i++
    } else {
      // Plain text up to the next control character.
      let j = i
      while (j < n && text[j] !== '\\' && text[j] !== '{' && text[j] !== '}' && text[j] !== '\r' && text[j] !== '\n') j++
      let chunk = text.slice(i, j)
      i = j
      if (g.skipChars > 0) {
        const cut = Math.min(g.skipChars, chunk.length)
        chunk = chunk.slice(cut)
        g.skipChars -= cut
      }
      flushDecoded()
      if (g.pict) g.pict.hex += chunk
      else if (g.skip) continue
      else if (g.fonttbl && fontCapture) {
        const semi = chunk.indexOf(';')
        fontCapture.name += semi >= 0 ? chunk.slice(0, semi) : chunk
        if (semi >= 0) {
          const family = fonts.get(fontCapture.index)?.family
          fonts.set(fontCapture.index, { name: fontCapture.name.trim(), family })
          fontCapture = null
        }
      } else if (g.colortbl) {
        for (const part of chunk) if (part === ';') commitColor()
      } else add(chunk)
    }
  }
  if (stack.length > 0) throw new ImportError('That RTF document is damaged (unbalanced braces).')
  flushRuns()
  flushTable()

  if (titlePage) doc.page.differentFirstPage = true
  else {
    doc.headerFirst = []
    doc.footerFirst = []
  }
  doc.report = [...report]
  return resolveHighlights(doc)

  function commitColor() {
    colors.push(colorBuf.r >= 0 ? `#${[colorBuf.r, colorBuf.g, colorBuf.b].map((v) => Math.max(0, Math.min(255, v)).toString(16).padStart(2, '0')).join('').toUpperCase()}` : '')
    colorBuf = { r: -1, g: -1, b: -1 }
  }

  function endParagraph() {
    flushDecoded()
    if (inTable) {
      // A paragraph inside a table cell stays in the cell.
      endCellParagraph()
      return
    }
    flushTable()
    emitParagraph()
  }

  function endCell() {
    flushDecoded()
    if (cell.length === 0 && cellBlocks.length === 0 && runs.length > 0) {
      // Some writers leave out intbl: the text before cell is still the cell's.
      cell = runs
      runs = []
    }
    endCellParagraph()
    rowCells.push({ text: blocksText(cellBlocks).trim(), blocks: cellBlocks })
    cellBlocks = []
  }

  function endRow() {
    if (!table) table = { rows: [], edges: [] }
    // \cellx gives each cell's right edge; widths are the differences, from the row's left edge.
    const known = rowCellx.length === rowCells.length && rowCells.length > 0
    table.edges.push(known ? [rowLeft, ...rowCellx] : null)
    if (known) {
      const edges = [rowLeft, ...rowCellx]
      const total = rowCellx[rowCellx.length - 1]! - rowLeft
      rowCells.forEach((c, k) => {
        const w = edges[k + 1]! - edges[k]!
        if (total > 0 && w > 0) c.widthPct = (w / total) * 100
      })
    }
    rowCells.forEach((c, k) => {
      if (rowFills[k]) c.fill = rowFills[k]
    })
    if (table.rows.length === 0 && rowHeader) table.headerRow = true
    table.rows.push(rowCells)
    rowCells = []
    inTable = false
  }

  function control(word: string, param: number | undefined) {
    // Text decoded so far belongs before whatever this control word does (a symbol, a format change, a break).
    flushDecoded()
    if (g.pict) {
      if (word === 'pngblip') g.pict.mime = 'image/png'
      else if (word === 'jpegblip') g.pict.mime = 'image/jpeg'
      else if (word === 'emfblip' || word === 'wmetafile' || word === 'macpict' || word === 'pmmetafile' || word === 'dibitmap' || word === 'wbitmap') g.pict.unsupported = true
      else if (word === 'picwgoal' && param) g.pict.widthMm = param / TWIPS_PER_MM
      else if (word === 'pichgoal' && param) g.pict.heightMm = param / TWIPS_PER_MM
      return
    }
    if (g.skip) return
    if (word === 'pict') {
      g.pict = { hex: '' }
      return
    }
    if (SKIPPED.has(word)) {
      g.skip = true
      return
    }
    // A list's number text carries its own \pard\plain, which must not reset the paragraph it belongs to.
    if (g.listtext && (word === 'pard' || word === 'plain')) return
    switch (word) {
      case 'fldinst':
        g.field = { inst: '' }
        return
      case 'fldrslt':
        g.field = undefined
        if (suppressResult) {
          g.skip = true
          suppressResult = false
        }
        return
      case 'listtext':
      case 'pntext':
        g.listtext = true
        marker = ''
        return
      case 'sv':
        g.sv = true
        return
      case 'shptxt':
        report.add(TEXT_BOX_NOTE)
        g.sv = false
        return
      case 'fonttbl':
        g.fonttbl = true
        return
      case 'colortbl':
        g.colortbl = true
        colorBuf = { r: -1, g: -1, b: -1 }
        return
      case 'red':
        colorBuf.r = param ?? 0
        return
      case 'green':
        colorBuf.g = param ?? 0
        return
      case 'blue':
        colorBuf.b = param ?? 0
        return
      case 'ansicpg':
        if (param) codePage = param
        return
      case 'uc':
        uc = param ?? 1
        return
      case 'deff':
        defaultFont = param
        return
      case 'titlepg':
        titlePage = true
        return
      case 'header':
      case 'headerr':
      case 'footer':
      case 'footerr':
      case 'headerf':
      case 'footerf':
        flushRuns()
        flushTable()
        g.target = word === 'headerf' ? 'headerFirst' : word === 'footerf' ? 'footerFirst' : word.startsWith('header') ? 'header' : 'footer'
        return
      case 'paperw':
        if (param) (doc.page.sizeMm ??= { width: 0, height: 0 }).width = param / TWIPS_PER_MM
        return
      case 'paperh':
        if (param) (doc.page.sizeMm ??= { width: 0, height: 0 }).height = param / TWIPS_PER_MM
        return
      case 'landscape':
        doc.page.landscape = true
        return
      case 'margl':
      case 'margr':
      case 'margt':
      case 'margb': {
        const m = (doc.page.marginsMm ??= { top: 18, right: 16, bottom: 18, left: 16 })
        const key = { margl: 'left', margr: 'right', margt: 'top', margb: 'bottom' }[word] as 'left'
        m[key] = Math.max(0, (param ?? 0) / TWIPS_PER_MM)
        return
      }
    }
    if (g.fonttbl) {
      if (word === 'f' && param !== undefined) {
        fontCapture = { index: param, name: '' }
        fonts.set(param, { name: '' })
      } else if (fontCapture && (word === 'fmodern' || word === 'froman' || word === 'fswiss' || word === 'fnil')) {
        fonts.set(fontCapture.index, { name: '', family: word.slice(1) })
      }
      return
    }
    if (g.colortbl) return

    // Table borders: a border word, then its line style (\brdrs, \brdrdb…) or \brdrnone / \brdrnil.
    if (/^(clbrdr[tlbr]|trbrdr[tlbrhv])$/.test(word)) {
      borderWord = true
      return
    }
    if (borderWord && word.startsWith('brdr')) {
      if (!/^brdr(none|nil|w|cf|sp)$/.test(word)) {
        table ??= { rows: [], edges: [] }
        table.borders = true
        borderWord = false
      }
      return
    }
    borderWord = false

    switch (word) {
      case 'highlight':
        g.highlight = (param ?? 0) > 0
        break
      case 'b':
        g.bold = param !== 0
        break
      case 'i':
        g.italic = param !== 0
        break
      case 'fs':
        if (param) g.size = param
        break
      case 'cf':
        g.color = param
        break
      case 'f':
        g.font = param
        break
      case 'plain':
        g.bold = false
        g.italic = false
        g.size = undefined
        g.color = undefined
        g.font = undefined
        g.highlight = false
        break
      case 'pard':
        align = undefined
        space = { before: 0, after: 0, contextual: false }
        styleNo = undefined
        inTable = false
        break
      case 's':
        styleNo = param
        break
      case 'ql':
      case 'qj':
        align = 'left'
        break
      case 'qc':
        align = 'center'
        break
      case 'qr':
        align = 'right'
        break
      case 'sb':
        space.before = Math.max(0, param ?? 0)
        break
      case 'sa':
        space.after = Math.max(0, param ?? 0)
        break
      case 'contextualspace':
        space.contextual = true
        break
      case 'par':
      case 'sect':
        endParagraph()
        break
      case 'line':
        add('\n')
        break
      case 'u': {
        if (param === undefined) break
        add(String.fromCharCode(param < 0 ? param + 65536 : param))
        g.skipChars = uc
        break
      }
      case 'trowd':
        // Word writes a row's definition twice: before its cells and again just before \row. The second one must not
        // throw away the cells read in between.
        if (rowCells.length === 0 && cell.length === 0 && cellBlocks.length === 0) {
          flushRuns()
          rowHeader = false
        }
        rowCellx = []
        rowFills = []
        cellFill = undefined
        rowLeft = 0
        table ??= { rows: [], edges: [] }
        break
      case 'clcbpat':
        cellFill = param !== undefined && colors[param] ? colors[param] : undefined
        break
      case 'trleft':
        rowLeft = param ?? 0
        break
      case 'trhdr':
        rowHeader = true
        break
      case 'cellx':
        if (param !== undefined) {
          rowCellx.push(param)
          rowFills.push(cellFill)
        }
        cellFill = undefined
        break
      case 'intbl':
        inTable = true
        break
      case 'cell':
        endCell()
        break
      case 'row':
        endRow()
        break
      default:
        if (SYMBOLS[word]) add(SYMBOLS[word]!)
        break
    }
  }
}
