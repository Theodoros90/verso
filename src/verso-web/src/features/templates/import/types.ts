/** What the DOCX and RTF readers hand to the layout builder: a plain, format-neutral description of a document. */

export interface ParaStyle {
  fontSizePt?: number
  bold?: boolean
  italic?: boolean
  align?: 'left' | 'center' | 'right'
  /** `#RRGGBB` */
  color?: string
  /** The font's name as written in the file; mapped to sans / serif / mono when the layout is built. */
  fontName?: string
  /** Paragraph spacing above and below, in mm. */
  spaceBeforeMm?: number
  spaceAfterMm?: number
  /** Word's "Don't add space between paragraphs of the same style" (list paragraphs use it). */
  contextual?: boolean
  /** The text is highlighted (a marker colour behind it). Used only while a file is read. */
  highlight?: boolean
}

/**
 * Private-use characters a reader puts around highlighted text, so that {@link resolveHighlights} can find highlighted
 * `[placeholders]` once the whole document is read. They never reach the layout.
 */
export const HIGHLIGHT_START = ''
export const HIGHLIGHT_END = ''
export const markHighlight = (text: string) => (text.trim() ? `${HIGHLIGHT_START}${text}${HIGHLIGHT_END}` : text)

/** A placeholder's label as a data field name: "Client Name" → `clientName`, "DD/MM/YYYY" → `ddMmYyyy`. */
export function placeholderName(label: string): string {
  const words = label.split(/[^A-Za-z0-9]+/).filter(Boolean)
  const name = words
    .map((w) => (w.length > 1 && w === w.toUpperCase() ? w.charAt(0) + w.slice(1).toLowerCase() : w))
    .map((w, i) => (i === 0 ? w.charAt(0).toLowerCase() + w.slice(1) : w.charAt(0).toUpperCase() + w.slice(1)))
    .join('')
    .slice(0, 60)
  if (!name) return 'field'
  if (!/^[A-Za-z_]/.test(name)) return `field${name}`
  // {{page}} and {{pages}} are page numbers in a header or footer.
  return name === 'page' || name === 'pages' ? `${name}Value` : name
}

/** Turns highlighted `[labels]` into `{{fields}}` in a text with highlight marks, and removes the marks. */
export function resolveHighlightedText(text: string, names: Set<string>): string {
  if (!text.includes(HIGHLIGHT_START)) return text
  let plain = ''
  const lit: boolean[] = []
  let on = false
  for (const ch of text) {
    if (ch === HIGHLIGHT_START) on = true
    else if (ch === HIGHLIGHT_END) on = false
    else {
      plain += ch
      for (let k = 0; k < ch.length; k++) lit.push(on)
    }
  }
  return plain.replace(/\[([^[\]\n]{1,80})\]/g, (whole, label: string, at: number) => {
    const start = at + 1
    let marked = true
    for (let k = 0; k < label.length; k++) if (!/\s/.test(label[k]!) && !lit[start + k]) marked = false
    if (!marked || !/[A-Za-z0-9]/.test(label)) return whole
    const name = placeholderName(label)
    names.add(name)
    return `{{${name}}}`
  })
}

/** Resolves the highlight marks of a whole document (see {@link resolveHighlightedText}) and reports the fields made. */
export function resolveHighlights(doc: ParsedDoc): ParsedDoc {
  const names = new Set<string>()
  const blocks = (list: ParsedBlock[]): ParsedBlock[] =>
    list.map((b) => {
      if (b.kind === 'para') {
        const { highlight: _h, ...style } = b.style
        return { ...b, text: resolveHighlightedText(b.text, names), style }
      }
      if (b.kind === 'table') return { ...b, rows: b.rows.map((r) => r.map((c) => ({ ...c, text: resolveHighlightedText(c.text, names), blocks: blocks(c.blocks) }))) }
      return b
    })
  const out: ParsedDoc = {
    ...doc,
    body: blocks(doc.body),
    header: blocks(doc.header),
    footer: blocks(doc.footer),
    headerFirst: blocks(doc.headerFirst),
    footerFirst: blocks(doc.footerFirst),
  }
  if (names.size > 0) {
    const list = [...names].slice(0, 8).map((n) => `{{${n}}}`).join(', ')
    const more = names.size > 8 ? ` and ${names.size - 8} more` : ''
    out.report = [...doc.report, `Highlighted placeholders in square brackets became data fields (${list}${more}). Add them to the data model before publishing.`]
  }
  return out
}

