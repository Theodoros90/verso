import { Check, FileText, X } from 'lucide-react'
import { useEffect, useState } from 'react'

import { Button } from '@/components/ui/button'
import { Dialog } from '@/components/ui/dialog'
import { requestBlob } from '@/lib/api/client'
import { executionsApi } from '@/lib/api/executions'
import type { ExecutionStepDto } from '@/lib/api/generated'
import { cn } from '@/lib/utils'

import { FindingList, findingsByField, type DataFinding } from './findings'
import { formatDateTime } from './format'

type Value = string | number | boolean | null
/** A row of a list (ADR 0067): plain values by column name. */
type Row = Record<string, Value>
type Shown = Value | Row[]

interface ReviewResult {
  reviewer?: string
  dueAt?: string | null
  field?: string
  instructions?: string
  document?: boolean
  values?: Record<string, Shown>
  /** Values only the model read, from a picture of the page (ADR 0090): field names, and list cells as cellKey names them. */
  fromPicture?: string[]
  /** What Check data with AI found before this review (ADR 0091). */
  findings?: DataFinding[]
  original?: Record<string, Shown>
  changed?: string[]
  decision?: string
  decidedByName?: string
  decidedAt?: string
  comment?: string
}

const REVIEWER_LABELS: Record<string, string> = {
  operator: 'operators',
  'workflow-author': 'workflow authors',
  'template-author': 'template authors',
  auditor: 'auditors',
}

/** A value as typed in its box: numbers stay numbers, an empty box is null, yes / no stays a boolean. */
function parseValue(original: Value, text: string): { value?: Value; error?: string } {
  const trimmed = text.trim()
  if (trimmed === '') return { value: null }
  if (typeof original === 'number') {
    return /^[+-]?\d+(\.\d+)?$/.test(trimmed) ? { value: Number(trimmed) } : { error: 'A number, such as 1250.50' }
  }
  return { value: trimmed }
}

function show(value: Value | undefined): string {
  if (value === null || value === undefined) return ''
  return String(value)
}

/** The key of one cell of a list in the panel's state and errors: lines[1].amount (rows from 0, as the API names them). */
const cellKey = (list: string, row: number, column: string) => `${list}[${row}].${column}`

/** A list's columns, in the order they first appear. */
function columnsOf(rows: Row[]): string[] {
  const columns: string[] = []
  for (const row of rows) for (const c of Object.keys(row)) if (!columns.includes(c)) columns.push(c)
  return columns
}

/** What a cell shown empty should be typed as: the first filled-in value of its column (so an empty amount is still a number). */
function columnSample(rows: Row[], column: string): Value {
  for (const row of rows) {
    const v = row[column]
    if (v !== null && v !== undefined) return v
  }
  return null
}

/** Every editable box of the review: plain values by field name, list cells by cellKey. */
function initialBoxes(shown: Record<string, Shown>): { texts: Record<string, string>; flags: Record<string, boolean> } {
  const texts: Record<string, string> = {}
  const flags: Record<string, boolean> = {}
  const put = (key: string, v: Value) => {
    if (typeof v === 'boolean') flags[key] = v
    else texts[key] = show(v)
  }
  for (const [key, v] of Object.entries(shown)) {
    if (Array.isArray(v)) v.forEach((row, i) => Object.entries(row).forEach(([c, cell]) => put(cellKey(key, i, c), cell)))
    else put(key, v)
  }
  return { texts, flags }
}

/**
 * Human review (ADR 0029): while the run waits, the values to check (editable), the reviewer's instructions, the run's document in a dialog, and Approve /
 * Decline; once decided, who decided, and which fields were changed from what the earlier step found.
 */
