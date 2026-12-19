import { Plus } from 'lucide-react'
import { useCallback, useEffect, useState } from 'react'

import { usePermissions } from '@/app/AuthGate'
import { StatusPill } from '@/components/StatusPill'
import { Button } from '@/components/ui/button'
import { Dialog } from '@/components/ui/dialog'
import { Field, Input, Select } from '@/components/ui/form'
import { ApiError } from '@/lib/api/client'
import { formatSetsApi } from '@/lib/api/formatSets'
import type { FormatSetDto } from '@/lib/api/generated'

import { formatValue, type Formats } from '../templates/model/sampleValues'

type ListState = { kind: 'loading' } | { kind: 'error'; message: string } | { kind: 'ready'; items: FormatSetDto[] }

const PATTERN_HINT = 'Parts: dd MM MMM MMMM yy yyyy HH hh mm ss tt, separated by / - . : , or a space.'

const EXAMPLES: { label: string; value: unknown; filter: 'date' | 'time' | 'datetime' | 'money' | 'number' }[] = [
  { label: 'Date', value: '2026-11-02', filter: 'date' },
  { label: 'Time', value: '2026-11-02T14:05:00', filter: 'time' },
  { label: 'Date and time', value: '2026-11-02T14:05:00', filter: 'datetime' },
  { label: 'Money', value: 1234.5, filter: 'money' },
  { label: 'Number', value: 18450.25, filter: 'number' },
]

const messageOf = (error: unknown, fallback: string) => (error instanceof ApiError ? (error.problem.detail ?? error.message) : error instanceof Error ? error.message : fallback)

/** A key suggested from the name: "Greek / EUR" → "greek-eur". */
const keyFrom = (name: string) =>
  name
    .toLowerCase()
    .replace(/[^a-z0-9]+/g, '-')
    .replace(/^[^a-z]+|-+$/g, '')
    .slice(0, 48)

const formatsOf = (s: FormatSetDto): Formats => ({
  datePattern: s.datePattern,
  timePattern: s.timePattern,
  dateTimePattern: s.dateTimePattern,
  decimalSeparator: s.decimalSeparator,
  thousandsSeparator: s.thousandsSeparator,
  currencySymbol: s.currencySymbol,
  currencyPosition: s.currencyPosition,
  currencySpaced: s.currencySpaced,
})

const ENGLISH: Formats = {
  datePattern: 'dd MMM yyyy',
  timePattern: 'HH:mm',
  dateTimePattern: 'dd MMM yyyy HH:mm',
  decimalSeparator: '.',
  thousandsSeparator: ',',
  currencySymbol: '€',
  currencyPosition: 'before',
  currencySpaced: false,
}

/** One line summarising a set, for the list: the same example value in the set's own formats. */
const summary = (s: FormatSetDto) => `${formatValue('2026-11-02', 'date', formatsOf(s))} · ${formatValue(1234.5, 'money', formatsOf(s))}`

/**
 * Formats tab of the Configuration drawer (ADR 0049, ADR 0053): named sets of how dates, times, numbers and money are written, one of them the default.
 * A template or workflow names one (or takes the default) and keeps a copy of it when a version is published, so a change applies only to versions
 * published afterwards. Everyone can read them; only administrators change them.
 */
