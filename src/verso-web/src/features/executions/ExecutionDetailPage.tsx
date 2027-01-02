import { ArrowLeft, Check, CircleDashed, Loader2, Minus, RotateCw, UserCheck, X } from 'lucide-react'
import { useState } from 'react'
import { Link, useParams } from 'react-router'

import { usePermissions } from '@/app/AuthGate'
import { StatusPill } from '@/components/StatusPill'
import { Button } from '@/components/ui/button'
import { ApiError } from '@/lib/api/client'
import { executionsApi } from '@/lib/api/executions'
import type { ExecutionDocumentDto, ExecutionDto, ExecutionEventDto, ExecutionInputDto, ExecutionStepDto } from '@/lib/api/generated'
import { formatRetention } from '@/lib/retention'
import { cn } from '@/lib/utils'

import { FindingList, type DataFinding } from './findings'
import { ReviewPanel } from './ReviewPanel'
import { DownloadButton } from './DownloadButton'
import { formatBytes, formatDate, formatDateTime, formatDuration, runDuration, shortId, statusLabel, statusTone } from './format'
import { useExecutionLive } from './useExecutionLive'

export function ExecutionDetailPage() {
  const { id = '' } = useParams()
  const { state, refresh } = useExecutionLive(id)

  return (
    <div className="max-w-[1100px] px-4 pt-6 pb-10 md:px-7">
      <Link to="/executions" className="mb-4 inline-flex items-center gap-1.5 text-[13px] text-ink-2 hover:text-ink">
        <ArrowLeft className="size-4" aria-hidden="true" /> All executions
      </Link>

      {state.kind === 'loading' && <p className="text-ink-3">Loading execution…</p>}
      {state.kind === 'error' && (
        <p role="alert" className="rounded-lg border border-err/30 bg-err-soft px-4 py-3 text-err">
          {state.notFound ? 'This execution was not found.' : state.message}
        </p>
      )}
      {state.kind === 'ready' && <Detail execution={state.execution} events={state.events} onChanged={refresh} />}
    </div>
  )
}

function Detail({ execution: e, events, onChanged }: { execution: ExecutionDto; events: ExecutionEventDto[]; onChanged: () => void }) {
  const permissions = usePermissions()
  const live = e.status === 'Queued' || e.status === 'Running'
  const titles = new Map(e.steps.map((s) => [s.nodeId, s.title]))

  return (
    <>
      <header className="mb-5 flex flex-wrap items-center gap-x-3 gap-y-1.5">
        <h1 className="text-[17px] font-semibold">
          Run <span className="font-mono">{shortId(e.id)}</span>
        </h1>
        <StatusPill tone={statusTone(e.status)}>{statusLabel(e.status)}</StatusPill>
        {live && <span className="text-xs text-ink-3">Updating live</span>}
        <span className="text-ink-2">
          <span className="font-mono text-[12.5px]">{e.workflow.key}</span> {e.isTest ? 'draft' : `v${e.workflow.version}`}
        </span>
        {e.isTest && (
          <StatusPill tone="neutral">Test run: nothing was sent, written or archived</StatusPill>
        )}
        {e.status === 'Failed' && permissions.operate && <RetryButton id={e.id} onChanged={onChanged} />}
      </header>

      {(e.status === 'Rejected' || e.status === 'Failed') && (
        <p role="status" className={cn('mb-5 rounded-lg border px-4 py-3', e.status === 'Rejected' ? 'border-warn/30 bg-warn-soft text-warn' : 'border-err/30 bg-err-soft text-err')}>
          <strong className="font-semibold">{e.status === 'Rejected' ? 'Rejected: the data needs correcting.' : 'Failed: a technical problem; it can be retried.'}</strong>{' '}
          {e.failureMessage} <span className="font-mono text-xs">{e.failureCode}</span>
        </p>
      )}

      <div className="grid gap-5 lg:grid-cols-[minmax(0,1fr)_320px]">
        <div className="flex min-w-0 flex-col gap-5">
          <section aria-labelledby="steps-h" className="rounded-[10px] border border-line bg-surface p-4">
            <h2 id="steps-h" className="mb-2 text-[14px] font-semibold">Steps</h2>
            <ol aria-label="Steps">
              {e.steps.map((s) => (
                <Step key={`${s.nodeId}:${s.iteration}`} step={s} executionId={e.id} onChanged={onChanged} />
              ))}
            </ol>
          </section>

          <section aria-labelledby="docs-h" className="rounded-[10px] border border-line bg-surface p-4">
            <h2 id="docs-h" className="mb-2 text-[14px] font-semibold">Documents</h2>
            {e.documents.length === 0 ? (
              <p className="text-ink-3">{live ? 'No document yet.' : 'This run produced no document.'}</p>
            ) : (
              <ul className="flex flex-col gap-3">
                {e.documents.map((d) => (
                  <DocumentRow key={d.id} document={d} testRun={e.isTest === true} />
                ))}
              </ul>
            )}
          </section>

          <PayloadPanel id={e.id} allowed={permissions.readPayload} />
        </div>

        <aside className="flex min-w-0 flex-col gap-5">
          <section aria-labelledby="details-h" className="rounded-[10px] border border-line bg-surface p-4">
            <h2 id="details-h" className="mb-2 text-[14px] font-semibold">Details</h2>
            <dl className="grid grid-cols-[auto_minmax(0,1fr)] gap-x-3 gap-y-1.5 text-[13px]">
              <Row label="Submitted">{formatDateTime(e.submittedAt)}</Row>
              <Row label="By">{e.submittedBy}</Row>
              <Row label="Duration">{formatDuration(runDuration(e.submittedAt, e.completedAt))}</Row>
              <Row label="Attempt">{e.attempt}</Row>
              <Row label="Correlation" mono>{e.correlationId}</Row>
              <Row label="Idempotency key" mono>{e.idempotencyKey}</Row>
              <Row label="Input hash" mono>{e.inputHash.slice(0, 16)}…</Row>
              {Object.entries(e.templateVersions).map(([node, versionId]) => (
                <Row key={node} label={`Template (${titles.get(node) ?? node})`} mono>
                  {shortId(versionId)}
                </Row>
              ))}
            </dl>
          </section>

          <section aria-labelledby="activity-h" className="rounded-[10px] border border-line bg-surface p-4">
            <h2 id="activity-h" className="mb-2 text-[14px] font-semibold">Activity</h2>
            <ol aria-label="Activity" className="flex flex-col gap-1.5 text-[12.5px]">
              {events.map((ev) => (
                <li key={ev.id} className="flex gap-2">
                  <time dateTime={ev.occurredAt} className="flex-none font-mono text-ink-3">
                    {new Date(ev.occurredAt).toLocaleTimeString('en-GB')}
                  </time>
                  <span className="min-w-0 text-ink-2">
                    {ev.type}
                    {ev.nodeId && <span className="text-ink-3"> · {titles.get(ev.nodeId) ?? ev.nodeId}</span>}
                  </span>
                </li>
              ))}
            </ol>
          </section>
        </aside>
      </div>
    </>
  )
}