export function ReviewPanel({ step: s, executionId, onChanged }: { step: ExecutionStepDto; executionId: string; onChanged: () => void }) {
  const result = (s.result ?? {}) as ReviewResult
  const shown = result.values ?? {}
  const [texts, setTexts] = useState<Record<string, string>>(() => initialBoxes(shown).texts)
  const [flags, setFlags] = useState<Record<string, boolean>>(() => initialBoxes(shown).flags)
  const [comment, setComment] = useState('')
  const [busy, setBusy] = useState(false)
  const [error, setError] = useState<string | null>(null)
  const [docOpen, setDocOpen] = useState(false)

  if (s.status !== 'Waiting') {
    if (!result.decision) return null
    const changed = result.changed ?? []
    return (
      <div className="mt-1.5 rounded-md bg-surface-2 px-2.5 py-1.5 text-xs text-ink-2" data-testid="review-decided">
        <p className="m-0">
          {result.decision === 'approved' ? 'Approved' : 'Declined'} by {result.decidedByName}
          {result.decidedAt && <> on {formatDateTime(result.decidedAt)}</>}
          {result.comment && <>: “{result.comment}”</>}
        </p>
        {result.decision === 'approved' && (
          <p className="m-0 mt-0.5">
            {changed.length === 0 ? 'No value was changed.' : <>Corrected: {changed.map((c) => <span key={c} className="font-mono text-ink">{c} </span>)}</>}
          </p>
        )}
      </div>
    )
  }

  const fromPicture = new Set(result.fromPicture ?? [])
  const marks = findingsByField(result.findings ?? [], result.field ?? '')
  const errors: Record<string, string> = {}
  const values: Record<string, Value | Row[]> = {}
  // One box's value: a check box keeps yes / no; a text box is parsed as the type of `sample` (the value shown, or for an empty list cell its column's).
  const read = (key: string, original: Value, sample: Value): Value => {
    if (typeof original === 'boolean') return flags[key] ?? original
    const parsed = parseValue(sample, texts[key] ?? '')
    if (parsed.error) errors[key] = parsed.error
    return parsed.value ?? null
  }
  for (const [key, original] of Object.entries(shown)) {
    if (Array.isArray(original)) {
      // A list (ADR 0067): the same rows, each with the cells it was shown with.
      values[key] = original.map((row, i) =>
        Object.fromEntries(Object.entries(row).map(([c, cell]) => [c, read(cellKey(key, i, c), cell, cell ?? columnSample(original, c))])),
      )
      continue
    }
    values[key] = read(key, original, original)
  }

  const overdue = result.dueAt != null && new Date(result.dueAt).getTime() < Date.now()
  const decide = async (decision: 'approved' | 'declined') => {
    setBusy(true)
    setError(null)
    try {
      await executionsApi.review(executionId, s.nodeId, decision, values, comment, s.iteration)
      onChanged()
    } catch (e) {
      setError(e instanceof Error ? e.message : 'Could not save the review.')
    } finally {
      setBusy(false)
    }
  }

  return (
    <div className="mt-2 rounded-md border border-warn/30 bg-warn-soft px-3 py-2.5 text-xs text-ink" data-testid="review-panel">
      <p className="m-0">
        Waiting for {REVIEWER_LABELS[result.reviewer ?? ''] ?? 'a reviewer'} (or an administrator) to check the values in{' '}
        <span className="font-mono">{result.field}</span>.
        {result.dueAt && (
          <span className={cn('ml-1', overdue && 'font-semibold text-warn')}>
            {overdue ? 'Overdue since' : 'Due by'} {formatDateTime(result.dueAt)}.
          </span>
        )}
      </p>
      {result.instructions && <p className="m-0 mt-1 text-ink-2">{result.instructions}</p>}
      {result.document && (
        <Button className="mt-2" onClick={() => setDocOpen(true)}>
          <FileText /> Open the document
        </Button>
      )}
      {(result.findings?.length ?? 0) > 0 && (
        <div className="mt-2">
          <p className="m-0 font-medium">Problems found in the data:</p>
          <FindingList label="Problems found in the data" findings={result.findings!} />
          <p className="m-0 mt-1 text-ink-2">Only the values of <span className="font-mono">{result.field}</span> can be corrected here. Decline if the record can&rsquo;t go on.</p>
        </div>
      )}
      {fromPicture.size > 0 && (
        <p className="m-0 mt-2 font-medium text-warn">
          The model read the values marked “from picture” from the page itself, such as handwriting. It can be wrong in a way that looks right: compare each one with the document.
        </p>
      )}
      <div className="mt-2 grid grid-cols-[auto_minmax(0,1fr)] items-center gap-x-3 gap-y-1.5">
        {Object.entries(shown).map(([key, original]) =>
          Array.isArray(original) ? (
            <div key={key} className="col-span-2">
              <span className="font-mono text-ink-2" aria-hidden="true">
                {key}
              </span>
              {marks.has(key) && <FindingMark id={`review-finding-${key}`} text={marks.get(key)!} />}
              <ReviewRows
                marks={marks}
                list={key}
                rows={original}
                texts={texts}
                flags={flags}
                errors={errors}
                fromPicture={fromPicture}
                onText={(k, v) => setTexts((t) => ({ ...t, [k]: v }))}
                onFlag={(k, v) => setFlags((f) => ({ ...f, [k]: v }))}
              />
            </div>
          ) : (
          <div key={key} className="contents">
            <span className="font-mono text-ink-2" aria-hidden="true">
              {key}
            </span>
            {typeof original === 'boolean' ? (
              <span>
                <input type="checkbox" aria-describedby={marks.has(key) ? `review-finding-${key}` : undefined} aria-label={key} checked={flags[key] ?? original} onChange={(ev) => setFlags((f) => ({ ...f, [key]: ev.target.checked }))} className="size-4 justify-self-start" />
                {marks.has(key) && <FindingMark id={`review-finding-${key}`} text={marks.get(key)!} />}
              </span>
            ) : (
              <span>
                {typeof original === 'string' && (original.length > 60 || original.includes('\n')) ? (
                  // A long text (such as a Draft text step's draft, ADR 0030) gets a box tall enough to read and edit it.
                  <textarea
                    aria-label={key}
                    aria-describedby={[fromPicture.has(key) && `review-picture-${key}`, marks.has(key) && `review-finding-${key}`].filter(Boolean).join(' ') || undefined}
                    value={texts[key] ?? ''}
                    rows={Math.min(12, Math.max(3, Math.ceil(original.length / 70) + original.split('\n').length))}
                    onChange={(ev) => setTexts((t) => ({ ...t, [key]: ev.target.value }))}
                    className="block w-full rounded-md border border-line bg-surface px-2 py-1 text-[13px] leading-snug"
                  />
                ) : (
                <input
                  aria-label={key}
                  aria-describedby={[errors[key] && `review-error-${key}`, fromPicture.has(key) && `review-picture-${key}`, marks.has(key) && `review-finding-${key}`].filter(Boolean).join(' ') || undefined}
                  value={texts[key] ?? ''}
                  inputMode={typeof original === 'number' ? 'decimal' : undefined}
                  placeholder={original === null ? 'not found: type it, or leave empty' : undefined}
                  onChange={(ev) => setTexts((t) => ({ ...t, [key]: ev.target.value }))}
                  aria-invalid={errors[key] ? true : undefined}
                  className={cn('block w-full rounded-md border bg-surface px-2 py-1 text-[13px]', errors[key] ? 'border-err' : 'border-line')}
                />
                )}

                {fromPicture.has(key) && <PictureMark id={`review-picture-${key}`} />}
                {marks.has(key) && <FindingMark id={`review-finding-${key}`} text={marks.get(key)!} />}
                {errors[key] && (
                  <span id={`review-error-${key}`} className="text-err">
                    {errors[key]}
                  </span>
                )}
              </span>
            )}
          </div>
          ),
        )}
      </div>
      <label className="mt-2 block">
        <span className="text-ink-3">Comment (optional)</span>
        <textarea value={comment} maxLength={500} rows={2} onChange={(ev) => setComment(ev.target.value)} className="mt-1 block w-full rounded-md border border-line bg-surface px-2 py-1.5 text-[13px]" />
      </label>
      <div className="mt-2 flex flex-wrap items-center gap-2">
        <Button variant="primary" onClick={() => decide('approved')} disabled={busy || Object.keys(errors).length > 0}>
          <Check /> Approve values
        </Button>
        <Button onClick={() => decide('declined')} disabled={busy}>
          <X /> Decline
        </Button>
        {error && (
          <span role="alert" className="text-[13px] text-err">
            {error}
          </span>
        )}
      </div>
      {docOpen && <ReviewDocumentDialog executionId={executionId} step={s} onClose={() => setDocOpen(false)} />}
    </div>
  )
}

