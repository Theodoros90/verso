import { useEffect, useState } from 'react'

import { usePermissions } from '@/app/AuthGate'
import { Button } from '@/components/ui/button'
import { Field, Input, Select } from '@/components/ui/form'
import { ApiError } from '@/lib/api/client'
import { formatSettingsApi } from '@/lib/api/formatSettings'

import { formatValue, type Formats } from '../templates/model/sampleValues'

type State = { kind: 'loading' } | { kind: 'error'; message: string } | { kind: 'ready' }

const PATTERN_HINT = 'Parts: dd MM MMM MMMM yy yyyy HH hh mm ss tt, separated by / - . : , or a space.'

const EXAMPLES: { label: string; value: unknown; filter: 'date' | 'time' | 'datetime' | 'money' | 'number' }[] = [
  { label: 'Date', value: '2026-11-02', filter: 'date' },
  { label: 'Time', value: '2026-11-02T14:05:00', filter: 'time' },
  { label: 'Date and time', value: '2026-11-02T14:05:00', filter: 'datetime' },
  { label: 'Money', value: 1234.5, filter: 'money' },
  { label: 'Number', value: 18450.25, filter: 'number' },
]

/** Server field errors (camelCase or PascalCase keys) as one message per field, or `form` for anything else. */
function errorsOf(error: unknown): Record<string, string> {
  if (error instanceof ApiError && error.problem.errors) {
    const out: Record<string, string> = {}
    for (const [key, messages] of Object.entries(error.problem.errors)) {
      const field = key.charAt(0).toLowerCase() + key.slice(1)
      if (messages[0]) out[field] = messages[0]
    }
    return out
  }
  return { form: error instanceof Error ? error.message : 'Could not save the formats.' }
}

/**
 * Formats tab of the Configuration drawer (ADR 0049): how dates, times, numbers and money are written by default. A template or
 * workflow keeps the formats in force when it is published, so a change applies only to versions published afterwards.
 * Everyone can read them; only administrators save.
 */
