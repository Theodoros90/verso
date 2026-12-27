import { ImageIcon, QrCode } from 'lucide-react'
import type { CSSProperties, ReactNode } from 'react'

import { useSharedImage } from '@/lib/api/sharedImages'
import { cn } from '@/lib/utils'

import { isMapped, isPageToken, parseText } from '../model/bindings'
import { conditionHolds, describeCondition } from '../model/condition'
import { DEFAULT_ACCENT, DEFAULT_RULE, EMAIL_FONTS, textOn } from '../model/email'
import { DEFAULT_GRID_BORDER_COLOR, isPositioned, type EmailTheme, type Filter, type LayoutElement, type TextStyle } from '../model/layout'
import { formatValue, resolvePath } from '../model/sampleValues'
import type { SchemaField } from '../model/schema'

export interface ViewContext {
  fields: SchemaField[]
  sampleData: unknown
  showSample: boolean
  /** A published version's frozen shared images (key → revision id, ADR 0050); absent for a draft, which shows the current pictures. */
  images?: Record<string, string> | null
  /** Set for an email template (ADR 0079): text without its own size or font follows the theme. */
  email?: EmailTheme
}

const FONTS = { sans: 'var(--font)', serif: 'var(--font-serif-stack)', mono: 'var(--font-mono-stack)' }

export function textStyleCss(style: TextStyle | undefined, email?: EmailTheme): CSSProperties {
  return {
    fontSize: `${style?.fontSizePt ?? (email ? 11 : 10)}pt`,
    fontWeight: style?.bold ? 700 : undefined,
    fontStyle: style?.italic ? 'italic' : undefined,
    textAlign: style?.align ?? 'left',
    color: style?.color ?? undefined,
    fontFamily: email ? EMAIL_FONTS[style?.font ?? email.font ?? 'sans'] : style?.font ? FONTS[style.font] : undefined,
  }
}

/** `{{binding}}` chip (.chip-bind). Red when the data model doesn't have the path. */
export function BindingChip({ label, mapped }: { label: string; mapped: boolean }) {
  return (
    <span
      title={mapped ? undefined : 'Unmapped: not in the data model'}
      className={cn(
        'inline-flex max-w-full items-center rounded-[3px] px-1 align-baseline font-mono text-[0.8em] leading-[1.5] whitespace-nowrap',
        mapped ? 'bg-[#E0EFF4] text-[#075A72]' : 'bg-[#FAE6E4] text-[#BE3D37]',
      )}
    >
      {label}
    </span>
  )
}

function bound(ctx: ViewContext, path: string, filter: Filter | undefined, mapped: boolean, label: string): ReactNode {
  if (ctx.showSample) {
    const value = formatValue(resolvePath(ctx.sampleData, path), filter)
    if (value !== undefined) return value
  }
  return <BindingChip label={label} mapped={mapped} />
}

function lines(text: string): ReactNode[] {
  return text.split('\n').flatMap((line, i) => (i === 0 ? [line] : [<br key={`br${i}`} />, line]))
}

/**
 * Editing view of one element. An element with a "Show when" (ADR 0062) gets a dashed outline and its rule as a tag; with sample
 * data on, one the sample wouldn't show is faded rather than removed, so it can still be selected.
 */
export function ElementView({ element, ctx }: { element: LayoutElement; ctx: ViewContext }) {
  if (!element.showWhen) return <ElementContent element={element} ctx={ctx} />
  const rule = describeCondition(element.showWhen)
  const hidden = ctx.showSample && !conditionHolds(element.showWhen, ctx.sampleData)
  return (
    <div
      data-show-when={hidden ? 'hidden' : 'shown'}
      title={`Shown only when ${rule}${hidden ? ' (left out for the sample data)' : ''}`}
      className={cn('relative h-full outline outline-1 outline-offset-[0.4mm] outline-dashed outline-[#A82E6B]', hidden && 'opacity-40')}
    >
      <ElementContent element={element} ctx={ctx} />
      <span aria-hidden="true" className="pointer-events-none absolute top-0 right-0 max-w-[75%] truncate rounded-bl-[1mm] bg-[#A82E6B] px-[1mm] font-mono text-[6pt] leading-[1.7] text-white">
        if {rule}
      </span>
    </div>
  )
}