/** Marks a value only the model read (ADR 0090). */
function PictureMark({ id }: { id: string }) {
  return (
    <span id={id} className="text-warn">
      From picture: compare with the document
    </span>
  )
}

/** What was found at one value (ADR 0091), next to it. */
function FindingMark({ id, text }: { id: string; text: string }) {
  return (
    <span id={id} className="block text-warn">
      {text}
    </span>
  )
}

/**
 * A list of rows under review (ADR 0067): a table with a box per cell, labelled "<list> row <n> <column>". Rows can't be added or removed; a cell a row
 * doesn't have is left blank and not editable.
 */
function ReviewRows({ marks, list, rows, texts, flags, errors, fromPicture, onText, onFlag }: {
  marks: ReadonlyMap<string, string>
  list: string
  rows: Row[]
  texts: Record<string, string>
  flags: Record<string, boolean>
  errors: Record<string, string>
  fromPicture: ReadonlySet<string>
  onText: (key: string, value: string) => void
  onFlag: (key: string, value: boolean) => void
}) {
  const columns = columnsOf(rows)
  if (rows.length === 0) return <p className="m-0 mt-0.5 text-ink-3 italic">No rows.</p>
  return (
    <div className="mt-1 max-h-96 overflow-auto rounded-md border border-line bg-surface">
      <table aria-label={list} className="w-full border-collapse text-[13px]">
        <thead>
          <tr>
            <th className="px-1.5 py-1 text-left font-normal text-ink-3"></th>
            {columns.map((c) => (
              <th key={c} className="px-1.5 py-1 text-left font-mono font-normal text-ink-2">
                {c}
              </th>
            ))}
          </tr>
        </thead>
        <tbody>
          {rows.map((row, i) => (
            <tr key={i} className="border-t border-line">
              <td className="px-1.5 py-1 text-ink-3">
                {i + 1}
                {marks.has(`${list}[${i}]`) && <FindingMark id={`review-finding-${list}[${i}]`} text={marks.get(`${list}[${i}]`)!} />}
              </td>
              {columns.map((c) => {
                const k = cellKey(list, i, c)
                const label = `${list} row ${i + 1} ${c}`
                if (!(c in row)) return <td key={c} />
                const cell = row[c]
                return (
                  <td key={c} className="px-1 py-0.5 align-top">
                    {typeof cell === 'boolean' ? (
                      <input type="checkbox" aria-label={label} checked={flags[k] ?? cell} onChange={(ev) => onFlag(k, ev.target.checked)} className="size-4" />
                    ) : (
                      <>
                        <input
                          aria-label={label}
                          value={texts[k] ?? ''}
                          inputMode={typeof (cell ?? columnSample(rows, c)) === 'number' ? 'decimal' : undefined}
                          aria-invalid={errors[k] ? true : undefined}
                          aria-describedby={[fromPicture.has(k) && `review-picture-${k}`, marks.has(k) && `review-finding-${k}`].filter(Boolean).join(' ') || undefined}
                          onChange={(ev) => onText(k, ev.target.value)}
                          className={cn('block w-full min-w-20 rounded border bg-surface px-1.5 py-0.5', errors[k] ? 'border-err' : 'border-line')}
                        />
                        {fromPicture.has(k) && <span id={`review-picture-${k}`} className="text-warn">From picture</span>}
                        {marks.has(k) && <FindingMark id={`review-finding-${k}`} text={marks.get(k)!} />}
                        {errors[k] && <span className="text-err">{errors[k]}</span>}
                      </>
                    )}
                  </td>
                )
              })}
            </tr>
          ))}
        </tbody>
      </table>
    </div>
  )
}