function Row({ label, mono, children }: { label: string; mono?: boolean; children: React.ReactNode }) {
  return (
    <>
      <dt className="text-ink-3">{label}</dt>
      <dd className={cn('min-w-0 break-words text-ink', mono && 'font-mono text-[12px]')}>{children}</dd>
    </>
  )
}

const STEP_ICON: Record<string, { icon: typeof Check; className: string }> = {
  Succeeded: { icon: Check, className: 'text-ok' },
  Failed: { icon: X, className: 'text-err' },
  Running: { icon: Loader2, className: 'animate-spin text-cyan' },
  Pending: { icon: CircleDashed, className: 'text-ink-3' },
  Skipped: { icon: Minus, className: 'text-ink-3' },
  Waiting: { icon: UserCheck, className: 'text-warn' },
}

const APPROVER_LABELS: Record<string, string> = {
  operator: 'operators',
  'workflow-author': 'workflow authors',
  'template-author': 'template authors',
  auditor: 'auditors',
}

interface ApprovalResult {
  approver?: string
  dueAt?: string | null
  decision?: string
  decidedByName?: string
  decidedAt?: string
  comment?: string
}

/** Who is asked, until when, and (once decided) what was decided; the buttons only while the run waits. */
function ApprovalPanel({ step: s, executionId, onChanged }: { step: ExecutionStepDto; executionId: string; onChanged: () => void }) {
  const result = (s.result ?? {}) as ApprovalResult
  const [comment, setComment] = useState('')
  const [busy, setBusy] = useState(false)
  const [error, setError] = useState<string | null>(null)

  if (s.status !== 'Waiting') {
    if (!result.decision) return null
    return (
      <p className="mt-1.5 rounded-md bg-surface-2 px-2.5 py-1.5 text-xs text-ink-2">
        {result.decision === 'approved' ? 'Approved' : 'Declined'} by {result.decidedByName}
        {result.decidedAt && <> on {formatDateTime(result.decidedAt)}</>}
        {result.comment && <>: “{result.comment}”</>}
      </p>
    )
  }

  const overdue = result.dueAt != null && new Date(result.dueAt).getTime() < Date.now()
  const decide = async (decision: 'approved' | 'declined') => {
    setBusy(true)
    setError(null)
    try {
      await executionsApi.decide(executionId, s.nodeId, decision, comment, s.iteration)
      onChanged()
    } catch (e) {
      setError(e instanceof Error ? e.message : 'Could not save the decision.')
    } finally {
      setBusy(false)
    }
  }

  return (
    <div className="mt-2 rounded-md border border-warn/30 bg-warn-soft px-3 py-2.5 text-xs text-ink" data-testid="approval-panel">
      <p>
        Waiting for {APPROVER_LABELS[result.approver ?? ''] ?? 'an approver'} (or an administrator).
        {result.dueAt && (
          <span className={cn('ml-1', overdue && 'font-semibold text-warn')}>
            {overdue ? 'Overdue since' : 'Due by'} {formatDateTime(result.dueAt)}.
          </span>
        )}
      </p>
      <label className="mt-2 block">
        <span className="text-ink-3">Comment (optional)</span>
        <textarea
          value={comment}
          maxLength={500}
          rows={2}
          onChange={(ev) => setComment(ev.target.value)}
          className="mt-1 block w-full rounded-md border border-line bg-surface px-2 py-1.5 text-[13px]"
        />
      </label>
      <div className="mt-2 flex flex-wrap items-center gap-2">
        <Button variant="primary" onClick={() => decide('approved')} disabled={busy}>
          <Check /> Approve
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
    </div>
  )
}

