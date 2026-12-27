/**
 * Layout model v1 as TypeScript types. Mirrors docs/layout-model.md and Verso.Rendering.Layout.LayoutParser,
 * which stay the source of truth (the server validates every save).
 */

export const LAYOUT_SCHEMA_VERSION = 1
export const MAX_REGION_HEIGHT_MM = 150
export const MAX_COORDINATE_MM = 420
export const MAX_ELEMENTS = 500
export const MAX_TEXT_CHARS = 10_000
export const MAX_IMAGE_DATA_URI_CHARS = 700_000
export const MAX_GRID_COLUMNS = 12
export const MAX_GRID_ROWS = 200
export const MAX_GRID_CELLS = 1_200
export const MAX_GRID_CELL_CHARS = 2_000
export const DEFAULT_GRID_BORDER_COLOR = '#C4CDD6'

export const FILTERS = ['date', 'time', 'datetime', 'money', 'number', 'upper', 'lower', 'year', 'month', 'day'] as const
export type Filter = (typeof FILTERS)[number]

export type Align = 'left' | 'center' | 'right'
export type FontFamily = 'sans' | 'serif' | 'mono'

export interface TextStyle {
  fontSizePt?: number
  bold?: boolean
  italic?: boolean
  align?: Align
  color?: string
  font?: FontFamily
}

export interface TableColumn {
  header: string
  binding: string
  filter?: Filter
  align?: Align
  widthPct?: number
}

/** One cell of a fixed table (ADR 0037). `span` merges it across that many columns (default 1). */
export interface GridCell {
  text: string
  style?: TextStyle
  fill?: string
  span?: number
}

export interface GridRow {
  cells: GridCell[]
}

export type GridBorders = 'all' | 'rows' | 'none'

export interface GridProps {
  columns: { widthPct?: number }[]
  rows: GridRow[]
  borders?: GridBorders
  borderColor?: string
  /** The default for every cell; a cell's style overrides it property by property. */
  style?: TextStyle
}

export interface ImageProps {
  src?: string
  shared?: string
  alt?: string
  /** Page layouts only. */
  fit?: 'contain' | 'cover'
  /** Emails only (ADR 0079): width in pixels, side and an optional link. */
  widthPx?: number
  align?: Align
  link?: string
}

export type ElementContent =
  | { type: 'text'; props: { text: string; style?: TextStyle } }
  | { type: 'field'; props: { binding: string; filter?: Filter; label?: string; style?: TextStyle } }
  | { type: 'table'; props: { binding: string; columns: TableColumn[]; emptyText?: string; style?: TextStyle } }
  | { type: 'grid'; props: GridProps }
  | { type: 'divider'; props: { thicknessPt?: number; color?: string } }
  | { type: 'box'; props: { borderColor?: string; fill?: string; radiusMm?: number } }
  /** An image holds its own picture (`src`) or names a shared image by key (`shared`, ADR 0050), never both. */
  | { type: 'image'; props: ImageProps }
  /** An email's button (ADR 0079). `link`: an address with fields after the server name, or one field alone. */
  | { type: 'button'; props: { label: string; link: string; color?: string; align?: Align } }
  /** A barcode or QR code (ADR 0060). `value` may hold {{path}} tokens; `widthMm` / `heightMm` size it in the body (header and footer use the element box). */
  | { type: 'barcode'; props: BarcodeProps }
  | { type: 'signature'; props: { label?: string } }

export const CONDITION_OPS = [
  { value: 'filled', label: 'has a value', needsValue: false },
  { value: 'empty', label: 'is empty or missing', needsValue: false },
  { value: 'equals', label: 'equals', needsValue: true },
  { value: 'not-equals', label: 'does not equal', needsValue: true },
  { value: 'greater', label: 'is greater than', needsValue: true },
  { value: 'greater-or-equal', label: 'is at least', needsValue: true },
  { value: 'less', label: 'is less than', needsValue: true },
  { value: 'less-or-equal', label: 'is at most', needsValue: true },
] as const
export type ConditionOp = (typeof CONDITION_OPS)[number]['value']
export const MAX_CONDITION_VALUE_CHARS = 200

export const MAX_CONDITION_RULES = 30
export const MAX_CONDITION_GROUP_RULES = 20
/** Groups nest at most this many levels (the outermost group is level 1). */
export const MAX_CONDITION_DEPTH = 3

/**
 * One rule of a "Show when" (ADR 0062), never an expression: the value at `path` compared with a typed `value` or with the
 * value at another `field` (exactly one of them; neither for `filled` / `empty`).
 */
export interface ConditionRule {
  path: string
  op: ConditionOp
  value?: string
  field?: string
}

/** Holds when all or any of its rules hold. Groups nest. */
export interface ConditionGroup {
  match: 'all' | 'any'
  rules: Condition[]
}

export type Condition = ConditionRule | ConditionGroup

export const BARCODE_FORMATS = [
  { value: 'code128', label: 'Code 128', hint: 'Letters, digits and symbols (printable ASCII, up to 80 characters).' },
  { value: 'qr', label: 'QR code', hint: 'Any text, such as a payment link (up to 500 characters).' },
  { value: 'ean13', label: 'EAN-13', hint: '12 digits (the check digit is added) or 13 digits (it is verified).' },
  { value: 'code39', label: 'Code 39', hint: 'Capital letters, digits and - . space $ / + % (up to 40 characters).' },
  { value: 'itf', label: 'Interleaved 2 of 5', hint: 'An even number of digits (up to 40).' },
] as const
export type BarcodeFormat = (typeof BARCODE_FORMATS)[number]['value']
export const QR_LEVELS = [
  { value: 'l', label: 'Low (about 7% can be damaged)' },
  { value: 'm', label: 'Medium (about 15%)' },
  { value: 'q', label: 'Quartile (about 25%)' },
  { value: 'h', label: 'High (about 30%)' },
] as const
export type QrLevel = (typeof QR_LEVELS)[number]['value']
export const MAX_BARCODE_VALUE_CHARS = 500