/** One element's content. Approximates the server renderer's output (DocumentCss). */
function ElementContent({ element, ctx }: { element: LayoutElement; ctx: ViewContext }) {
  switch (element.type) {
    case 'text': {
      const parts = parseText(element.props.text ?? '')
      return (
        <div className="h-full overflow-hidden leading-[1.35] [overflow-wrap:anywhere]" style={textStyleCss(element.props.style, ctx.email)}>
          {parts.length === 0 && <span className="text-[#9AA5B0] italic">Empty text</span>}
          {parts.map((p, i) => {
            if (p.kind === 'literal') return <span key={i}>{lines(p.text)}</span>
            if (p.kind === 'malformed')
              return (
                <span key={i} className="text-[#BE3D37] underline decoration-wavy">
                  {p.raw}
                </span>
              )
            if (isPositioned(element) && isPageToken(p.path, p.filter))
              return (
                <span key={i} title={p.path === 'page' ? 'The page number (filled in on each page of the PDF)' : 'The number of pages (filled in in the PDF)'} className="rounded-sm bg-[#E3F4F9] px-[0.5mm] text-[#0A6E8A]">
                  {p.path === 'page' ? '1' : 'N'}
                </span>
              )
            const mapped = isMapped(ctx.fields, { path: p.path, where: 'text', expects: 'scalar' })
            return <span key={i}>{bound(ctx, p.path, p.filter, mapped, `{{${p.path}}}`)}</span>
          })}
        </div>
      )
    }
    case 'field': {
      const { binding, filter, label, style } = element.props
      const mapped = !!binding && isMapped(ctx.fields, { path: binding, where: 'binding', expects: 'scalar' })
      return (
        <div className="h-full overflow-hidden leading-[1.35] break-words" style={textStyleCss(style, ctx.email)}>
          {label && <span className="mr-[2mm] text-[var(--paper-mute)]">{label}</span>}
          {binding ? bound(ctx, binding, filter, mapped, `{{${binding}}}`) : <BindingChip label="unmapped field" mapped={false} />}
        </div>
      )
    }
    case 'table':
      return <TableView element={element} ctx={ctx} />
    case 'grid':
      return <GridView element={element} ctx={ctx} />
    case 'divider':
      return (
        <div className="flex h-full min-h-[2px] items-center">
          <div className="w-full" style={{ borderTop: `${element.props.thicknessPt ?? 0.75}pt solid ${element.props.color ?? (ctx.email ? DEFAULT_RULE : '#1A232C')}` }} />
        </div>
      )
    case 'box':
      return (
        <div
          className="h-full w-full"
          style={{
            border: `0.75pt solid ${element.props.borderColor ?? '#C4CDD6'}`,
            background: element.props.fill ?? 'transparent',
            borderRadius: `${element.props.radiusMm ?? 1}mm`,
          }}
        />
      )
    case 'button': {
      const fill = element.props.color ?? ctx.email?.accent ?? DEFAULT_ACCENT
      return (
        <div style={{ textAlign: element.props.align ?? 'left' }}>
          <span
            className="inline-block max-w-full rounded-[4px] px-[22px] py-[12px] text-[15px] leading-[1.3] font-semibold [overflow-wrap:anywhere]"
            style={{ background: fill, color: textOn(fill), fontFamily: EMAIL_FONTS[ctx.email?.font ?? 'sans'] }}
          >
            {boundText(element.props.label ?? '', ctx)}
          </span>
        </div>
      )
    }
    case 'image':
      if (ctx.email)
        return (
          <div style={{ textAlign: element.props.align ?? 'left' }}>
            <div className="inline-block max-w-full align-top" style={{ width: element.props.widthPx }}>
              <ElementContent element={element} ctx={{ ...ctx, email: undefined }} />
            </div>
          </div>
        )
      if (element.props.shared !== undefined) return <SharedImageView element={element} revision={ctx.images?.[element.props.shared]} />
      return element.props.src ? (
        <img
          src={element.props.src}
          alt={element.props.alt ?? ''}
          draggable={false}
          className="block h-full max-h-full w-full"
          style={{ objectFit: element.props.fit ?? 'contain' }}
        />
      ) : (
        <div className="grid h-full min-h-[10mm] w-full place-items-center border border-dashed border-[#C4CDD6] bg-[#F8FAFB] text-[#9AA5B0]">
          <ImageIcon className="size-5" aria-hidden="true" />
        </div>
      )
    case 'barcode': {
      const linear = element.props.format !== 'qr'
      const showText = element.props.showText ?? linear
      const color = element.props.color ?? '#000000'
      return (
        <div className="flex h-full min-h-[8mm] flex-col" title="The real barcode is drawn in the preview and the document">
          <div className="grid min-h-0 flex-1 place-items-center bg-white">
            {linear ? (
              <svg viewBox="0 0 60 10" preserveAspectRatio="none" className="h-full w-full" aria-hidden="true">
                <path fill={color} d={BAR_SKETCH} />
              </svg>
            ) : (
              <QrCode className="size-full max-h-full max-w-full p-[1mm]" style={{ color }} aria-hidden="true" />
            )}
          </div>
          {showText && <div className="flex-none pt-[0.6mm] text-center font-mono text-[7pt] leading-tight">{boundText(element.props.value ?? '', ctx)}</div>}
          {!showText && !element.props.value && <div className="text-center text-[7pt] text-[#9AA5B0]">No value yet</div>}
        </div>
      )
    }
    case 'signature':
      return (
        <div className="flex h-full min-h-[14mm] flex-col justify-end">
          <div className="border-t-[0.75pt] border-[#1A232C]" />
          <div className="pt-[1mm] text-[8pt] text-[var(--paper-mute)]">{element.props.label ?? 'Authorised signatory'}</div>
        </div>
      )
  }
}