interface EventWaitResult {
  mode?: string
  event?: string
  dueAt?: string
  receivedAt?: string
  timedOutAt?: string
}

/**
 * A real Wait for event step (ADR 0036): which event the run waits for and until when, then when it came or that the wait timed out.
 * No buttons: the event comes from the system that sends it (POST /api/v1/events), never typed here.
 */
function EventWaitPanel({ step: s }: { step: ExecutionStepDto }) {
  const result = (s.result ?? {}) as EventWaitResult
  if (result.mode !== 'real') return null
  if (s.status === 'Waiting') {
    return (
      <p className="mt-2 rounded-md border border-warn/30 bg-warn-soft px-3 py-2.5 text-xs text-ink" data-testid="event-wait-panel">
        Waiting for the event <span className="font-mono">{result.event}</span> about this run’s key.
        {result.dueAt && <> Times out on {formatDateTime(result.dueAt)}.</>}
      </p>
    )
  }

  if (result.receivedAt) {
    return (
      <p className="mt-1.5 rounded-md bg-surface-2 px-2.5 py-1.5 text-xs text-ink-2" data-testid="event-wait-outcome">
        <span className="font-mono">{result.event}</span> received on {formatDateTime(result.receivedAt)}
      </p>
    )
  }

  if (result.timedOutAt) {
    return (
      <p className="mt-1.5 rounded-md bg-surface-2 px-2.5 py-1.5 text-xs text-ink-2" data-testid="event-wait-outcome">
        No <span className="font-mono">{result.event}</span> event came: timed out on {formatDateTime(result.timedOutAt)}
      </p>
    )
  }

  return null
}

interface SignatureResult {
  envelopeId?: string
  signers?: number
  dueAt?: string
  sentAt?: string
  requestKey?: string
  envelopeStatus?: string
  resolvedAt?: string
  signedDocument?: { fileName?: string; sizeBytes?: number }
}

const ENVELOPE_OUTCOME: Record<string, string> = {
  completed: 'Signed by everyone',
  declined: 'Declined by a signer',
  voided: 'Voided in DocuSign',
  deleted: 'Deleted in DocuSign',
  expired: 'Not signed in time',
  unchecked: 'Its status could not be read, so the run went on as not signed. Look the envelope up in DocuSign',
}

/**
 * A real Request e-signature step (ADR 0042): the envelope sent, how many signers and until when the run waits; then how it ended and the signed document.
 * No names or addresses: the result holds none. Nothing to do here: DocuSign tells the signers, and the Worker checks the envelope.
 */
function SignaturePanel({ step: s }: { step: ExecutionStepDto }) {
  const result = (s.result ?? {}) as SignatureResult
  if (!result.envelopeId) return null
  const signers = typeof result.signers === 'number' ? `${result.signers} signer${result.signers === 1 ? '' : 's'}` : 'the signers'
  if (s.status === 'Waiting') {
    return (
      <p className="mt-2 rounded-md border border-warn/30 bg-warn-soft px-3 py-2.5 text-xs text-ink" data-testid="signature-wait-panel">
        Sent to {signers} through DocuSign; waiting for them to sign. Envelope <span className="font-mono">{result.envelopeId}</span>.
        {result.dueAt && <> The run stops waiting on {formatDateTime(result.dueAt)}.</>}
      </p>
    )
  }

  if (!result.envelopeStatus) return null
  return (
    <div className="mt-1.5 rounded-md bg-surface-2 px-2.5 py-1.5 text-xs text-ink-2" data-testid="signature-outcome">
      <p className="m-0">
        {ENVELOPE_OUTCOME[result.envelopeStatus] ?? result.envelopeStatus}
        {result.resolvedAt && <> · {formatDateTime(result.resolvedAt)}</>} · envelope <span className="font-mono">{result.envelopeId}</span>
      </p>
      {result.signedDocument?.fileName && (
        <p className="m-0">
          Signed document: <span className="font-medium text-ink">{result.signedDocument.fileName}</span>
          {typeof result.signedDocument.sizeBytes === 'number' && <> ({formatBytes(result.signedDocument.sizeBytes)})</>}
        </p>
      )}
    </div>
  )
}

