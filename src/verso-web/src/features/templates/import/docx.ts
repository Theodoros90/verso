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
import { readZip, type Zip } from './zip'

const W = 'http://schemas.openxmlformats.org/wordprocessingml/2006/main'
const R = 'http://schemas.openxmlformats.org/officeDocument/2006/relationships'
const A = 'http://schemas.openxmlformats.org/drawingml/2006/main'
const WP = 'http://schemas.openxmlformats.org/drawingml/2006/wordprocessingDrawing'
const MC = 'http://schemas.openxmlformats.org/markup-compatibility/2006'
const V = 'urn:schemas-microsoft-com:vml'

const MAX_XML_NODES = 200_000
const EMU_PER_MM = 36_000
const PT_MM = 0.3528

export const TEXT_BOX_NOTE = 'Text in text boxes was placed as ordinary paragraphs after the paragraph the box is anchored to; move it where it belongs.'

function parseXml(bytes: Uint8Array | null): Document | null {
  if (!bytes) return null
  const text = new TextDecoder('utf-8').decode(bytes)
  // Document type declarations can define entities that expand into huge text; Word never writes them.
  if (/<!DOCTYPE|<!ENTITY/i.test(text)) throw new ImportError('The document contains a document type declaration, which is not allowed.')
  const doc = new DOMParser().parseFromString(text, 'application/xml')
  if (doc.getElementsByTagName('parsererror').length > 0) throw new ImportError('The document’s XML could not be read.')
  if (doc.getElementsByTagName('*').length > MAX_XML_NODES) throw new ImportError('The document is too complex to import.')
  return doc
}

const kids = (el: Element | null | undefined, name: string): Element[] =>
  el ? [...el.children].filter((c) => c.localName === name && c.namespaceURI === W) : []
const first = (el: Element | null | undefined, name: string): Element | null => kids(el, name)[0] ?? null
const attr = (el: Element | null | undefined, name: string): string | null => el?.getAttributeNS(W, name) ?? el?.getAttribute(`w:${name}`) ?? null
/** A Word on/off property: present means on unless `val` is 0/false/off. */
const flag = (el: Element | null | undefined): boolean | undefined => {
  if (!el) return undefined
  const v = attr(el, 'val')
  return !(v === '0' || v === 'false' || v === 'off')
}

/** Children of `el` in the Word namespace, looking through content controls and custom XML wrappers. */
function wordChildren(el: Element, name: string): Element[] {
  const out: Element[] = []
  for (const c of el.children) {
    if (c.namespaceURI !== W) continue
    if (c.localName === name) out.push(c)
    else if (c.localName === 'sdt') out.push(...wordChildren(first(c, 'sdtContent') ?? c, name))
    else if (c.localName === 'customXml') out.push(...wordChildren(c, name))
  }
  return out
}

interface StyleDef extends ParaStyle {
  basedOn?: string
  /** A table style: whether it draws cell borders. */
  borders?: boolean
  numId?: string
  ilvl?: number
}

interface Level {
  fmt: string
  text: string
  start: number
}

function runProps(rPr: Element | null | undefined): ParaStyle {
  const s: ParaStyle = {}
  if (!rPr) return s
  const b = flag(first(rPr, 'b'))
  if (b !== undefined) s.bold = b
  const i = flag(first(rPr, 'i'))
  if (i !== undefined) s.italic = i
  const sz = Number(attr(first(rPr, 'sz'), 'val'))
  if (sz > 0) s.fontSizePt = sz / 2
  const color = attr(first(rPr, 'color'), 'val')
  if (color && /^[0-9a-f]{6}$/i.test(color)) s.color = `#${color.toUpperCase()}`
  const fonts = first(rPr, 'rFonts')
  const font = attr(fonts, 'ascii') ?? attr(fonts, 'hAnsi')
  if (font) s.fontName = font
  const highlight = attr(first(rPr, 'highlight'), 'val')
  if (highlight) s.highlight = highlight !== 'none'
  return s
}

/** Whether a `tblBorders` or `tcBorders` element draws any line. */
function drawsBorders(borders: Element | null | undefined): boolean {
  return [...(borders?.children ?? [])].some((b) => {
    const val = attr(b, 'val')
    return !!val && val !== 'nil' && val !== 'none'
  })
}

const alignOf = (jc: string | null): ParaStyle['align'] | undefined =>
  jc === 'center' ? 'center' : jc === 'right' || jc === 'end' ? 'right' : jc === 'left' || jc === 'start' || jc === 'both' || jc === 'distribute' ? 'left' : undefined