export function FormatsPanel() {
  const canWrite = usePermissions().administer
  const [state, setState] = useState<ListState>({ kind: 'loading' })
  const [editing, setEditing] = useState<FormatSetDto | 'new' | null>(null)
  const [status, setStatus] = useState<string | null>(null)
  const [error, setError] = useState<string | null>(null)
  const [busy, setBusy] = useState(false)

  const load = useCallback(async (signal?: AbortSignal) => {
    try {
      setState({ kind: 'ready', items: await formatSetsApi.list(signal) })
    } catch (e) {
      if (e instanceof DOMException && e.name === 'AbortError') return
      setState({ kind: 'error', message: messageOf(e, 'Could not load the formats.') })
    }
  }, [])

  useEffect(() => {
    const controller = new AbortController()
    void load(controller.signal)
    return () => controller.abort()
  }, [load])

  /** Runs one change, says what happened and reads the list again. */
  const run = async (action: () => Promise<string>, fallback: string) => {
    setBusy(true)
    setError(null)
    setStatus(null)
    try {
      setStatus(await action())
      await load()
    } catch (e) {
      setError(messageOf(e, fallback))
    } finally {
      setBusy(false)
    }
  }

  const makeDefault = (s: FormatSetDto) =>
    run(async () => {
      await formatSetsApi.setDefault(s.key)
      return `${s.name} is the default. Templates and workflows without a choice use it when they are published from now on.`
    }, 'Could not change the default.')

  const setActive = (s: FormatSetDto) =>
    run(async () => {
      await (s.isActive ? formatSetsApi.deactivate(s.key) : formatSetsApi.activate(s.key))
      return s.isActive ? `${s.name} is deactivated: it can't be chosen for new templates or workflows. Those already using it keep it.` : `${s.name} is active.`
    }, 'Could not change the format.')

  return (
    <div className="px-5 py-4">
      <div className="mb-4 flex items-start justify-between gap-3">
        <p className="max-w-prose min-w-0 flex-1 text-[13px] text-ink-2">
          How documents, file names and email text write dates, times, numbers and money. Keep several formats, such as one per country, and choose one for each
          template and workflow; those without a choice use the default. A template or workflow keeps the format in force when it is published: a change here
          applies to versions published after you save. A <code>/</code> in a date used in an Archive folder makes subfolders.
        </p>
        {canWrite && (
          <Button variant="primary" onClick={() => setEditing('new')}>
            <Plus /> New format
          </Button>
        )}
      </div>

      {error && (
        <p role="alert" className="mb-3 rounded-lg border border-err/30 bg-err-soft px-3 py-2 text-[13px] text-err">
          {error}
        </p>
      )}
      {status && (
        <p role="status" className="mb-3 text-[13px] text-ok">
          {status}
        </p>
      )}

      {state.kind === 'loading' && <p className="text-ink-3">Loading formats…</p>}
      {state.kind === 'error' && (
        <p role="alert" className="rounded-lg border border-err/30 bg-err-soft px-4 py-3 text-err">
          {state.message}
        </p>
      )}
      {state.kind === 'ready' && state.items.length === 0 && (
        <section className="rounded-lg border border-dashed border-line-strong bg-surface p-5">
          <h2 className="mb-1 text-[14.5px] font-semibold">No formats yet</h2>
          <p className="text-ink-2">
            Dates, numbers and money are written the English way (02 Nov 2026, €1,234.50).{' '}
            {canWrite ? 'Add a format to write them another way.' : 'An administrator can add formats here.'}
          </p>
        </section>
      )}
      {state.kind === 'ready' && state.items.length > 0 && (
        <ul aria-label="Formats" className="divide-y divide-line overflow-hidden rounded-lg border border-line bg-surface">
          {state.items.map((s) => (
            <li key={s.key} className="px-3.5 py-3">
              <div className="flex flex-wrap items-center gap-2">
                <span className="text-[13.5px] font-medium">{s.name}</span>
                <span className="font-mono text-[12px] text-ink-3">{s.key}</span>
                {s.isDefault && <StatusPill tone="ok">Default</StatusPill>}
                {!s.isActive && <StatusPill tone="neutral">Inactive</StatusPill>}
                {canWrite && (
                  <span className="ml-auto flex gap-1">
                    <Button size="sm" aria-label={`Edit ${s.name}`} onClick={() => setEditing(s)} disabled={busy}>
                      Edit
                    </Button>
                    {!s.isDefault && s.isActive && (
                      <Button size="sm" aria-label={`Make ${s.name} the default`} onClick={() => void makeDefault(s)} disabled={busy}>
                        Make default
                      </Button>
                    )}
                    {!s.isDefault && (
                      <Button size="sm" aria-label={`${s.isActive ? 'Deactivate' : 'Activate'} ${s.name}`} onClick={() => void setActive(s)} disabled={busy}>
                        {s.isActive ? 'Deactivate' : 'Activate'}
                      </Button>
                    )}
                  </span>
                )}
              </div>
              <p className="mt-1 font-mono text-[12px] text-ink-2">{summary(s)}</p>
            </li>
          ))}
        </ul>
      )}
      {!canWrite && <p className="mt-3 text-[13px] text-ink-3">Only administrators can change the formats.</p>}

      {editing && (
        <FormatDialog
          set={editing === 'new' ? null : editing}
          onClose={() => setEditing(null)}
          onSaved={(saved) => {
            setEditing(null)
            setError(null)
            setStatus(`${saved.name} is saved. Templates and workflows published from now on use it.`)
            void load()
          }}
        />
      )}
    </div>
  )
}