/** What a Seal PDF step used (ADR 0085): the certificate, when it ends, and the timestamp. Nothing for a test run, which seals nothing. */
function SealResult({ result }: { result: unknown }) {
  const r = (result ?? {}) as { certificate?: string; certificateExpires?: string; level?: string; timestampedAt?: string | null }
  if (!r.level) return null
  return (
    <p className="mt-1.5 rounded-md bg-surface-2 px-2.5 py-1.5 text-xs text-ink-2" data-testid="seal-outcome">
      Sealed with <span className="font-medium text-ink">{r.certificate}</span> ({r.level}
      {r.timestampedAt && <>, timestamp {formatDateTime(r.timestampedAt)}</>}).
      {r.certificateExpires && <> The certificate is valid until {formatDateTime(r.certificateExpires)}.</>}
    </p>
  )
}

interface PrintResult {
  connection?: string
  jobName?: string
  printerJobId?: number | null
  optionsChanged?: boolean
  waitFor?: string
  state?: string
  message?: string
  needsAttention?: boolean
  dueAt?: string | null
  endedAt?: string
}

/**
 * A Print document step (ADR 0084): the job a person can look for at the printer, whether the printer needs someone while the run waits, and how the job
 * ended. Never the document's name.
 */
function PrintPanel({ step: s }: { step: ExecutionStepDto }) {
  const result = (s.result ?? {}) as PrintResult
  if (!result.jobName || !result.connection) return null
  const job = (
    <>
      job{typeof result.printerJobId === 'number' && <> {result.printerJobId}</>} <span className="font-mono break-all">{result.jobName}</span> on <span className="font-mono">{result.connection}</span>
    </>
  )
  const changed = result.optionsChanged && <p className="m-0">The printer changed or ignored some of the step's options. Check the printout.</p>
  if (s.status === 'Waiting') {
    return (
      <div className="mt-2 rounded-md border border-warn/30 bg-warn-soft px-3 py-2.5 text-xs text-ink" data-testid="print-wait-panel">
        {result.needsAttention && <p className="m-0 font-medium">The printer has stopped and needs attention, such as paper or a jam.</p>}
        <p className="m-0">
          Waiting for the printer to finish {job}.
          {result.dueAt && <> The run stops waiting on {formatDateTime(result.dueAt)}.</>}
        </p>
        {changed}
      </div>
    )
  }

  const ended = result.state === 'completed' ? 'The printer finished the job' : result.state === 'accepted' ? 'Accepted by the printer; Verso did not wait for the paper' : (result.message ?? 'The job did not finish')
  return (
    <div className="mt-1.5 rounded-md bg-surface-2 px-2.5 py-1.5 text-xs text-ink-2" data-testid="print-outcome">
      <p className="m-0">
        {ended.replace(/\.$/, '')}
        {result.endedAt && <> · {formatDateTime(result.endedAt)}</>} · {job}
      </p>
      {changed}
    </div>
  )
}

interface ResultIssue {
  path?: string | null
  rule?: string | null
  code?: string | null
  message?: string | null
}

/**
 * What an Email inbox step took from its email (ADR 0024): the attachments it kept, with their sizes, and the ones it refused, with the reason.
 * The sender, subject and text are not in the step result; people allowed to see the run's input find them there.
 */
function EmailInboxResult({ result }: { result: unknown }) {
  const r = result as { files?: { fileName?: string; size?: number }[]; rejected?: { name?: string; reason?: string }[] } | null
  const files = Array.isArray(r?.files) ? r.files : null
  const rejected = Array.isArray(r?.rejected) ? r.rejected : []
  if (files === null) return null // simulated step: nothing was taken from a mailbox
  return (
    <div className="mt-1 text-xs text-ink-2">
      {files.length === 0 ? (
        <p className="m-0">Email without accepted attachments.</p>
      ) : (
        <p className="m-0">
          Attachments:{' '}
          {files.map((f, i) => (
            <span key={i}>
              {i > 0 && ', '}
              <span className="font-medium text-ink">{f.fileName}</span>
              {typeof f.size === 'number' && <> ({formatBytes(f.size)})</>}
            </span>
          ))}
        </p>
      )}
      {rejected.length > 0 && (
        <p className="m-0 text-warn">
          Not kept:{' '}
          {rejected.map((f, i) => (
            <span key={i}>
              {i > 0 && ', '}
              {f.name} <span className="font-mono">({f.reason})</span>
            </span>
          ))}
        </p>
      )}
    </div>
  )
}

