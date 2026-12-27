/**
 * Email templates (ADR 0079) in the designer. An email's blocks are kept as the body of an ordinary `Layout`, with its subject and theme
 * beside them in `layout.email`, so adding, moving, undo, Show when and the properties panel are shared with document templates.
 * Mirrors LayoutParser.Email.cs and EmailLink.cs on the server, which stay the source of truth.
 */
import { parseText, type UsedBinding } from './bindings'
import { LAYOUT_SCHEMA_VERSION, type EmailSettings, type EmailTheme, type FlowBlock, type FontFamily, type Layout } from './layout'

export const EMAIL_SCHEMA_VERSION = 1
export const MAX_EMAIL_BLOCKS = 100
export const MAX_EMAIL_LINE_CHARS = 200
export const MAX_EMAIL_LINK_CHARS = 500
export const MAX_BUTTON_LABEL_CHARS = 80
export const MIN_EMAIL_IMAGE_PX = 16
export const MAX_EMAIL_IMAGE_PX = 536
/** Width of the message column in CSS pixels. */
export const EMAIL_WIDTH_PX = 600

export const DEFAULT_ACCENT = '#1A3442'
export const DEFAULT_BACKGROUND = '#F2F4F6'
/** The server's colours for text and lines without their own (EmailTemplateRenderer). */
export const DEFAULT_TEXT = '#2B3742'
export const DEFAULT_RULE = '#DDE2E7'

/** The fonts the server writes into the message (mail programs have only the reader's own fonts). */
export const EMAIL_FONTS: Record<FontFamily, string> = {
  sans: "'Segoe UI', Helvetica, Arial, sans-serif",
  serif: "Georgia, 'Times New Roman', serif",
  mono: "Consolas, 'Courier New', monospace",
}

export function isEmailLayout(value: unknown): value is { emailSchemaVersion: number; blocks?: FlowBlock[] } & EmailSettings {
  return !!value && typeof value === 'object' && !Array.isArray(value) && 'emailSchemaVersion' in value
}

/** The API's email layout as the designer edits it. */
export function fromEmailLayout(value: { emailSchemaVersion: number; blocks?: FlowBlock[] } & EmailSettings): Layout {
  const { emailSchemaVersion: _version, blocks, ...email } = value
  return { layoutSchemaVersion: LAYOUT_SCHEMA_VERSION, email, body: { blocks: blocks ?? [] } }
}

/** The layout as the API stores it: a page layout unchanged, an email in its own form. */
export function toApiLayout(layout: Layout): unknown {
  if (!layout.email) return layout
  return { emailSchemaVersion: EMAIL_SCHEMA_VERSION, ...layout.email, blocks: layout.body?.blocks ?? [] }
}

export function withEmail(layout: Layout, patch: Partial<EmailSettings>): Layout {
  return layout.email ? { ...layout, email: { ...layout.email, ...patch } } : layout
}

/** Sets theme values; `undefined` removes one, which brings back its default. */
export function withTheme(layout: Layout, patch: Partial<EmailTheme>): Layout {
  if (!layout.email) return layout
  const theme = Object.fromEntries(Object.entries({ ...layout.email.theme, ...patch }).filter(([, v]) => v !== undefined)) as EmailTheme
  return withEmail(layout, { theme })
}

/** The data fields in the subject and the preview text. */
export function emailBindings(email: EmailSettings): (UsedBinding & { field: 'subject' | 'previewText' })[] {
  return (['subject', 'previewText'] as const).flatMap((field) =>
    parseText(email[field] ?? '').flatMap((p) =>
      p.kind === 'token' ? [{ field, path: p.path, where: field === 'subject' ? 'subject' : 'preview text', expects: 'scalar' as const }] : [],
    ),
  )
}

const LINK_RULE = 'Use a full http, https or mailto address, or one field such as {{payment.url}} alone.'
/** A typed address up to the end of its server name: nothing before the first field may leave the server open. */
const FIXED_START = /^(https?:\/\/[^/?#{}\s@\\]+[/?#]|mailto:)/i

/** What is wrong with a button or image link as typed, or undefined. */
export function linkProblem(link: string): string | undefined {
  if (link.length > MAX_EMAIL_LINK_CHARS) return `Link: at most ${MAX_EMAIL_LINK_CHARS} characters.`
  const parts = parseText(link)
  const bad = parts.find((p) => p.kind === 'malformed')
  if (bad) return `${bad.kind === 'malformed' ? bad.raw : ''} isn't a valid field reference.`
  if (parts.length === 1 && parts[0]!.kind === 'token') return undefined
  if (parts.some((p) => p.kind === 'literal' && /\s/.test(p.text))) return "A link can't contain spaces or line breaks."
  if (!parts.some((p) => p.kind === 'token')) return isAddress(link) ? undefined : LINK_RULE
  const first = parts[0]!
  return first.kind === 'literal' && FIXED_START.test(first.text)
    ? undefined
    : "Fields can't be part of the server name: type the address up to the first '/', such as https://pay.example.com/{{invoice.number}}, or use one field alone."
}

function isAddress(link: string): boolean {
  if (!/^(https?:\/\/|mailto:)/i.test(link)) return false
  try {
    new URL(link)
    return true
  } catch {
    return false
  }
}

/** White or dark text, whichever is readable on the colour (as the server's renderer decides it). */
export function textOn(color: string): string {
  const rgb = Number.parseInt(color.slice(1), 16)
  if (Number.isNaN(rgb)) return '#FFFFFF'
  return (((rgb >> 16) & 255) * 299 + ((rgb >> 8) & 255) * 587 + (rgb & 255) * 114) / 1000 > 150 ? '#1A2630' : '#FFFFFF'
}