function FormatDialog({ set, onClose, onSaved }: { set: FormatSetDto | null; onClose: () => void; onSaved: (saved: FormatSetDto) => void }) {
  const [name, setName] = useState(set?.name ?? '')
  const [key, setKey] = useState(set?.key ?? '')
  const [keyTyped, setKeyTyped] = useState(false)
  const [draft, setDraft] = useState<Formats>(set ? formatsOf(set) : ENGLISH)
  const [errors, setErrors] = useState<Record<string, string>>({})
  const [busy, setBusy] = useState(false)

  const change = <K extends keyof Formats>(field: K, value: Formats[K]) => setDraft((d) => ({ ...d, [field]: value }))

  const submit = async (e: React.FormEvent) => {
    e.preventDefault()
    setBusy(true)
    setErrors({})
    try {
      const body = { key, name, ...draft }
      onSaved(await (set ? formatSetsApi.update(set.key, body) : formatSetsApi.create(body)))
    } catch (error) {
      const fields = error instanceof ApiError ? error.problem.errors : undefined
      if (error instanceof ApiError && error.code === 'format_set.key_taken') setErrors({ key: 'Another format already has this key.' })
      else if (fields)
        setErrors(Object.fromEntries(Object.entries(fields).map(([field, messages]) => [field.charAt(0).toLowerCase() + field.slice(1), messages[0] ?? 'Not valid.'])))
      else setErrors({ form: messageOf(error, 'Could not save the format.') })
      setBusy(false)
    }
  }

  const text = (field: 'datePattern' | 'timePattern' | 'dateTimePattern' | 'currencySymbol', label: string, hint?: string, maxLength = 40) => (
    <Field label={label} htmlFor={`fmt-${field}`} error={errors[field]} hint={hint}>
      <Input
        id={`fmt-${field}`}
        value={draft[field]}
        onChange={(e) => change(field, e.target.value)}
        aria-invalid={!!errors[field]}
        maxLength={maxLength}
        spellCheck={false}
      />
    </Field>
  )

  return (
    <Dialog
      open
      onOpenChange={(open) => !open && onClose()}
      title={set ? `Edit ${set.name}` : 'New format'}
      className="max-w-2xl"
      footer={
        <>
          <Button onClick={onClose}>Cancel</Button>
          <Button variant="primary" type="submit" form="format-set" disabled={busy}>
            Save format
          </Button>
        </>
      }
    >
      <form id="format-set" onSubmit={submit} className="flex flex-col gap-4" noValidate>
        <div className="grid gap-3.5 sm:grid-cols-2">
          <Field label="Name" htmlFor="fmt-name" error={errors.name}>
            <Input
              id="fmt-name"
              value={name}
              maxLength={100}
              autoFocus
              placeholder="Greek / EUR"
              aria-invalid={!!errors.name}
              onChange={(e) => {
                setName(e.target.value)
                if (!set && !keyTyped) setKey(keyFrom(e.target.value))
              }}
            />
          </Field>
          <Field label="Key" htmlFor="fmt-key" error={errors.key} hint={set ? "A key can't be changed." : 'Templates and workflows refer to the format by this key. It can’t be changed later.'}>
            <Input
              id="fmt-key"
              value={key}
              maxLength={48}
              disabled={!!set}
              spellCheck={false}
              className="font-mono text-[12.5px]"
              aria-invalid={!!errors.key}
              onChange={(e) => {
                setKey(e.target.value)
                setKeyTyped(true)
              }}
            />
          </Field>
        </div>

        <div className="grid grid-cols-1 gap-4 sm:grid-cols-3">
          {text('datePattern', 'Date', PATTERN_HINT)}
          {text('timePattern', 'Time')}
          {text('dateTimePattern', 'Date and time')}
        </div>

        <div className="grid grid-cols-2 gap-4 sm:grid-cols-4">
          <Field label="Decimal separator" htmlFor="fmt-decimalSeparator" error={errors.decimalSeparator}>
            <Select id="fmt-decimalSeparator" value={draft.decimalSeparator} onChange={(e) => change('decimalSeparator', e.target.value)}>
              <option value=".">Point (.)</option>
              <option value=",">Comma (,)</option>
            </Select>
          </Field>
          <Field label="Thousands separator" htmlFor="fmt-thousandsSeparator" error={errors.thousandsSeparator}>
            <Select id="fmt-thousandsSeparator" value={draft.thousandsSeparator} onChange={(e) => change('thousandsSeparator', e.target.value)}>
              <option value=",">Comma (,)</option>
              <option value=".">Point (.)</option>
              <option value=" ">Space</option>
              <option value="'">Apostrophe (')</option>
              <option value="">None</option>
            </Select>
          </Field>
          {text('currencySymbol', 'Currency symbol', undefined, 5)}
          <Field label="Currency symbol position" htmlFor="fmt-currencyPosition" error={errors.currencyPosition}>
            <Select id="fmt-currencyPosition" value={draft.currencyPosition} onChange={(e) => change('currencyPosition', e.target.value)}>
              <option value="before">Before the amount</option>
              <option value="after">After the amount</option>
            </Select>
          </Field>
        </div>

        <label className="inline-flex cursor-pointer items-center gap-2 text-[13px] text-ink-2">
          <input type="checkbox" checked={draft.currencySpaced} onChange={(e) => change('currencySpaced', e.target.checked)} className="size-4 accent-cyan" />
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
      </form>
    </Dialog>
  )
}