type DocState = { kind: 'loading' } | { kind: 'ready'; url: string; show: 'frame' | 'image' | 'download' } | { kind: 'error'; message: string }

/** The run's document in a dialog, fetched with the user's token and shown from a blob URL (the API checks the SHA-256 and audits the opening). A scanned PNG or JPG (ADR 0068) is scaled to fit; a TIFF, which browsers can't show, is offered as a download (ADR 0068 addendum 1). */
function ReviewDocumentDialog({ executionId, step, onClose }: { executionId: string; step: ExecutionStepDto; onClose: () => void }) {
  const [state, setState] = useState<DocState>({ kind: 'loading' })

  useEffect(() => {
    const controller = new AbortController()
    let objectUrl: string | null = null
    requestBlob(executionsApi.reviewDocumentUrl(executionId, step.nodeId, step.iteration), controller.signal)
      .then((blob) => {
        objectUrl = URL.createObjectURL(blob)
        setState({ kind: 'ready', url: objectUrl, show: blob.type === 'image/tiff' ? 'download' : blob.type.startsWith('image/') ? 'image' : 'frame' })
      })
      .catch((e: unknown) => {
        if (e instanceof DOMException && e.name === 'AbortError') return
        setState({ kind: 'error', message: e instanceof Error ? e.message : 'The document could not be opened.' })
      })
    return () => {
      controller.abort()
      if (objectUrl) URL.revokeObjectURL(objectUrl)
    }
  }, [executionId, step.nodeId, step.iteration])

  return (
    <Dialog open onOpenChange={(open) => !open && onClose()} title="The run's document" className="h-[90vh] max-w-4xl" footer={<Button onClick={onClose}>Close</Button>}>
      {state.kind === 'loading' && <p className="text-[13px] text-ink-2">Loading the document…</p>}
      {state.kind === 'error' && (
        <p role="alert" className="text-[13px] text-err">
          {state.message}
        </p>
      )}
      {state.kind === 'ready' &&
        (state.show === 'download' ? (
          <p className="text-[13px] text-ink-2">
            The document is a TIFF scan, which browsers can&rsquo;t show.{' '}
            <a href={state.url} download="document.tif" className="font-medium text-cyan underline">
              Download the scan
            </a>{' '}
            to compare the values with it.
          </p>
        ) : state.show === 'image' ? (
          <img alt="The run's document" src={state.url} className="max-h-[70vh] w-full object-contain" />
        ) : (
          <iframe title="The run's document" src={state.url} className="h-[70vh] w-full border-0" />
        ))}
    </Dialog>
  )
}