/**
 * What an Extract fields step accepted (ADR 0027): each field and the value Verso kept after its own checks ("not found" when the model gave none or the value
 * failed a check; the issues list says why). A person reviewing the run at an Approval step reads the values here. The document's text is never in the result.
 */
function ExtractFieldsResult({ result, prompt = false }: { result: unknown; prompt?: boolean }) {
  const r = result as { fields?: Record<string, unknown>; model?: string; truncated?: boolean } | null
  const fields = r?.fields && typeof r.fields === 'object' ? Object.entries(r.fields) : null
  if (!fields) return null
  return (
    <div className="mt-1 text-xs text-ink-2">
      <dl aria-label={prompt ? 'Answer' : 'Extracted values'} className="grid grid-cols-[auto_minmax(0,1fr)] gap-x-3 gap-y-0.5">
        {fields.map(([name, value]) => (
          <div key={name} className="contents">
            <dt className="font-mono text-ink-3">{name}</dt>
            <dd className={cn('m-0', value === null || value === undefined ? 'text-ink-3 italic' : 'font-medium text-ink')}>
              {value === null || value === undefined ? (prompt ? 'no answer' : 'not found') : Array.isArray(value) ? <ExtractedRows name={name} rows={value} /> : String(value)}
            </dd>
          </div>
        ))}
      </dl>
      {r?.model && <p className="m-0 mt-0.5 text-ink-3">{prompt ? 'Answered' : 'Read'} by {r.model}{r.truncated ? ' (only the start of a long document)' : ''}</p>}
      <OcrNote result={result} />
    </div>
  )
}

/** What a Check data with AI step found (ADR 0091). "No problems found" is never shown as valid or approved: the model can miss some. */
function CheckResult({ step: s }: { step: ExecutionStepDto }) {
  const r = s.result as { findings?: DataFinding[]; model?: string } | null
  const findings = r?.findings ?? []
  return (
    <div className="mt-1 text-xs text-ink-2">
      {s.outputPort === 'clean' && <p className="m-0">No problems found. This doesn&rsquo;t prove that the data is right.</p>}
      {findings.length > 0 && <FindingList label={`Problems found by ${s.title}`} findings={findings} />}
      {r?.model && <p className="m-0 mt-0.5 text-ink-3">Checked by Verso&rsquo;s rules and {r.model}</p>}
    </div>
  )
}

/** What a Redact data step hid (ADR 0094): kinds and counts only. The copy itself isn't in the result; "masked" is never called anonymous. */
function RedactResult({ step: s }: { step: ExecutionStepDto }) {
  const r = s.result as { hidden?: { kind: string; count: number }[]; unused?: string[]; notFound?: number; model?: string } | null
  if (!r?.hidden) return null
  return (
    <div className="mt-1 text-xs text-ink-2">
      <p className="m-0">
        {r.hidden.length === 0 ? 'Nothing was hidden.' : <>Hidden: {r.hidden.map((h) => `${h.kind} (${h.count})`).join(', ')}.</>} Something can be missed: treat the copy as personal data.
      </p>
      {(r.notFound ?? 0) > 0 && <p className="m-0 mt-0.5 text-warn">The model named {r.notFound} more that Verso couldn&rsquo;t find in the text.</p>}
      {(r.unused?.length ?? 0) > 0 && <p className="m-0 mt-0.5 text-warn">Known values that were missing or too short to hide: <span className="font-mono">{r.unused!.join(', ')}</span></p>}
      <p className="m-0 mt-0.5 text-ink-3">Masked by Verso&rsquo;s rules{r.model ? ` and ${r.model}` : ''}</p>
    </div>
  )
}

