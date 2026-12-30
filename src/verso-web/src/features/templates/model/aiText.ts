/**
 * Write with AI (ADR 0093): checks a suggested text while the author edits it, and turns the accepted text into elements.
 * The model can't be forced to write a field correctly inside a sentence, so what it wrote is checked here. Verso can't tell whether a text is true or suitable.
 */
import { parseText } from './bindings'
import { MAX_EMAIL_BLOCKS, withEmail } from './email'
import { MAX_ELEMENTS, MAX_TEXT_CHARS, type Layout, type PageSettings } from './layout'
import { addElement, allElements, regionItems, updatePlacement, updateProps, updateStyle } from './ops'

export interface TextPiece {
  kind: 'heading' | 'paragraph'
  text: string
}

/** `block`: must be fixed before the text can be inserted. `check`: the author looks at it and decides. */
export type Tone = 'plain' | 'field' | 'block' | 'check'

export interface Segment {
  text: string
  tone: Tone
  /** What is wrong, for `block` and `check`. */
  message?: string
}

const EMAIL = /[^\s@<>()[\]]+@[^\s@<>()[\]]+\.[\p{L}\d-]+/u
const URL = /(?:https?:\/\/|www\.)[^\s<>]+|(?<![\p{L}\d.@-])(?:[a-z\d-]+\.)+(?:com|org|net|eu|cy|gr|uk|bank|info|io)(?![\p{L}\d-])(?:\/[^\s<>]*)?/iu
/** Digits with what belongs to them: dates, times, phone numbers, amounts and percentages. */
const NUMBER = /[+€$£]?\d(?:[\d.,/:-]|[ \u00a0](?=\d))*(?:\s?[%€$£])?/u
/** "one" and "ένα" are left out: they are mostly not numbers in a sentence. */
const NUMBER_WORD = new RegExp(
  `(?<![\\p{L}\\d])(?:${[
    'two|three|four|five|six|seven|eight|nine|ten|eleven|twelve|fourteen|fifteen|twenty|twenty-one|thirty|forty|forty-five|fifty|sixty|ninety|hundred|thousand|million',
    'δύο|δυο|τρεις|τρία|τριών|τέσσερις|τέσσερα|τεσσάρων|πέντε|έξι|επτά|εφτά|οκτώ|οχτώ|εννέα|εννιά|δέκα|έντεκα|δώδεκα|δεκατέσσερις|δεκατεσσάρων|δεκαπέντε|είκοσι|τριάντα|σαράντα|πενήντα|εξήντα|ενενήντα|εκατό|χίλια',
  ].join('|')})(?![\\p{L}\\d])`,
  'iu',
)

interface Rule {
  pattern: RegExp
  tone: 'block' | 'check'
  message: string
  /** Not reported when the author typed the same thing in the description. */
  known?: 'words' | 'number'
}