/** Alignment, spacing and contextual spacing of a paragraph's (or a style's) properties. */
function paraProps(pPr: Element | null | undefined): ParaStyle {
  const s: ParaStyle = {}
  if (!pPr) return s
  const align = alignOf(attr(first(pPr, 'jc'), 'val'))
  if (align) s.align = align
  const spacing = first(pPr, 'spacing')
  const before = Number(attr(spacing, 'before'))
  const after = Number(attr(spacing, 'after'))
  if (attr(spacing, 'before') !== null && before >= 0) s.spaceBeforeMm = before / TWIPS_PER_MM
  if (attr(spacing, 'after') !== null && after >= 0) s.spaceAfterMm = after / TWIPS_PER_MM
  const contextual = flag(first(pPr, 'contextualSpacing'))
  if (contextual !== undefined) s.contextual = contextual
  return s
}

interface Context {
  zip: Zip
  rels: Map<string, string>
  styles: Map<string, StyleDef>
  /** The paragraph style a paragraph without `pStyle` has ("Normal"). */
  defaultParaStyle?: string
  defaults: ParaStyle
  /** Inside a table: what its table style sets for paragraphs (usually no spacing). */
  tableStyle: ParaStyle
  numbering: Map<string, Map<number, Level>>
  /** Per list: the current number of each level. */
  counters: Map<string, number[]>
  report: Set<string>
  paragraphs: { count: number }
  /** A header or footer part: page-number fields become {{page}} and {{pages}} there. */
  band: boolean
}

function resolveStyle(ctx: Context, id: string | null | undefined, depth = 0): Omit<StyleDef, 'basedOn'> {
  const def = id ? ctx.styles.get(id) : undefined
  if (!def) return {}
  const base = def.basedOn && depth < 6 ? resolveStyle(ctx, def.basedOn, depth + 1) : {}
  const { basedOn: _basedOn, ...own } = def
  return { ...base, ...own }
}

async function readRels(zip: Zip, relsPath: string): Promise<Map<string, string>> {
  const rels = new Map<string, string>()
  const relDoc = parseXml(await zip.read(relsPath))
  for (const r of relDoc?.getElementsByTagName('Relationship') ?? []) {
    if (r.getAttribute('TargetMode') !== 'External') rels.set(r.getAttribute('Id') ?? '', r.getAttribute('Target') ?? '')
  }
  return rels
}

async function loadContext(zip: Zip): Promise<Context> {
  const ctx: Context = {
    zip,
    rels: await readRels(zip, 'word/_rels/document.xml.rels'),
    styles: new Map(),
    defaults: {},
    tableStyle: {},
    numbering: new Map(),
    counters: new Map(),
    report: new Set(),
    paragraphs: { count: 0 },
    band: false,
  }
  const styles = parseXml(await zip.read('word/styles.xml'))?.documentElement
  const docDefaults = first(styles, 'docDefaults')
  ctx.defaults = { ...runProps(first(first(docDefaults, 'rPrDefault'), 'rPr')), ...paraProps(first(first(docDefaults, 'pPrDefault'), 'pPr')) }
  for (const st of kids(styles, 'style')) {
    const id = attr(st, 'styleId')
    if (!id) continue
    const pPr = first(st, 'pPr')
    const def: StyleDef = { ...paraProps(pPr), ...runProps(first(st, 'rPr')) }
    const basedOn = attr(first(st, 'basedOn'), 'val')
    if (basedOn) def.basedOn = basedOn
    const tblBorders = first(first(st, 'tblPr'), 'tblBorders')
    if (tblBorders) def.borders = drawsBorders(tblBorders)
    const numPr = first(pPr, 'numPr')
    if (numPr) {
      def.numId = attr(first(numPr, 'numId'), 'val') ?? undefined
      def.ilvl = Number(attr(first(numPr, 'ilvl'), 'val')) || 0
    }
    ctx.styles.set(id, def)
    const isDefault = attr(st, 'default')
    if (attr(st, 'type') === 'paragraph' && (isDefault === '1' || isDefault === 'true' || isDefault === 'on')) ctx.defaultParaStyle ??= id
  }

  const numbering = parseXml(await zip.read('word/numbering.xml'))?.documentElement
  const abstracts = new Map<string, Map<number, Level>>()
  for (const an of kids(numbering, 'abstractNum')) {
    const levels = new Map<number, Level>()
    for (const lvl of kids(an, 'lvl')) {
      levels.set(Number(attr(lvl, 'ilvl')) || 0, {
        fmt: attr(first(lvl, 'numFmt'), 'val') ?? 'decimal',
        text: attr(first(lvl, 'lvlText'), 'val') ?? '',
        start: Number(attr(first(lvl, 'start'), 'val') ?? 1),
      })
    }
    abstracts.set(attr(an, 'abstractNumId') ?? '', levels)
  }
  for (const num of kids(numbering, 'num')) {
    const levels = abstracts.get(attr(first(num, 'abstractNumId'), 'val') ?? '')
    if (levels) ctx.numbering.set(attr(num, 'numId') ?? '', levels)
  }
  return ctx
}