/** What OCR did for a scanned document (ADR 0068): pages read, confidence, pages skipped or left out. Nothing for a digital document. */
function OcrNote({ result }: { result: unknown }) {
  const pictures = (result as { pictures?: { sent?: number; leftOut?: number } | null } | null)?.pictures
  const ocr = (result as { ocr?: { pages?: number; skipped?: number; leftOut?: number; meanConfidence?: number; lowestConfidence?: number } | null } | null)?.ocr
  if (!ocr || typeof ocr.pages !== 'number') return null
  const percent = (v: number | undefined) => `${Math.round((v ?? 0) * 100)}%`
  const parts = [`${ocr.pages} ${ocr.pages === 1 ? 'page' : 'pages'} read through OCR`]
  if (ocr.pages > 0) parts.push(`confidence ${percent(ocr.meanConfidence)}` + (ocr.pages > 1 ? ` (lowest ${percent(ocr.lowestConfidence)})` : ''))
  if (ocr.skipped) parts.push(`${ocr.skipped} skipped`)
  if (ocr.leftOut) parts.push(`${ocr.leftOut} beyond the page limit`)
  return (
    <>
      <p className="m-0 mt-0.5 text-ink-3">Scanned document: {parts.join(', ')}</p>
      {(pictures?.sent ?? 0) > 0 && (
        <p className="m-0 mt-0.5 text-ink-3">
          The model also got {pictures!.sent === 1 ? 'a picture of 1 page' : `pictures of ${pictures!.sent} pages`}
          {pictures!.leftOut ? `; ${pictures!.leftOut} more left out` : ''}
        </p>
      )}
    </>
  )
}

const MAX_SHOWN_ROWS = 50

/** A list an Extract fields step kept (ADR 0067), as a table: at most 50 rows, an empty cell shown as a dash. */
function ExtractedRows({ name, rows }: { name: string; rows: unknown[] }) {
  if (rows.length === 0) return <span className="font-normal text-ink-3 italic">no rows</span>
  const records = rows.map((r) => (r && typeof r === 'object' && !Array.isArray(r) ? (r as Record<string, unknown>) : {}))
  const columns: string[] = []
  for (const r of records) for (const c of Object.keys(r)) if (!columns.includes(c)) columns.push(c)
  const cell = (v: unknown) => (v === null || v === undefined ? '—' : String(v))
  return (
    <>
      <table aria-label={name} className="border-collapse font-normal">
        <thead>
          <tr>
            {columns.map((c) => (
              <th key={c} className="pr-3 text-left font-mono font-normal text-ink-3">
                {c}
              </th>
            ))}
          </tr>
        </thead>
        <tbody>
          {records.slice(0, MAX_SHOWN_ROWS).map((r, i) => (
            <tr key={i}>
              {columns.map((c) => (
                <td key={c} className="pr-3 text-ink">
                  {cell(r[c])}
                </td>
              ))}
            </tr>
          ))}
        </tbody>
      </table>
      {records.length > MAX_SHOWN_ROWS && <span className="text-ink-3">and {records.length - MAX_SHOWN_ROWS} more rows</span>}
    </>
  )
}

const JOIN_DOCUMENT: Record<string, string> = {
  a: 'Branch A’s document continues.',
  b: 'Branch B’s document continues.',
  fork: 'The document from before the fork continues.',
}

/** What Wait for branches did with the two paths' data (ADR 0038): the paths taken from Branch A, never their values. */
function JoinResult({ result }: { result: unknown }) {
  const r = result as { data?: string; merged?: number; fromA?: string[]; document?: string } | null
  if (r?.data === 'branch-b') return <p className="mt-1 text-xs text-ink-2">Continued with Branch B’s data.</p>
  if (r?.data !== 'merge') return null
  const merged = r.merged ?? 0
  const listed = r.fromA ?? []
  return (
    <div className="mt-1 text-xs text-ink-2">
      <p className="m-0">
        Merged {merged} value{merged === 1 ? '' : 's'} from Branch A into Branch B’s data.
        {r.document && JOIN_DOCUMENT[r.document] && <span className="text-ink-3"> {JOIN_DOCUMENT[r.document]}</span>}
      </p>
      {listed.length > 0 && (
        <p className="m-0 mt-0.5 text-ink-3">
          From Branch A: <span className="font-mono">{listed.join(', ')}</span>
          {merged > listed.length && <> and {merged - listed.length} more</>}
        </p>
      )}
    </div>
  )
}