export interface ParsedCell {
  /** The cell's paragraphs as plain text, one per line. */
  text: string
  /** What the cell holds, in order: paragraphs with their styles, images, nested tables. */
  blocks: ParsedBlock[]
  /** The cell's share of the table's width, in percent, when the file says. */
  widthPct?: number
  /** The cell's background shading, `#RRGGBB`. */
  fill?: string
  /** The first column of the table's grid the cell covers, and how many columns it covers, when the file says. */
  col?: number
  span?: number
}

export type ParsedBlock =
  | { kind: 'para'; text: string; style: ParaStyle; styleId?: string }
  | { kind: 'image'; src: string; widthMm?: number; heightMm?: number }
  | {
      kind: 'table'
      rows: ParsedCell[][]
      style: ParaStyle
      /** The first row is marked to repeat at the top of every page (Word's "Repeat as header row", RTF `\trhdr`). */
      headerRow?: boolean
      /** The widths of the table's grid columns, in percent, that the cells' `col` and `span` refer to. */
      columnsPct?: number[]
      /** Whether the table draws cell borders. */
      borders?: boolean
    }

export interface ParsedPage {
  landscape?: boolean
  marginsMm?: { top: number; right: number; bottom: number; left: number }
  /** Page size in mm as written in the file (width, height), to report when it isn't A4. */
  sizeMm?: { width: number; height: number }
  /** Word's "Different first page": the first page has its own header and footer (possibly empty). */
  differentFirstPage?: boolean
}

export interface ParsedDoc {
  body: ParsedBlock[]
  header: ParsedBlock[]
  footer: ParsedBlock[]
  /** The first page's own header and footer, when the document has a different first page. */
  headerFirst: ParsedBlock[]
  footerFirst: ParsedBlock[]
  page: ParsedPage
  /** Notes for the author about what was approximated or left out. Each appears once. */
  report: string[]
}

export class ImportError extends Error {
  constructor(message: string) {
    super(message)
    this.name = 'ImportError'
  }
}

export const MAX_FILE_BYTES = 20 * 1024 * 1024
/** Images are embedded as data URIs; the layout allows about 500 KB of image (700 000 characters of base64). */
export const MAX_IMAGE_BYTES = 500_000
export const MAX_PARAGRAPHS = 5000

export function toDataUri(bytes: Uint8Array, mime: 'image/png' | 'image/jpeg'): string {
  let binary = ''
  for (let i = 0; i < bytes.length; i += 0x8000) binary += String.fromCharCode(...bytes.subarray(i, i + 0x8000))
  return `data:${mime};base64,${btoa(binary)}`
}

/** `image/png` or `image/jpeg` from the file's first bytes, or null for anything the layout can't hold (GIF, EMF, WMF…). */
export function sniffImage(bytes: Uint8Array): 'image/png' | 'image/jpeg' | null {
  if (bytes.length > 8 && bytes[0] === 0x89 && bytes[1] === 0x50 && bytes[2] === 0x4e && bytes[3] === 0x47) return 'image/png'
  if (bytes.length > 3 && bytes[0] === 0xff && bytes[1] === 0xd8 && bytes[2] === 0xff) return 'image/jpeg'
  return null
}

export const TWIPS_PER_MM = 56.6929

/** The plain text of cell content: paragraphs one per line, a nested table one row per line. */
export function blocksText(blocks: ParsedBlock[]): string {
  return blocks
    .map((b) => (b.kind === 'para' ? b.text : b.kind === 'table' ? b.rows.map((r) => r.map((c) => c.text).filter(Boolean).join(' ')).join('\n') : ''))
    .filter((t) => t.trim())
    .join('\n')
}

/**
 * A list marker as plain text. Word draws bullets with symbol-font characters (Symbol's U+F0B7, a private-use code, or
 * `·` in an RTF list text) that mean nothing in another font, so any marker without a letter or digit becomes `•`, except
 * a plain dash or asterisk.
 */
export function listMarker(raw: string): string {
  const marker = raw.replace(/\s+/g, '')
  if (!marker) return ''
  if (/[A-Za-z0-9]/.test(marker) || /^[-–—*]$/.test(marker)) return marker
  return '•'
}

/**
 * A word processor's page-number field as Verso's header and footer token: PAGE → `{{page}}`, NUMPAGES (or SECTIONPAGES) →
 * `{{pages}}`. Any other field returns null and keeps the text it currently shows.
 */
export function pageFieldToken(instruction: string): string | null {
  const m = /^\s*(PAGE|NUMPAGES|SECTIONPAGES)\b/i.exec(instruction)
  if (!m) return null
  return m[1]!.toUpperCase() === 'PAGE' ? '{{page}}' : '{{pages}}'
}