/** Reads a DOCX package into blocks. Approximate by design: see the report for what is simplified or left out. */
export async function parseDocx(buffer: ArrayBuffer): Promise<ParsedDoc> {
  const zip = readZip(buffer)
  const main = parseXml(await zip.read('word/document.xml'))
  const body = first(main?.documentElement, 'body')
  if (!main || !body) throw new ImportError('The package has no Word document.')
  const ctx = await loadContext(zip)

  const blocks = await readBlocks(ctx, body)
  const doc: ParsedDoc = { body: blocks, header: [], footer: [], headerFirst: [], footerFirst: [], page: {}, report: [] }

  const sect = last(kids(body, 'sectPr'))
  if (sect) {
    const size = first(sect, 'pgSz')
    const w = Number(attr(size, 'w'))
    const h = Number(attr(size, 'h'))
    if (w > 0 && h > 0) {
      doc.page.sizeMm = { width: w / TWIPS_PER_MM, height: h / TWIPS_PER_MM }
      doc.page.landscape = w > h
    }
    const mar = first(sect, 'pgMar')
    if (mar) {
      const m = (n: string) => Math.max(0, Number(attr(mar, n)) / TWIPS_PER_MM) || 0
      doc.page.marginsMm = { top: m('top'), right: m('right'), bottom: m('bottom'), left: m('left') }
    }
    const titlePage = flag(first(sect, 'titlePg')) === true
    if (titlePage) doc.page.differentFirstPage = true
    const bands = [
      ['headerReference', 'default', 'header'],
      ['footerReference', 'default', 'footer'],
      ['headerReference', 'first', 'headerFirst'],
      ['footerReference', 'first', 'footerFirst'],
    ] as const
    for (const [kind, type, target] of bands) {
      if (type === 'first' && !titlePage) continue
      const refs = kids(sect, kind)
      const ref = refs.find((r) => attr(r, 'type') === type) ?? (type === 'default' ? refs.find((r) => attr(r, 'type') !== 'first' && attr(r, 'type') !== 'even') : undefined)
      const part = ref ? ctx.rels.get(ref.getAttributeNS(R, 'id') ?? ref.getAttribute('r:id') ?? '') : undefined
      if (!part || part.includes('..') || part.startsWith('/')) continue
      const partDoc = parseXml(await zip.read(`word/${part}`))
      if (!partDoc) continue
      const partCtx: Context = { ...ctx, rels: await readRels(zip, `word/_rels/${part}.rels`), tableStyle: {}, band: true }
      doc[target] = await readBlocks(partCtx, partDoc.documentElement)
    }
  }
  doc.report = [...ctx.report]
  return resolveHighlights(doc)
}

const last = <T>(list: T[]): T | undefined => list[list.length - 1]

/** Paragraphs, tables and drawings under `container`, in order. Content controls and similar wrappers are looked through. */
async function readBlocks(ctx: Context, container: Element): Promise<ParsedBlock[]> {
  const out: ParsedBlock[] = []
  for (const el of container.children) {
    if (el.namespaceURI !== W) continue
    if (el.localName === 'p') {
      if (++ctx.paragraphs.count > MAX_PARAGRAPHS) throw new ImportError('The document is too long to import.')
      out.push(...(await readParagraph(ctx, el)))
    } else if (el.localName === 'tbl') {
      out.push(await readTable(ctx, el))
    } else if (el.localName === 'sdt') {
      const content = first(el, 'sdtContent')
      if (content) out.push(...(await readBlocks(ctx, content)))
    } else if (el.localName === 'customXml') {
      out.push(...(await readBlocks(ctx, el)))
    }
  }
  return out
}