export interface BarcodeProps {
  format: BarcodeFormat
  value: string
  /** Print the value under the bars. Default: yes, except for a QR code. */
  showText?: boolean
  color?: string
  /** QR error-correction level; default medium. */
  level?: QrLevel
  widthMm?: number
  heightMm?: number
}

export type ElementType = ElementContent['type']

/** `showWhen` (ADR 0062): the element appears only when it holds for the data; absent = always. */
export type PositionedElement = { id: string; xMm: number; yMm: number; widthMm: number; heightMm: number; showWhen?: Condition } & ElementContent
export type FlowBlock = { id: string; spaceBeforeMm?: number; showWhen?: Condition } & ElementContent
export type LayoutElement = PositionedElement | FlowBlock

/** On which pages a header or footer is printed (layout JSON `showOn`; absent means every page). */
export type PageVisibility = 'all' | 'first' | 'last' | 'not-first' | 'not-last'

export const PAGE_VISIBILITIES: { value: PageVisibility; label: string; short: string }[] = [
  { value: 'all', label: 'Every page', short: 'every page' },
  { value: 'first', label: 'First page only', short: 'first page only' },
  { value: 'last', label: 'Last page only', short: 'last page only' },
  { value: 'not-first', label: 'Every page except the first', short: 'all but the first page' },
  { value: 'not-last', label: 'Every page except the last', short: 'all but the last page' },
]

export const asPageVisibility = (v: unknown): PageVisibility => PAGE_VISIBILITIES.find((p) => p.value === v)?.value ?? 'all'

export interface FixedRegion {
  heightMm: number
  elements: PositionedElement[]
  showOn?: PageVisibility
}

export interface FlowRegion {
  blocks: FlowBlock[]
}

/** Look of an email (ADR 0079); a value left out has the server's default. */
export interface EmailTheme {
  accent?: string
  background?: string
  font?: FontFamily
  language?: string
  darkMode?: boolean
}

export interface EmailSettings {
  subject: string
  previewText?: string
  theme?: EmailTheme
}

export interface Layout {
  layoutSchemaVersion: number
  /** Set for an email template (ADR 0079): its blocks are the body, and it has no header or footer (see email.ts). */
  email?: EmailSettings
  header?: FixedRegion
  body?: FlowRegion
  footer?: FixedRegion
}

export type Region = 'header' | 'body' | 'footer'
export const REGIONS: Region[] = ['header', 'body', 'footer']

export const REGION_LABELS: Record<Region, string> = { header: 'Header', body: 'Body', footer: 'Footer' }

/** Which element types each region accepts (layout-model.md, "Element types"). */
export const ALLOWED_TYPES: Record<Region, ElementType[]> = {
  header: ['text', 'field', 'divider', 'box', 'image', 'barcode', 'signature'],
  body: ['text', 'field', 'table', 'grid', 'divider', 'image', 'barcode', 'signature'],
  footer: ['text', 'field', 'divider', 'box', 'image', 'barcode', 'signature'],
}

/** What an email's column accepts (ADR 0079). */
export const EMAIL_TYPES: ElementType[] = ['text', 'field', 'table', 'grid', 'image', 'button', 'divider']

export const TYPE_LABELS: Record<ElementType, string> = {
  text: 'Text',
  field: 'Data field',
  table: 'Repeating table',
  grid: 'Fixed table',
  image: 'Image',
  button: 'Button',
  divider: 'Divider',
  box: 'Box',
  barcode: 'Barcode / QR code',
  signature: 'Signature',
}

export interface PageSettings {
  size: string
  orientation: 'portrait' | 'landscape'
  marginsMm: { top: number; right: number; bottom: number; left: number }
}

export const DEFAULT_PAGE_SETTINGS: PageSettings = {
  size: 'A4',
  orientation: 'portrait',
  marginsMm: { top: 18, right: 16, bottom: 18, left: 16 },
}

export function pageSizeMm(page: PageSettings): { width: number; height: number } {
  return page.orientation === 'landscape' ? { width: 297, height: 210 } : { width: 210, height: 297 }
}

export function contentWidthMm(page: PageSettings): number {
  return pageSizeMm(page).width - page.marginsMm.left - page.marginsMm.right
}

export function emptyLayout(): Layout {
  return { layoutSchemaVersion: LAYOUT_SCHEMA_VERSION }
}

export function isPositioned(element: LayoutElement): element is PositionedElement {
  return 'xMm' in element
}

/** Reads a page layout from the API (an email's is read by fromEmailLayout). Anything unexpected is kept as is; the server is the validator. */
export function asLayout(value: unknown): Layout {
  if (value && typeof value === 'object' && !Array.isArray(value)) return value as Layout
  return emptyLayout()
}

export function asPageSettings(value: unknown): PageSettings {
  const v = value as Partial<PageSettings> | null | undefined
  if (!v || !v.marginsMm) return structuredClone(DEFAULT_PAGE_SETTINGS)
  return {
    size: v.size ?? 'A4',
    orientation: v.orientation === 'landscape' ? 'landscape' : 'portrait',
    marginsMm: { ...v.marginsMm },
  }
}