function Step({ step: s, executionId, onChanged }: { step: ExecutionStepDto; executionId: string; onChanged: () => void }) {
  const { icon: Icon, className } = STEP_ICON[s.status] ?? { icon: CircleDashed, className: 'text-ink-3' }
  const result = s.result as { issues?: ResultIssue[]; warnings?: string[]; fileName?: string; folderPath?: string; size?: number } | null
  const issues = result?.issues ?? []
  const warnings = result?.warnings ?? []

  return (
    <li className="grid grid-cols-[22px_minmax(0,1fr)_auto] items-start gap-2.5 border-b border-line py-2 text-[13px] last:border-b-0" data-status={s.status}>
      <span aria-hidden="true" className={cn('pt-0.5', className)}>
        <Icon className="size-4" />
      </span>
      <div className="min-w-0">
        <div className="font-medium">
          {s.title}
          {s.iteration > 0 && <span className="font-normal text-ink-3"> · item {s.iteration}</span>}
          <span className="sr-only">: {s.status}</span>
        </div>
        <small className="block text-xs text-ink-3">
          {s.type}
          {s.outputPort && <> · left by “{s.outputPort}”</>}
          {s.attempt > 1 && <> · attempt {s.attempt}</>}
          <span aria-hidden="true"> · {s.status}</span>
        </small>
        {s.error && <p className="mt-1 text-xs text-err">{s.error}</p>}
        {s.type === 'approval' && <ApprovalPanel step={s} executionId={executionId} onChanged={onChanged} />}
        {s.type === 'human-review' && <ReviewPanel step={s} executionId={executionId} onChanged={onChanged} />}
        {s.type === 'wait-event' && <EventWaitPanel step={s} />}
        {s.type === 'request-signature' && <SignaturePanel step={s} />}
        {s.type === 'print-document' && <PrintPanel step={s} />}
        {s.type === 'seal-pdf' && <SealResult result={s.result} />}
        {s.type === 'return-document' && result?.fileName && (
          <p className="mt-1 text-xs text-ink-2" data-testid="returned-document">
            Returned to the submitting system once the run succeeds: <span className="font-medium text-ink">{result.fileName}</span>
          </p>
        )}
        {(s.type === 'file-upload' || s.type === 'sharepoint-folder' || s.type === 'azure-blob-folder' || s.type === 's3-folder' || s.type === 'get-sharepoint-file' || s.type === 'get-azure-blob-file' || s.type === 'get-s3-file') && result?.fileName && (
          <p className="mt-1 text-xs text-ink-2">
            {s.type === 'file-upload' ? 'Uploaded file' : s.type === 'azure-blob-folder' || s.type === 'get-azure-blob-file' ? 'File from Azure Blob Storage' : s.type === 's3-folder' || s.type === 'get-s3-file' ? 'File from Amazon S3' : 'File from SharePoint'}: <span className="font-medium text-ink">{result.fileName}</span>
            {typeof result.size === 'number' && <> ({formatBytes(result.size)})</>}
          </p>
        )}
        {s.type === 'email-inbox' && <EmailInboxResult result={s.result} />}
        {s.type === 'ai-extract' && <ExtractFieldsResult result={s.result} />}
        {s.type === 'ai-prompt' && <ExtractFieldsResult result={s.result} prompt />}
        {s.type === 'ai-check' && <CheckResult step={s} />}
        {s.type === 'redact-data' && <RedactResult step={s} />}
        {s.type === 'ai-draft' && typeof (s.result as { text?: unknown } | null)?.text === 'string' && (
          <div className="mt-1 text-xs text-ink-2">
            <p className="m-0 text-ink-3">Draft{(s.result as { truncated?: boolean }).truncated ? ' (cut at the word limit)' : ''}, to be reviewed by a person:</p>
            <p className="m-0 mt-0.5 whitespace-pre-wrap rounded-md bg-surface-2 px-2 py-1.5 text-ink">{(s.result as { text: string }).text}</p>
          </div>
        )}
        {s.type === 'ai-classify' && typeof (s.result as { category?: unknown } | null)?.category === 'string' && (
          <p className="mt-1 text-xs text-ink-2">
            Sorted as: <span className="font-medium text-ink">{(s.result as { category: string }).category}</span>
            {typeof (s.result as { model?: unknown }).model === 'string' && <span className="text-ink-3"> · read by {(s.result as { model: string }).model}</span>}
          </p>
        )}
        {s.type === 'ai-classify' && <OcrNote result={s.result} />}
        {s.type === 'call-soap' && typeof (s.result as { faultCode?: unknown } | null)?.faultCode === 'string' && (
          <p className="mt-1 text-xs text-ink-2">
            SOAP fault: <span className="font-mono text-ink">{(s.result as { faultCode: string }).faultCode}</span>
          </p>
        )}
        {s.type === 'wait-branches' && <JoinResult result={s.result} />}
        {issues.length > 0 && (
          <ul aria-label={`Problems found in ${s.title}`} className="mt-1.5 flex flex-col gap-0.5 rounded-md bg-warn-soft px-2.5 py-1.5 text-xs text-ink">
            {issues.map((i, n) => (
              <li key={n}>
                <span className="font-mono">{i.path ?? i.code}</span>
                {i.rule && <span className="text-ink-3"> [{i.rule}]</span>}: {i.message}
              </li>
            ))}
          </ul>
        )}
        {warnings.length > 0 && <p className="mt-1 text-xs text-warn">{warnings.join('; ')}</p>}
      </div>
      <span className="pt-0.5 font-mono text-xs text-ink-3">{formatDuration(s.durationMs)}</span>
    </li>
  )
}

