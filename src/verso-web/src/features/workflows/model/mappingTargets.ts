/**
 * Suggest mappings outside Map fields (ADR 0092): which settings it can fill, where their names come from, and how accepted pairs become the setting's text.
 * The model only pairs names; everything written here is written by Verso. Plain functions, no requests.
 */

export type TargetKind = 'parameters' | 'columns' | 'form-fields'

export interface SuggestTarget {
  kind: TargetKind
  /** The setting the pairs are written into. */
  setting: 'parameters' | 'columns' | 'formFields'
  /** Where the names to fill come from: the step's SQL, the chosen shared command, or the author. */
  names: 'sql' | 'command' | 'typed'
  /** The step writes or sends, so a wrong pair leaves Verso and a test run doesn't show it: suggestions start unticked. */
  changes: boolean
  /** What the author must do first. */
  blocked?: string
}

/** A pair the author accepted: the source field and the name it fills. */
export interface NamePair {
  from: string
  to: string
}

const text = (v: unknown) => (typeof v === 'string' ? v.trim() : '')
/** Mirrors the server: DatabaseQueryStep, ExcelRows and DeliverApiStep. */
const MAX_NAMES: Record<TargetKind, number> = { parameters: 20, columns: 50, 'form-fields': 30 }
const MAX_NAME_LENGTH = 200

/** The setting of a step that Suggest mappings can fill; undefined for the other steps. A setting the form hides isn't offered: its button is hidden with it. */
export function suggestTargetOf(type: string, config: Record<string, unknown>): SuggestTarget | undefined {
  const sql = text(config.sql) ? undefined : 'Type the SQL first.'
  const list = text(config.list) ? undefined : 'Fill in the list first: its items have the fields to choose from.'
  switch (type) {
    case 'query-database':
      return { kind: 'parameters', setting: 'parameters', names: 'sql', changes: false, blocked: sql }
    case 'write-database':
      return { kind: 'parameters', setting: 'parameters', names: 'sql', changes: true, blocked: sql }
    case 'call-procedure':
      return { kind: 'parameters', setting: 'parameters', names: 'typed', changes: config.effect === 'changes' }
    case 'run-command':
      return { kind: 'parameters', setting: 'parameters', names: 'command', changes: false, blocked: text(config.command) ? undefined : 'Choose a command first.' }
    case 'generate-csv':
    case 'generate-excel':
      return { kind: 'columns', setting: 'columns', names: 'typed', changes: false, blocked: list }
    case 'append-excel':
      return { kind: 'columns', setting: 'columns', names: 'typed', changes: true, blocked: list }
    case 'deliver-api':
      return { kind: 'form-fields', setting: 'formFields', names: 'typed', changes: true }
    default:
      return undefined
  }
}

const SEPARATORS = ['\t', ';', ',', '|']

/** One line of a CSV file: its separator is the one that occurs most; quoted fields may hold it. */
function splitHeader(line: string): string[] {
  const separator = SEPARATORS.map((s) => ({ s, n: line.split(s).length })).reduce((best, x) => (x.n > best.n ? x : best)).s
  const out: string[] = []
  let field = ''
  let quoted = false
  for (let i = 0; i < line.length; i++) {
    const c = line[i]!
    if (quoted) {
      if (c === '"' && line[i + 1] === '"') {
        field += '"'
        i++
      } else if (c === '"') quoted = false
      else field += c
    } else if (c === '"' && field.trim() === '') {
      quoted = true
      field = ''
    } else if (c === separator) {
      out.push(field.trim())
      field = ''
    } else field += c
  }
  out.push(field.trim())
  return out
}

export interface ParsedNames {
  names: string[]
  problem?: string
  /** Only the first of several pasted lines was used: the others may be rows of data. */
  firstLineOnly?: boolean
}

const VALID: Record<TargetKind, (name: string) => boolean> = {
  parameters: (n) => /^[A-Za-z_][A-Za-z0-9_]{0,63}$/.test(n),
  // The setting's lines are "Header = path", so a header can't hold an equals sign.
  // eslint-disable-next-line no-control-regex
  columns: (n) => !n.includes('=') && !/[\u0000-\u001f\u007f-\u009f]/.test(n),
  'form-fields': (n) => /^[A-Za-z0-9_.\-[\]]{1,64}$/.test(n),
}