function formatNumber(n: number, fmt: string): string {
  const letters = (v: number) => {
    let s = ''
    for (let x = v; x > 0; x = Math.floor((x - 1) / 26)) s = String.fromCharCode(97 + ((x - 1) % 26)) + s
    return s
  }
  const roman = (v: number) => {
    const table: [number, string][] = [[1000, 'm'], [900, 'cm'], [500, 'd'], [400, 'cd'], [100, 'c'], [90, 'xc'], [50, 'l'], [40, 'xl'], [10, 'x'], [9, 'ix'], [5, 'v'], [4, 'iv'], [1, 'i']]
    let s = ''
    let x = v
    for (const [value, sym] of table) for (; x >= value; x -= value) s += sym
    return s
  }
  switch (fmt) {
    case 'lowerLetter':
      return letters(n)
    case 'upperLetter':
      return letters(n).toUpperCase()
    case 'lowerRoman':
      return roman(n)
    case 'upperRoman':
      return roman(n).toUpperCase()
    case 'decimalZero':
      return String(n).padStart(2, '0')
    default:
      return String(n)
  }
}

/** The next marker of a numbered or bulleted list ("1.", "a)", "•"), counting per list and level like Word does. */
function nextMarker(ctx: Context, numId: string, ilvl: number): string {
  const levels = ctx.numbering.get(numId)
  const level = levels?.get(ilvl)
  if (!levels || !level) return '•'
  if (level.fmt === 'none') return ''
  const counters = ctx.counters.get(numId) ?? []
  counters[ilvl] = (counters[ilvl] ?? level.start - 1) + 1
  counters.length = ilvl + 1
  ctx.counters.set(numId, counters)
  if (level.fmt === 'bullet') return listMarker(level.text) || '•'
  return level.text
    .replace(/%(\d)/g, (_, d: string) => {
      const at = Number(d) - 1
      const l = levels.get(at)
      return formatNumber(counters[at] ?? l?.start ?? 1, l?.fmt ?? 'decimal')
    })
    .trim()
}