/** In order of precedence: a stretch of text is reported once, by the first rule that matches it. */
const RULES: Rule[] = [
  { pattern: /\{+[^{}\n]*\}+|[{}]+/u, tone: 'block', message: 'A broken field. Write a field as {{customer.name}}, or remove it.' },
  { pattern: /\[[^\]\n]*\](?:\([^)\n]*\))?|_{3,}|(?<![\p{L}\d])[XΧ]{3,}(?![\p{L}\d])/u, tone: 'block', message: 'A placeholder. Write the real text, or remove it.' },
  { pattern: /<\/?[\p{L}!][^>\n]*>/u, tone: 'check', message: 'This would be printed as typed: the text can’t hold HTML.' },
  { pattern: EMAIL, tone: 'check', message: 'You didn’t type this address. AI may have made it up.', known: 'words' },
  { pattern: URL, tone: 'check', message: 'You didn’t type this address. AI may have made it up.', known: 'words' },
  { pattern: /\*\*|__|`+|^#{1,6}(?= )/mu, tone: 'check', message: 'This would be printed as typed: the text can’t hold Markdown.' },
  { pattern: NUMBER, tone: 'check', message: 'You didn’t type this number or date. AI may have made it up.', known: 'number' },
  { pattern: NUMBER_WORD, tone: 'check', message: 'You didn’t type this number. AI may have made it up.', known: 'words' },
]

const all = (pattern: RegExp) => new RegExp(pattern.source, `${pattern.flags}g`)
/** A sentence's full stop or comma right after a number isn't part of it. */
const trimNumber = (value: string) => value.replace(/[.,/:-]+$/u, '')
const plainNumber = (value: string) => trimNumber(value).replace(/[\s\u00a0]/gu, '')
const escape = (value: string) => value.replace(/[.*+?^${}()|[\]\\]/g, '\\$&')

/** Splits a text into stretches, each marked as a field, a problem, or plain. `fields`: the paths the author ticked; `description`: what the author typed. */
export function markText(text: string, fields: readonly string[], description: string): Segment[] {
  const typedNumbers = new Set(Array.from(description.matchAll(all(NUMBER)), (m) => plainNumber(m[0])))
  const typed = (rule: Rule, value: string) =>
    rule.known === 'number'
      ? typedNumbers.has(plainNumber(value))
      : rule.known === 'words' && new RegExp(`(?<![\\p{L}\\d])${escape(value)}(?![\\p{L}\\d])`, 'iu').test(description)

  return parseText(text).flatMap((part): Segment[] => {
    if (part.kind === 'token')
      return fields.includes(part.path)
        ? [{ text: part.raw, tone: 'field' }]
        : [{ text: part.raw, tone: 'block', message: `You didn’t tick the field ${part.path}. Remove it, or go back and tick it.` }]
    if (part.kind === 'malformed') return [{ text: part.raw, tone: 'block', message: 'Not a valid field or format. Fix it, or remove it.' }]
    return markLiteral(part.text, typed)
  })
}

function markLiteral(text: string, typed: (rule: Rule, value: string) => boolean): Segment[] {
  const found: { start: number; end: number; rule: Rule; typed: boolean }[] = []
  for (const rule of RULES) {
    for (const m of text.matchAll(all(rule.pattern))) {
      const value = rule.pattern === NUMBER ? trimNumber(m[0]) : rule.pattern === URL ? m[0].replace(/[.,;:!?)]+$/u, '') : m[0]
      const start = m.index
      const end = start + value.length
      if (value && !found.some((f) => start < f.end && end > f.start)) found.push({ start, end, rule, typed: typed(rule, value) })
    }
  }
  const segments: Segment[] = []
  let last = 0
  for (const f of found.filter((x) => !x.typed).sort((a, b) => a.start - b.start)) {
    if (f.start > last) segments.push({ text: text.slice(last, f.start), tone: 'plain' })
    segments.push({ text: text.slice(f.start, f.end), tone: f.rule.tone, message: f.rule.message })
    last = f.end
  }
  if (last < text.length) segments.push({ text: text.slice(last), tone: 'plain' })
  return segments
}

/** The fields a text uses, among the ticked ones. */
export function usedFields(texts: readonly string[]): Set<string> {
  return new Set(texts.flatMap((t) => parseText(t).flatMap((p) => (p.kind === 'token' ? [p.path] : []))))
}

/** Why the text can't be inserted because of its size, or undefined. */
export function sizeProblem(layout: Layout, pieces: readonly TextPiece[]): string | undefined {
  const max = layout.email ? MAX_EMAIL_BLOCKS : MAX_ELEMENTS
  if (allElements(layout).length + pieces.length > max) return `The template would have more than ${max} ${layout.email ? 'blocks' : 'elements'}.`
  return pieces.some((p) => p.text.length > MAX_TEXT_CHARS) ? `A part can have at most ${MAX_TEXT_CHARS.toLocaleString('en-GB')} characters.` : undefined
}

/** Adds the text as ordinary text elements in the body, one after the other from `index` (default: the end), and returns the first one's id. */
export function insertText(
  layout: Layout,
  page: PageSettings,
  pieces: readonly TextPiece[],
  options: { index?: number; subject?: string; previewText?: string } = {},
): { layout: Layout; id?: string } {
  let next = layout
  let first: string | undefined
  let index = options.index ?? regionItems(layout, 'body').length
  for (const piece of pieces) {
    const added = addElement(next, page, 'body', 'text', { index })
    next = updateProps(added.layout, added.id, { text: piece.text })
    if (piece.kind === 'heading') next = updateStyle(next, added.id, { bold: true })
    // Emails get this space from addElement; a document's paragraphs would otherwise touch.
    if (!next.email && index > 0) next = updatePlacement(next, added.id, { spaceBeforeMm: 4 })
    first ??= added.id
    index++
  }
  const email = { ...(options.subject === undefined ? {} : { subject: options.subject }), ...(options.previewText === undefined ? {} : { previewText: options.previewText }) }
  return { layout: Object.keys(email).length > 0 ? withEmail(next, email) : next, id: first }
}