/**
 * The names an author typed or pasted: one per line, or for columns the header line of a file. When the first line has a separator only that line is read,
 * so data rows pasted along with it never become names.
 */
export function parseTargetNames(input: string, kind: TargetKind): ParsedNames {
  const lines = input
    .replace(/^\uFEFF/, '')
    .split(/\r?\n/)
    .filter((l) => l.trim() !== '')
  const isHeader = kind === 'columns' && lines.length > 0 && SEPARATORS.some((s) => lines[0]!.trim().includes(s))
  const raw = isHeader ? splitHeader(lines[0]!) : lines.map((l) => (kind === 'parameters' ? l.trim().replace(/^@/, '') : l.trim()))
  const names = raw.filter(Boolean)
  const firstLineOnly = isHeader && lines.length > 1
  const result = (problem?: string): ParsedNames => ({ names, problem, firstLineOnly })

  if (isHeader && names.length < raw.length) return result('A column in that line has no name.')
  const bad = names.find((n) => n.length > MAX_NAME_LENGTH || !VALID[kind](n))
  if (bad) return result(`'${bad.length > 40 ? `${bad.slice(0, 40)}…` : bad}' can't be used as a name here.`)
  const key = (n: string) => (kind === 'form-fields' ? n : n.toLowerCase())
  const twice = names.find((n, i) => names.findIndex((m) => key(m) === key(n)) !== i)
  if (twice) return result(`'${twice}' is there twice.`)
  if (names.length > MAX_NAMES[kind]) return result(`At most ${MAX_NAMES[kind]} names.`)
  return result()
}

interface Line {
  raw: string
  name: string
  source: string
}

function readLines(setting: string): Line[] {
  return setting
    .split(/\r?\n/)
    .filter((l) => l.trim() !== '')
    .map((raw) => {
      const at = raw.indexOf('=')
      return at < 0 ? { raw, name: raw.trim(), source: '' } : { raw, name: raw.slice(0, at).trim(), source: raw.slice(at + 1).trim() }
    })
}

const same = (kind: TargetKind) => (a: string, b: string) => (kind === 'columns' ? a.toLowerCase() === b.toLowerCase() : a === b)

/** The names no line of the setting gives a source yet: only these are sent. */
export function unfilledNames(setting: string, names: string[], kind: TargetKind): string[] {
  const filled = readLines(setting).filter((l) => l.source)
  return names.filter((n) => !filled.some((l) => same(kind)(l.name, n)))
}

const write = (kind: TargetKind, pair: NamePair) => (kind === 'form-fields' ? `${pair.to} = {{${pair.from}}}` : `${pair.to} = ${pair.from}`)

/**
 * The setting with the accepted pairs in it. A line that has a source is kept exactly as it is; a started line without one is filled in.
 * Parameters and form fields: new lines go at the end. Columns: the lines follow the order of `names` (their position is what a reader or
 * Add rows to Excel goes by), and lines for other columns stay after them.
 */
export function applyPairs(setting: string, kind: TargetKind, names: string[], pairs: NamePair[]): string {
  const lines = readLines(setting)
  const eq = same(kind)
  const pairOf = (name: string) => pairs.find((p) => eq(p.to, name))
  if (kind === 'columns') {
    const own = names.flatMap((name) => {
      const existing = lines.find((l) => l.source && eq(l.name, name))
      const pair = pairOf(name)
      return existing ? [existing.raw] : pair ? [write(kind, pair)] : []
    })
    return [...own, ...lines.filter((l) => !names.some((n) => eq(n, l.name))).map((l) => l.raw)].join('\n')
  }
  const kept = lines.map((l) => {
    const pair = l.source ? undefined : pairOf(l.name)
    return pair ? write(kind, pair) : l.raw
  })
  const added = pairs.filter((p) => !lines.some((l) => eq(l.name, p.to))).map((p) => write(kind, p))
  return [...kept, ...added].join('\n')
}

/** The columns already in the setting that the pasted headers don't name: they stay, after the pasted ones. */
export function otherColumns(setting: string, names: string[]): string[] {
  return readLines(setting)
    .map((l) => l.name)
    .filter((n) => !names.some((m) => same('columns')(m, n)))
}