async function readParagraph(ctx: Context, p: Element): Promise<ParsedBlock[]> {
  const pPr = first(p, 'pPr')
  const styleId = attr(first(pPr, 'pStyle'), 'val') ?? ctx.defaultParaStyle
  const { numId: styleNumId, ilvl: styleIlvl, ...styleProps } = resolveStyle(ctx, styleId)
  const base: ParaStyle = { ...ctx.defaults, ...ctx.tableStyle, ...styleProps, ...paraProps(pPr) }

  const numPr = first(pPr, 'numPr')
  const numId = attr(first(numPr, 'numId'), 'val') ?? styleNumId
  const ilvl = numPr && attr(first(numPr, 'ilvl'), 'val') !== null ? Number(attr(first(numPr, 'ilvl'), 'val')) || 0 : (styleIlvl ?? 0)
  const marker = numId && numId !== '0' ? nextMarker(ctx, numId, ilvl) : ''

  const runs: { text: string; style: ParaStyle }[] = []
  /** Pictures and text boxes anchored in the paragraph: they follow it. */
  const extra: ParsedBlock[] = []
  // Complex fields (begin … instruction … separate … shown result … end), innermost last. A page-number field in a band
  // is written as its token and its shown result ("1") is dropped.
  const fields: { instruction: string; replaced: boolean }[] = []

  const runChild = async (c: Element, style: ParaStyle): Promise<string> => {
    if (c.namespaceURI === MC && c.localName === 'AlternateContent') {
      // Word writes a modern drawing (Choice) and an old VML copy of it (Fallback): read only one.
      const choice = [...c.children].find((x) => x.localName === 'Choice') ?? [...c.children].find((x) => x.localName === 'Fallback')
      let text = ''
      for (const x of choice?.children ?? []) text += await runChild(x, style)
      return text
    }
    if (c.namespaceURI !== W) return ''
    switch (c.localName) {
      case 'fldChar': {
        const kind = attr(c, 'fldCharType')
        if (kind === 'begin') fields.push({ instruction: '', replaced: false })
        else if (kind === 'end') fields.pop()
        else if (kind === 'separate' && ctx.band) {
          const field = fields[fields.length - 1]
          const token = field ? pageFieldToken(field.instruction) : null
          if (field && token) {
            field.replaced = true
            return token
          }
        }
        return ''
      }
      case 'instrText': {
        const field = fields[fields.length - 1]
        if (field) field.instruction += c.textContent ?? ''
        return ''
      }
      case 't':
        return fields.some((f) => f.replaced) ? '' : (c.textContent ?? '')
      case 'tab':
      case 'ptab':
        return ' '
      case 'br':
      case 'cr':
        return '\n'
      case 'noBreakHyphen':
        return '-'
      case 'drawing':
        extra.push(...(await readDrawing(ctx, c)))
        return ''
      case 'pict':
        extra.push(...(await readVml(ctx, c)))
        return ''
      case 'object':
        ctx.report.add('An embedded object (such as a spreadsheet or equation) was left out.')
        return ''
      default:
        return ''
    }
  }

  const walk = async (node: Element) => {
    for (const el of node.children) {
      if (el.namespaceURI !== W) continue
      switch (el.localName) {
        case 'r': {
          const rPr = first(el, 'rPr')
          const style = { ...base, ...resolveStyle(ctx, attr(first(rPr, 'rStyle'), 'val')), ...runProps(rPr) }
          let text = ''
          for (const c of el.children) text += await runChild(c, style)
          if (text) runs.push({ text: style.highlight ? markHighlight(text) : text, style })
          break
        }
        case 'fldSimple': {
          const token = ctx.band ? pageFieldToken(attr(el, 'instr') ?? '') : null
          if (token) runs.push({ text: token, style: { ...base, ...runProps(first(first(el, 'r'), 'rPr')) } })
          else await walk(el)
          break
        }
        case 'hyperlink':
        case 'smartTag':
        case 'customXml':
        case 'ins':
        case 'moveTo':
          await walk(el)
          break
        case 'sdt':
          await walk(first(el, 'sdtContent') ?? el)
          break
      }
    }
  }
  await walk(p)

  const text = runs.map((r) => r.text).join('')
  const lead = runs.find((r) => r.text.trim())
  const style = lead?.style ?? base
  if (runs.some((r) => r.text.trim() && (r.style.bold !== style.bold || r.style.italic !== style.italic || r.style.fontSizePt !== style.fontSizePt || r.style.color !== style.color)))
    ctx.report.add('Mixed formatting inside a paragraph (for example one bold word) is simplified to the paragraph’s first style.')
  // A paragraph that only anchors a picture or a text box is not an empty line.
  if (!text.trim() && extra.length > 0) return extra
  const para: ParsedBlock = { kind: 'para', text: marker && text.trim() ? `${marker} ${text.replace(/^\s+/, '')}` : text, style: { ...style }, ...(styleId ? { styleId } : {}) }
  return [para, ...extra]
}

async function readDrawing(ctx: Context, drawing: Element): Promise<ParsedBlock[]> {
  const out: ParsedBlock[] = []
  const blip = drawing.getElementsByTagNameNS(A, 'blip')[0]
  if (blip) {
    const extent = drawing.getElementsByTagNameNS(WP, 'extent')[0]
    const cx = Number(extent?.getAttribute('cx'))
    const cy = Number(extent?.getAttribute('cy'))
    const image = await readImage(ctx, blip.getAttributeNS(R, 'embed') ?? blip.getAttribute('r:embed'), cx > 0 ? cx / EMU_PER_MM : undefined, cy > 0 ? cy / EMU_PER_MM : undefined)
    if (image) out.push(image)
  }
  const boxes = [...drawing.getElementsByTagNameNS(W, 'txbxContent')]
  for (const box of boxes) out.push(...(await readBlocks(ctx, box)))
  if (boxes.length > 0) ctx.report.add(TEXT_BOX_NOTE)
  if (!blip && boxes.length === 0) ctx.report.add('A shape, chart or SmartArt drawing was left out.')
  return out
}

/** An old-style (VML) drawing: a picture or a text box. */
async function readVml(ctx: Context, pict: Element): Promise<ParsedBlock[]> {
  const out: ParsedBlock[] = []
  const data = pict.getElementsByTagNameNS(V, 'imagedata')[0]
  if (data) {
    const shape = data.parentElement
    const css = shape?.getAttribute('style') ?? ''
    const size = (name: string) => {
      const m = new RegExp(`(?:^|;)\\s*${name}\\s*:\\s*([\\d.]+)pt`).exec(css)
      return m ? Number(m[1]) * PT_MM : undefined
    }
    const image = await readImage(ctx, data.getAttributeNS(R, 'id') ?? data.getAttribute('r:id'), size('width'), size('height'))
    if (image) out.push(image)
  }
  const boxes = [...pict.getElementsByTagNameNS(W, 'txbxContent')]
  for (const box of boxes) out.push(...(await readBlocks(ctx, box)))
  if (boxes.length > 0) ctx.report.add(TEXT_BOX_NOTE)
  if (!data && boxes.length === 0) ctx.report.add('A legacy drawing or embedded object was left out.')
  return out
}