/** A made-up bar pattern for the designer canvas: the real encoder runs on the server, so this only shows where a barcode sits and how big it is. */
const BAR_SKETCH = [0, 2, 3, 6, 8, 9, 12, 14, 17, 18, 21, 23, 24, 27, 29, 32, 33, 36, 38, 41, 42, 45, 47, 48, 51, 53, 56, 57]
  .map((x, i) => `M${x} 0h${i % 3 === 0 ? 2 : 1}v10h-${i % 3 === 0 ? 2 : 1}z`)
  .join('')

/** Text with `{{path}}` chips (or sample values), as in a text element. Page tokens are data paths here (body only). */
function boundText(text: string, ctx: ViewContext): ReactNode {
  return parseText(text).map((p, i) => {
    if (p.kind === 'literal') return <span key={i}>{lines(p.text)}</span>
    if (p.kind === 'malformed')
      return (
        <span key={i} className="text-[#BE3D37] underline decoration-wavy">
          {p.raw}
        </span>
      )
    const mapped = isMapped(ctx.fields, { path: p.path, where: 'text', expects: 'scalar' })
    return <span key={i}>{bound(ctx, p.path, p.filter, mapped, `{{${p.path}}}`)}</span>
  })
}

/** A fixed table (ADR 0037). Mirrors DocumentCss `.v-grid`: cell style = table style overridden by the cell's own. */
function GridView({ element, ctx }: { element: Extract<LayoutElement, { type: 'grid' }>; ctx: ViewContext }) {
  const { columns, rows, borders = 'all', borderColor = DEFAULT_GRID_BORDER_COLOR, style } = element.props
  const line = `0.5pt solid ${borderColor}`
  return (
    <table className="w-full table-fixed border-collapse leading-[1.35]">
      <colgroup>
        {columns.map((c, i) => (
          <col key={i} style={{ width: c.widthPct ? `${c.widthPct}%` : undefined }} />
        ))}
      </colgroup>
      <tbody>
        {rows.map((row, r) => (
          <tr key={r}>
            {row.cells.map((cell, c) => (
              <td
                key={c}
                colSpan={cell.span && cell.span > 1 ? cell.span : undefined}
                className="px-[1mm] py-[1.2mm] align-top [overflow-wrap:anywhere]"
                style={{
                  ...textStyleCss({ ...style, ...cell.style }, ctx.email),
                  background: cell.fill,
                  border: borders === 'all' ? line : undefined,
                  borderBottom: borders === 'none' ? undefined : line,
                }}
              >
                {cell.text ? boundText(cell.text, ctx) : ' '}
              </td>
            ))}
          </tr>
        ))}
      </tbody>
    </table>
  )
}