export function FormatsPanel() {
  const canWrite = usePermissions().administer
  const [state, setState] = useState<State>({ kind: 'loading' })
  const [draft, setDraft] = useState<Formats | null>(null)
  const [errors, setErrors] = useState<Record<string, string>>({})
  const [busy, setBusy] = useState(false)
  const [saved, setSaved] = useState(false)

  useEffect(() => {
    const controller = new AbortController()
    formatSettingsApi
      .get(controller.signal)
      .then((s) => {
        setDraft({
          datePattern: s.datePattern,
          timePattern: s.timePattern,
          dateTimePattern: s.dateTimePattern,
          decimalSeparator: s.decimalSeparator,
          thousandsSeparator: s.thousandsSeparator,
          currencySymbol: s.currencySymbol,
          currencyPosition: s.currencyPosition,
          currencySpaced: s.currencySpaced,
        })
        setState({ kind: 'ready' })
      })
      .catch((e: unknown) => {
        if (e instanceof DOMException && e.name === 'AbortError') return
        setState({ kind: 'error', message: e instanceof Error ? e.message : 'Could not load the formats.' })
      })
    return () => controller.abort()
  }, [])

  const set = <K extends keyof Formats>(key: K, value: Formats[K]) => {
    setDraft((d) => (d ? { ...d, [key]: value } : d))
    setSaved(false)
  }

  const save = async (e: React.FormEvent) => {
    e.preventDefault()
    if (!draft) return
    setBusy(true)
    setErrors({})
    try {
      await formatSettingsApi.update(draft)
      setSaved(true)
    } catch (error) {
      setErrors(errorsOf(error))
    } finally {
      setBusy(false)
    }
  }

  if (state.kind === 'loading') return <p className="px-5 py-4 text-ink-3">Loading formats…</p>
  if (state.kind === 'error' || !draft)
    return (
      <p role="alert" className="m-5 rounded-lg border border-err/30 bg-err-soft px-4 py-3 text-err">
        {state.kind === 'error' ? state.message : 'Could not load the formats.'}
      </p>
    )

  const text = (key: 'datePattern' | 'timePattern' | 'dateTimePattern' | 'currencySymbol', label: string, hint?: string, maxLength = 40) => (
    <Field label={label} htmlFor={`fmt-${key}`} error={errors[key]} hint={hint}>
      <Input
        id={`fmt-${key}`}
        value={draft[key]}
        onChange={(e) => set(key, e.target.value)}
        disabled={!canWrite}
        aria-invalid={!!errors[key]}
        maxLength={maxLength}
        spellCheck={false}
      />
    </Field>
  )

  return (
    <form onSubmit={save} noValidate className="flex flex-col gap-5 px-5 py-4">
      <p className="max-w-prose text-[13px] text-ink-2">
        How documents, file names and email text write dates, times, numbers and money by default. A template or workflow keeps the formats in force when it is
        published: a change here applies to versions published after you save. A <code>/</code> in a date used in an Archive folder makes subfolders.
      </p>

      <div className="grid grid-cols-1 gap-4 sm:grid-cols-3">
        {text('datePattern', 'Date', PATTERN_HINT)}
        {text('timePattern', 'Time')}
        {text('dateTimePattern', 'Date and time')}
      </div>

      <div className="grid grid-cols-2 gap-4 sm:grid-cols-4">
        <Field label="Decimal separator" htmlFor="fmt-decimalSeparator" error={errors.decimalSeparator}>
          <Select id="fmt-decimalSeparator" value={draft.decimalSeparator} onChange={(e) => set('decimalSeparator', e.target.value)} disabled={!canWrite}>
            <option value=".">Point (.)</option>
            <option value=",">Comma (,)</option>
          </Select>
        </Field>
        <Field label="Thousands separator" htmlFor="fmt-thousandsSeparator" error={errors.thousandsSeparator}>
          <Select id="fmt-thousandsSeparator" value={draft.thousandsSeparator} onChange={(e) => set('thousandsSeparator', e.target.value)} disabled={!canWrite}>
            <option value=",">Comma (,)</option>
            <option value=".">Point (.)</option>
            <option value=" ">Space</option>
            <option value="'">Apostrophe (')</option>
            <option value="">None</option>
          </Select>
        </Field>
        {text('currencySymbol', 'Currency symbol', undefined, 5)}
        <Field label="Currency symbol position" htmlFor="fmt-currencyPosition" error={errors.currencyPosition}>
          <Select id="fmt-currencyPosition" value={draft.currencyPosition} onChange={(e) => set('currencyPosition', e.target.value)} disabled={!canWrite}>
            <option value="before">Before the amount</option>
            <option value="after">After the amount</option>
          </Select>
        </Field>
      </div>

      <label className="inline-flex cursor-pointer items-center gap-2 text-[13px] text-ink-2">
        <input
          type="checkbox"
          checked={draft.currencySpaced}
          onChange={(e) => set('currencySpaced', e.target.checked)}
          disabled={!canWrite}
          className="size-4 accent-cyan"
        />
        Space between the amount and the symbol
      </label>

      <section className="rounded-lg border border-line bg-surface px-4 py-3">
        <h2 className="mb-2 text-[13px] font-semibold">Examples</h2>
        <ul aria-label="Examples" className="grid grid-cols-[max-content_1fr] gap-x-6 gap-y-1 text-[13px]">
          {EXAMPLES.map((x) => (
            <li key={x.label} className="contents">
              <span className="text-ink-3">{x.label}</span>
              <span className="font-mono">{formatValue(x.value, x.filter, draft)}</span>
            </li>
          ))}
        </ul>
      </section>

      {errors.form && (
        <p role="alert" className="text-[13px] text-err">
          {errors.form}
        </p>
      )}

      {canWrite ? (
        <div className="flex items-center gap-3">
          <Button variant="primary" type="submit" disabled={busy}>
            Save formats
          </Button>
          {saved && (
            <span role="status" className="text-[13px] text-ok">
              Saved. Templates and workflows published from now on use these formats.
            </span>
          )}
        </div>
      ) : (
        <p className="text-[13px] text-ink-3">Only administrators can change the formats.</p>
      )}
    </form>
  )
}