async function readImage(ctx: Context, rid: string | null, widthMm: number | undefined, heightMm: number | undefined): Promise<ParsedBlock | null> {
  const target = rid ? ctx.rels.get(rid) : undefined
  if (!target || target.includes('..') || target.startsWith('/')) {
    ctx.report.add('An externally linked or unreadable image was left out.')
    return null
  }
  const bytes = await ctx.zip.read(`word/${target}`)
  const mime = bytes ? sniffImage(bytes) : null
  if (!bytes || !mime) {
    ctx.report.add('Only PNG and JPEG images can be imported; other pictures (GIF, EMF, WMF…) were left out.')
    return null
  }
  if (bytes.length > MAX_IMAGE_BYTES) {
    ctx.report.add('An image over about 500 KB was left out; add a smaller copy with the Image element.')
    return null
  }
  return { kind: 'image', src: toDataUri(bytes, mime), widthMm, heightMm }
}

async function readTable(ctx: Context, tbl: Element): Promise<ParsedBlock> {
  const tblPr = first(tbl, 'tblPr')
  const { numId: _numId, ilvl: _ilvl, borders: styleBorders, highlight: _hl, ...tableStyle } = resolveStyle(ctx, attr(first(tblPr, 'tblStyle'), 'val'))
  const grid = kids(first(tbl, 'tblGrid'), 'gridCol').map((c) => Number(attr(c, 'w')) || 0)
  const total = grid.reduce((a, b) => a + b, 0)
  const ownBorders = first(tblPr, 'tblBorders')
  let borders = ownBorders ? drawsBorders(ownBorders) : !!styleBorders

  const saved = ctx.tableStyle
  ctx.tableStyle = tableStyle
  let merged = false
  const trs = wordChildren(tbl, 'tr')
  const rows: ParsedCell[][] = []
  try {
    for (const tr of trs) {
      const row: ParsedCell[] = []
      let col = Math.max(0, Number(attr(first(first(tr, 'trPr'), 'gridBefore'), 'val')) || 0)
      for (const tc of wordChildren(tr, 'tc')) {
        const props = first(tc, 'tcPr')
        const span = Math.max(1, Number(attr(first(props, 'gridSpan'), 'val')) || 1)
        const vMerge = first(props, 'vMerge')
        if (vMerge) merged = true
        if (drawsBorders(first(props, 'tcBorders'))) borders = true
        // The lower cells of a vertical merge repeat nothing: their content is in the first cell.
        const continued = vMerge !== null && attr(vMerge, 'val') !== 'restart'
        if (kids(tc, 'tbl').length > 0) ctx.report.add('A table inside a table was flattened to text.')
        const blocks = continued ? [] : await readBlocks(ctx, tc)
        const width = grid.slice(col, col + span).reduce((a, b) => a + b, 0)
        const fill = attr(first(props, 'shd'), 'fill')
        row.push({
          text: blocksText(blocks).trim(),
          blocks,
          ...(total > 0 && width > 0 ? { widthPct: (width / total) * 100 } : {}),
          ...(fill && /^[0-9a-f]{6}$/i.test(fill) ? { fill: `#${fill.toUpperCase()}` } : {}),
          ...(total > 0 ? { col, span } : {}),
        })
        col += span
      }
      rows.push(row)
    }
  } finally {
    ctx.tableStyle = saved
  }
  if (merged) ctx.report.add('Cells merged down several rows were split again: their text is in the top cell.')

  const firstPara = rows.flat().flatMap((c) => c.blocks).find((b) => b.kind === 'para')
  const style: ParaStyle = firstPara?.kind === 'para' ? firstPara.style : { ...ctx.defaults, ...tableStyle }
  const headerRow = flag(first(first(trs[0], 'trPr'), 'tblHeader')) === true
  return {
    kind: 'table',
    rows,
    style,
    ...(headerRow ? { headerRow } : {}),
    ...(total > 0 ? { columnsPct: grid.map((w) => (w / total) * 100) } : {}),
    ...(borders ? { borders } : {}),
  }
}