const MAX_SAMPLE_ROWS = 8

/** A shared image (ADR 0050): the frozen picture of a published version, otherwise the current one. */
function SharedImageView({ element, revision }: { element: Extract<LayoutElement, { type: 'image' }>; revision?: string }) {
  const key = element.props.shared || undefined
  const picture = useSharedImage(key, revision)
  if (picture)
    return (
      <img
        src={picture}
        alt={element.props.alt ?? ''}
        data-shared-image={key}
        draggable={false}
        className="block h-full max-h-full w-full"
        style={{ objectFit: element.props.fit ?? 'contain' }}
      />
    )
  return (
    <div className="grid h-full min-h-[10mm] w-full place-items-center border border-dashed border-[#C4CDD6] bg-[#F8FAFB] text-center text-[8pt] text-[#9AA5B0]">
      {picture === null ? (key ? `No shared image '${key}'` : 'Choose a shared image') : <ImageIcon className="size-5" aria-hidden="true" />}
    </div>
  )
}

function TableView({ element, ctx }: { element: Extract<LayoutElement, { type: 'table' }>; ctx: ViewContext }) {
  const { binding, columns, emptyText, style } = element.props
  const arrayMapped = !!binding && isMapped(ctx.fields, { path: binding, where: 'binding', expects: 'array' })
  const rows = ctx.showSample && binding ? resolvePath(ctx.sampleData, binding) : undefined
  const sampleRows = Array.isArray(rows) ? rows : undefined

  const align = (a: string | undefined): CSSProperties => ({ textAlign: (a ?? 'left') as CSSProperties['textAlign'] })
  const colMapped = (b: string) =>
    !!binding && !!b && isMapped(ctx.fields, { path: `${binding}.${b}`, where: 'column', expects: 'scalar', column: { arrayPath: binding, relative: b, index: 0 } })

  return (
    <table className="w-full border-collapse leading-[1.35]" style={textStyleCss(style, ctx.email)}>
      <thead>
        <tr>
          {columns.map((c, i) => (
            <th
              key={i}
              className="border-b-[1pt] border-[#1A232C] px-[1mm] py-[1.2mm] font-semibold"
              style={{ ...align(c.align), width: c.widthPct ? `${c.widthPct}%` : undefined, borderColor: ctx.email ? DEFAULT_RULE : undefined }}
            >
              {c.header}
            </th>
          ))}
        </tr>
      </thead>
      <tbody>
        {sampleRows && sampleRows.length === 0 && (
          <tr>
            <td colSpan={columns.length} className="px-[1mm] py-[1.2mm] text-[var(--paper-mute)]">
              {emptyText ?? ''}
            </td>
          </tr>
        )}
        {sampleRows?.slice(0, MAX_SAMPLE_ROWS).map((row, r) => (
          <tr key={r}>
            {columns.map((c, i) => (
              <td key={i} className="border-b-[0.5pt] border-[var(--paper-line)] px-[1mm] py-[1.2mm] align-top" style={align(c.align)}>
                {formatValue(c.binding ? resolvePath(row, c.binding) : undefined, c.filter) ?? (
                  <BindingChip label={`${binding}[].${c.binding || '?'}`} mapped={colMapped(c.binding)} />
                )}
              </td>
            ))}
          </tr>
        ))}
        {!sampleRows && (
          <tr>
            {columns.map((c, i) => (
              <td key={i} className="border-b-[0.5pt] border-[var(--paper-line)] px-[1mm] py-[1.2mm] align-top" style={align(c.align)}>
                <BindingChip label={`${binding || '?'}[].${c.binding || '?'}`} mapped={arrayMapped && colMapped(c.binding)} />
              </td>
            ))}
          </tr>
        )}
      </tbody>
      {sampleRows && sampleRows.length > MAX_SAMPLE_ROWS && (
        <tfoot>
          <tr>
            <td colSpan={columns.length} className="px-[1mm] pt-[1mm] text-[8pt] text-[var(--paper-mute)]">
              … {sampleRows.length - MAX_SAMPLE_ROWS} more rows
            </td>
          </tr>
        </tfoot>
      )}
    </table>
  )
}