/** A test run's document (ADR 0047) is never archived, yet it can be downloaded: it is what the author tested. */
function DocumentRow({ document: d, testRun }: { document: ExecutionDocumentDto; testRun: boolean }) {
  return (
    <li className="rounded-lg border border-line bg-surface-2 p-3 text-[13px]">
      <div className="flex flex-wrap items-center gap-2">
        <span className="font-medium">{d.fileName}</span>
        {d.iteration > 0 && <span className="text-ink-3">item {d.iteration}</span>}
        <StatusPill tone={d.status === 'Archived' ? 'ok' : 'neutral'}>{d.status}</StatusPill>
        <span className="text-ink-3">{formatBytes(d.sizeBytes)}</span>
        {(d.status === 'Archived' || testRun) && <DownloadButton documentId={d.id} fileName={d.fileName} className="ml-auto" />}
      </div>
      <dl className="mt-2 grid grid-cols-[auto_minmax(0,1fr)] gap-x-3 gap-y-1 text-xs">
        <Row label="SHA-256" mono>{d.sha256}</Row>
        {d.archive && (
          <>
            <Row label="Folder" mono>{d.archive.folderPath}</Row>
            <Row label="Archived">{formatDateTime(d.archive.archivedAt)}</Row>
            <Row label="Retention">
              {d.archive.retentionUntil ? `Until ${formatDate(d.archive.retentionUntil)} (${formatRetention(d.archive.retention)})` : 'Permanent'}
            </Row>
            {Object.entries(d.archive.metadata).map(([key, value]) => (
              <Row key={key} label={key}>{value}</Row>
            ))}
          </>
        )}
      </dl>
    </li>
  )
}

function RetryButton({ id, onChanged }: { id: string; onChanged: () => void }) {
  const [busy, setBusy] = useState(false)
  const [error, setError] = useState<string | null>(null)

  const retry = async () => {
    setBusy(true)
    setError(null)
    try {
      await executionsApi.retry(id)
      onChanged()
    } catch (e) {
      setError(e instanceof Error ? e.message : 'Could not retry.')
    } finally {
      setBusy(false)
    }
  }

  return (
    <>
      <Button variant="primary" onClick={retry} disabled={busy}>
        <RotateCw /> Retry from the failed step
      </Button>
      {error && (
        <span role="alert" className="text-[13px] text-err">
          {error}
        </span>
      )}
    </>
  )
}

type PayloadState =
  | { kind: 'hidden' }
  | { kind: 'loading' }
  | { kind: 'forbidden' }
  | { kind: 'error'; message: string }
  | { kind: 'shown'; input: ExecutionInputDto }

/** The submitted data may contain personal data: it is only fetched on request, restricted to Auditor/Admin, and each read is audited. */
function PayloadPanel({ id, allowed }: { id: string; allowed: boolean }) {
  const [state, setState] = useState<PayloadState>({ kind: 'hidden' })

  const show = async () => {
    setState({ kind: 'loading' })
    try {
      setState({ kind: 'shown', input: await executionsApi.input(id) })
    } catch (e) {
      if (e instanceof ApiError && e.status === 403) setState({ kind: 'forbidden' })
      else setState({ kind: 'error', message: e instanceof Error ? e.message : 'Could not load the submitted data.' })
    }
  }

  return (
    <section aria-labelledby="payload-h" className="rounded-[10px] border border-line bg-surface p-4">
      <h2 id="payload-h" className="mb-2 text-[14px] font-semibold">Submitted data</h2>
      {!allowed && <p className="text-ink-2">Submitted data is restricted to the Auditor and Admin roles.</p>}
      {allowed && state.kind === 'hidden' && (
        <div className="flex flex-wrap items-center gap-3">
          <Button onClick={show}>Show submitted data</Button>
          <span className="text-xs text-ink-3">Restricted to auditors and admins. Viewing is recorded in the audit trail.</span>
        </div>
      )}
      {state.kind === 'loading' && <p className="text-ink-3">Loading…</p>}
      {state.kind === 'forbidden' && (
        <p role="alert" className="text-ink-2">
          You don’t have access to submitted data. It needs the Auditor or Admin role.
        </p>
      )}
      {state.kind === 'error' && (
        <p role="alert" className="text-err">
          {state.message}
        </p>
      )}
      {state.kind === 'shown' && (
        <>
          <pre aria-label="Submitted JSON" className="max-h-96 overflow-auto rounded-lg bg-surface-2 p-3 font-mono text-xs">
            {JSON.stringify(state.input.data, null, 2)}
          </pre>
          <Button className="mt-2" onClick={() => setState({ kind: 'hidden' })}>
            Hide
          </Button>
        </>
      )}
    </section>
  )
}
