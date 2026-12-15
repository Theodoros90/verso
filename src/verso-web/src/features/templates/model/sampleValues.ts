/**
 * Resolves sample values for the canvas's "Sample data" view. This is an approximation for editing;
 * the HTML preview from the server renderer is the faithful output (plan D2).
 */
import type { Filter } from './layout'

export function resolvePath(data: unknown, path: string): unknown {
  let current: unknown = data
  for (const part of path.split('.')) {
    if (current === null || typeof current !== 'object' || Array.isArray(current)) return undefined
    current = (current as Record<string, unknown>)[part]
  }
  return current ?? undefined
}

/** How dates, times, numbers and money are written (the server's FormatOptions, ADR 0049). */
export interface Formats {
  datePattern: string
  timePattern: string
  dateTimePattern: string
  decimalSeparator: string
  thousandsSeparator: string
  currencySymbol: string
  currencyPosition: string
  currencySpaced: boolean
}

/** Verso's output before format settings existed (English, EUR), and the server's defaults. */
export const DEFAULT_FORMATS: Formats = {
  datePattern: 'dd MMM yyyy',
  timePattern: 'HH:mm',
  dateTimePattern: 'dd MMM yyyy HH:mm',
  decimalSeparator: '.',
  thousandsSeparator: ',',
  currencySymbol: '€',
  currencyPosition: 'before',
  currencySpaced: false,
}

const MONTHS = ['January', 'February', 'March', 'April', 'May', 'June', 'July', 'August', 'September', 'October', 'November', 'December']

interface Moment {
  y: number
  mo: number
  d: number
  h: number
  mi: number
  s: number
}

const pad = (n: number) => String(n).padStart(2, '0')

/** Writes a moment with the server's pattern tokens (dd MM MMM MMMM yy yyyy HH hh mm ss tt); anything else is copied as is. */
function applyPattern(pattern: string, m: Moment): string {
  return pattern.replace(/d+|M+|y+|H+|h+|m+|s+|t+/g, (token) => {
    switch (token) {
      case 'dd':
        return pad(m.d)
      case 'MM':
        return pad(m.mo)
      case 'MMM':
        return MONTHS[m.mo - 1]!.slice(0, 3)
      case 'MMMM':
        return MONTHS[m.mo - 1]!
      case 'yyyy':
        return String(m.y).padStart(4, '0')
      case 'yy':
        return pad(m.y % 100)
      case 'HH':
        return pad(m.h)
      case 'hh':
        return pad(m.h % 12 || 12)
      case 'mm':
        return pad(m.mi)
      case 'ss':
        return pad(m.s)
      case 'tt':
        return m.h < 12 ? 'AM' : 'PM'
      default:
        return token
    }
  })
}

/** Date and clock as written in the text (never shifted to another time zone), like the server's filters. */
function parseMoment(raw: string, need: 'date' | 'time' | 'datetime'): Moment | undefined {
  const date = /^(\d{4})-(\d{2})-(\d{2})/.exec(raw)
  const clockAfter = /^T(\d{2}):(\d{2})(?::(\d{2}))?/.exec(raw.slice(10))
  const bareClock = /^(\d{2}):(\d{2})(?::(\d{2}))?$/.exec(raw)
  // A bare time of day has no date, so it suits 'time' only (as on the server).
  const clock = date ? clockAfter : need === 'time' ? bareClock : null
  if (need === 'date') return date ? { y: +date[1]!, mo: +date[2]!, d: +date[3]!, h: 0, mi: 0, s: 0 } : undefined
  if (!clock && !(need === 'datetime' && date && raw.length === 10)) return undefined
  return {
    y: date ? +date[1]! : 1,
    mo: date ? +date[2]! : 1,
    d: date ? +date[3]! : 1,
    h: clock ? +clock[1]! : 0,
    mi: clock ? +clock[2]! : 0,
    s: clock?.[3] ? +clock[3] : 0,
  }
}

/** Swaps the en-US separators of `text` for the chosen ones. */
const separators = (text: string, f: Formats) => text.replace(/[,.]/g, (c) => (c === ',' ? f.thousandsSeparator : f.decimalSeparator))

/** Formats a scalar like the server's filters. Returns undefined when there is no usable value. */
export function formatValue(value: unknown, filter?: Filter, formats: Formats = DEFAULT_FORMATS): string | undefined {
  if (value === undefined || value === null || typeof value === 'object') return undefined
  const raw = String(value)
  switch (filter) {
    case 'money': {
      const n = Number(value)
      if (!Number.isFinite(n)) return raw
      const abs = separators(Math.abs(n).toLocaleString('en-US', { minimumFractionDigits: 2, maximumFractionDigits: 2 }), formats)
      const space = formats.currencySpaced ? ' ' : ''
      const text = formats.currencyPosition === 'after' ? `${abs}${space}${formats.currencySymbol}` : `${formats.currencySymbol}${space}${abs}`
      return `${n < 0 ? '-' : ''}${text}`
    }
    case 'number': {
      const n = Number(value)
      return Number.isFinite(n) ? separators(n.toLocaleString('en-US', { maximumFractionDigits: 10 }), formats) : raw
    }
    case 'date':
    case 'year':
    case 'month':
    case 'day': {
      const m = parseMoment(raw, 'date')
      if (!m) return raw
      if (filter === 'year') return String(m.y)
      if (filter === 'month') return pad(m.mo)
      if (filter === 'day') return pad(m.d)
      return applyPattern(formats.datePattern, m)
    }
    case 'time': {
      const m = parseMoment(raw, 'time')
      return m ? applyPattern(formats.timePattern, m) : raw
    }
    case 'datetime': {
      const m = parseMoment(raw, 'datetime')
      return m ? applyPattern(formats.dateTimePattern, m) : raw
    }
    case 'upper':
      return raw.toUpperCase()
    case 'lower':
      return raw.toLowerCase()
    default:
      return raw
  }
}
