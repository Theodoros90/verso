import { Plus } from 'lucide-react'
import { useCallback, useEffect, useState } from 'react'

import { usePermissions } from '@/app/AuthGate'
import { type PillTone, StatusPill } from '@/components/StatusPill'
import { Button } from '@/components/ui/button'
import { Dialog } from '@/components/ui/dialog'
import { Field, Input, Segmented } from '@/components/ui/form'
import { formatDateTime, formatDuration, shortId } from '@/features/executions/format'
import { ApiConnectionSelect } from '@/features/workflows/designer/ApiConnectionSelect'
import { ApiError } from '@/lib/api/client'
import type { PageResultOfWebhookDeliveryDto, WebhookDto, WorkflowSummaryDto } from '@/lib/api/generated'
import { webhooksApi } from '@/lib/api/webhooks'
import { workflowsApi } from '@/lib/api/workflows'

type ListState = { kind: 'loading' } | { kind: 'error'; message: string } | { kind: 'ready'; items: WebhookDto[] }
type Scope = 'all' | 'chosen'
type Secret = { name: string; value: string; replaced: boolean }

const EVENTS = [
  { id: 'run.succeeded', label: 'A run succeeded' },
  { id: 'run.rejected', label: 'A run was rejected' },
  { id: 'run.failed', label: 'A run failed' },
  { id: 'run.waiting', label: 'A run waits for a person' },
] as const

const eventLabel = (id: string) => (id === 'webhook.test' ? 'Test message' : (EVENTS.find((e) => e.id === id)?.label ?? id))
const messageOf = (error: unknown, fallback: string) => (error instanceof ApiError ? (error.problem.detail ?? error.message) : error instanceof Error ? error.message : fallback)

/** A key suggested from the name: "Monitoring system" → "monitoring-system". */
const keyFrom = (name: string) =>
  name
    .toLowerCase()
    .replace(/[^a-z0-9]+/g, '-')
    .replace(/^[^a-z]+|-+$/g, '')
    .slice(0, 48)

/**
 * Webhooks tab of the Configuration drawer (ADR 0083): tells other systems when a run succeeds, is rejected, fails or waits for a person, through an API
 * connection. Administrators only. The signing secret is shown once, when it is made.
 */
export function WebhooksPanel() {
  const canWrite = usePermissions().administer
  const [state, setState] = useState<ListState>({ kind: 'loading' })
  const [editing, setEditing] = useState<WebhookDto | 'new' | null>(null)
  const [secret, setSecret] = useState<Secret | null>(null)
  const [replacing, setReplacing] = useState<WebhookDto | null>(null)
  const [showing, setShowing] = useState<WebhookDto | null>(null)
  const [status, setStatus] = useState<string | null>(null)
  const [error, setError] = useState<string | null>(null)
  const [busy, setBusy] = useState(false)

  const load = useCallback(async (signal?: AbortSignal) => {
    try {
      setState({ kind: 'ready', items: await webhooksApi.list(signal) })
    } catch (e) {
      if (e instanceof DOMException && e.name === 'AbortError') return
      setState({ kind: 'error', message: messageOf(e, 'Could not load the webhooks.') })
    }
  }, [])

  useEffect(() => {
    if (!canWrite) return
    const controller = new AbortController()
    void load(controller.signal)
    return () => controller.abort()
  }, [load, canWrite])

  /** Runs one change, says what happened and reads the list again. */
  const run = async (action: () => Promise<string | null>, fallback: string) => {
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

  const setActive = (w: WebhookDto) =>
    run(async () => {
      await (w.isActive ? webhooksApi.deactivate(w.key) : webhooksApi.activate(w.key))
      return w.isActive ? `${w.name} is switched off: events from now on are not sent.` : `${w.name} is on.`
    }, 'Could not change the webhook.')

  const test = (w: WebhookDto) =>
    run(async () => {
      await webhooksApi.test(w.key)
      return `A test message for ${w.name} is on its way. See Deliveries for the result.`
    }, 'Could not send a test message.')

  const replaceSecret = (w: WebhookDto) => {
    setReplacing(null)
    return run(async () => {
      setSecret({ name: w.name, value: (await webhooksApi.replaceSecret(w.key)).secret, replaced: true })
      return null
    }, 'Could not replace the secret.')
  }

  const endPrevious = (w: WebhookDto) =>
    run(async () => {
      await webhooksApi.endPreviousSecret(w.key)
      return `The old secret of ${w.name} no longer signs messages.`
    }, 'Could not end the old secret.')

  if (!canWrite) return <p className="px-5 py-4 text-ink-2">Webhooks are managed by an administrator.</p>

  return (
    <div className="px-5 py-4">
      <div className="mb-4 flex items-start justify-between gap-3">
        <p className="max-w-prose min-w-0 flex-1 text-[13px] text-ink-2">
          Tell other systems when a run succeeds, is rejected, fails or waits for a person. The message has the run&apos;s id, workflow, status and codes, never its data.
        </p>
        <Button variant="primary" onClick={() => setEditing('new')}>
          <Plus /> New webhook
        </Button>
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

      {state.kind === 'loading' && <p className="text-ink-3">Loading webhooks…</p>}
      {state.kind === 'error' && (
        <p role="alert" className="rounded-lg border border-err/30 bg-err-soft px-4 py-3 text-err">
          {state.message}
        </p>
      )}
      {state.kind === 'ready' && state.items.length === 0 && (
        <section className="rounded-lg border border-dashed border-line-strong bg-surface p-5">
          <h2 className="mb-1 text-[14.5px] font-semibold">No webhooks yet</h2>
          <p className="text-ink-2">Add the receiving system as an API connection with “Allow workflows to send” on, then add a webhook here.</p>
        </section>
      )}
      {state.kind === 'ready' && state.items.length > 0 && (
        <ul aria-label="Webhooks" className="divide-y divide-line overflow-hidden rounded-lg border border-line bg-surface">
          {state.items.map((w) => (
            <li key={w.key} className="px-3.5 py-3">
              <div className="flex flex-wrap items-center gap-2">
                <span className="text-[13.5px] font-medium">{w.name}</span>
                <span className="font-mono text-[12px] text-ink-3">{w.key}</span>
                {!w.isActive && <StatusPill tone="neutral">Off</StatusPill>}
                {w.isActive && w.failuresInRow > 0 && <StatusPill tone="err">Failing</StatusPill>}
                <span className="ml-auto flex flex-wrap gap-1">
                  <Button size="sm" aria-label={`Deliveries of ${w.name}`} onClick={() => setShowing(w)}>
                    Deliveries
                  </Button>
                  {w.isActive && (
                    <Button size="sm" aria-label={`Send test to ${w.name}`} onClick={() => void test(w)} disabled={busy}>
                      Send test
                    </Button>
                  )}
                  <Button size="sm" aria-label={`Edit ${w.name}`} onClick={() => setEditing(w)} disabled={busy}>
                    Edit
                  </Button>
                  <Button size="sm" aria-label={`Replace secret of ${w.name}`} onClick={() => setReplacing(w)} disabled={busy}>
                    Replace secret
                  </Button>
                  <Button size="sm" aria-label={`Switch ${w.isActive ? 'off' : 'on'} ${w.name}`} onClick={() => void setActive(w)} disabled={busy}>
                    {w.isActive ? 'Switch off' : 'Switch on'}
                  </Button>
                </span>
              </div>
              <p className="mt-1 text-[13px] text-ink-2">
                {w.events.map(eventLabel).join(', ')}
                {' · '}
                {w.allWorkflows ? 'all workflows' : w.workflows.map((f) => f.name).join(', ')}
              </p>
              <p className="mt-1 text-xs text-ink-3">
                Through {w.connection}, <span className="font-mono">{w.path}</span>
                {' · '}
                {w.lastDeliveredAt ? `last delivered ${formatDateTime(w.lastDeliveredAt)}` : 'nothing delivered yet'}
                {w.pending > 0 && ` · ${w.pending} waiting`}
              </p>
              {w.isActive && w.failuresInRow > 0 && w.problem && <p className="mt-1 text-[13px] text-err">{w.problem}</p>}
              {w.givenUp > 0 && (
                <p className="mt-1 text-[13px] text-warn">
                  {w.givenUp === 1 ? '1 message was' : `${w.givenUp} messages were`} given up in the last 30 days. You can send them again from Deliveries.
                </p>
              )}
              {w.previousSecretUntil && (
                <p className="mt-1 flex flex-wrap items-center gap-2 text-[13px] text-ink-2">
                  The old secret still signs until {formatDateTime(w.previousSecretUntil)}.
                  <Button size="sm" aria-label={`End the old secret of ${w.name} now`} onClick={() => void endPrevious(w)} disabled={busy}>
                    End it now
                  </Button>
                </p>
              )}
            </li>
          ))}
        </ul>
      )}

      {editing && (
        <WebhookDialog
          webhook={editing === 'new' ? null : editing}
          onClose={() => setEditing(null)}
          onSaved={(name, value) => {
            setEditing(null)
            setError(null)
            setStatus(`${name} is saved.`)
            if (value) setSecret({ name, value, replaced: false })
            void load()
          }}
        />
      )}
      {showing && (
        <DeliveriesDialog
          webhook={showing}
          onClose={() => {
            setShowing(null)
            void load()
          }}
        />
      )}
      {secret && <SecretDialog secret={secret} onClose={() => setSecret(null)} />}

      <Dialog
        open={replacing !== null}
        onOpenChange={(open) => !open && setReplacing(null)}
        title="Replace the signing secret"
        description={replacing && <>Make a new signing secret for “{replacing.name}”?</>}
        footer={
          <>
            <Button onClick={() => setReplacing(null)}>Cancel</Button>
            <Button variant="primary" onClick={() => replacing && void replaceSecret(replacing)}>
              Replace secret
            </Button>
          </>
        }
      >
        <p className="text-[13px] text-ink-2">
          For 24 hours messages are signed with both secrets, so the receiver can change over. If the old one leaked, end it at once from the list afterwards.
        </p>
      </Dialog>
    </div>
  )
}

function SecretDialog({ secret, onClose }: { secret: Secret; onClose: () => void }) {
  const [copied, setCopied] = useState<'yes' | 'blocked' | null>(null)
  const copy = () => {
    if (!navigator.clipboard) return setCopied('blocked')
    navigator.clipboard.writeText(secret.value).then(
      () => setCopied('yes'),
      () => setCopied('blocked'),
    )
  }
  return (
    <Dialog
      open
      onOpenChange={(open) => !open && onClose()}
      title={secret.replaced ? 'New signing secret' : 'Signing secret'}
      description={<>Give this to the people who run the system behind “{secret.name}”. It is shown only now.</>}
      footer={
        <Button variant="primary" onClick={onClose}>
          I have saved it
        </Button>
      }
    >
      <Field label="Secret" htmlFor="hook-secret" hint="The receiver uses it to check that a message comes from Verso (Standard Webhooks signature).">
        <div className="flex gap-2">
          <Input id="hook-secret" readOnly value={secret.value} className="font-mono text-[12px]" onFocus={(e) => e.target.select()} />
          <Button onClick={copy}>Copy</Button>
        </div>
      </Field>
      {copied && (
        <p role="status" className="mt-2 text-xs text-ink-2">
          {copied === 'yes' ? 'Copied.' : 'Could not copy. Select the secret and copy it yourself.'}
        </p>
      )}
    </Dialog>
  )
}

function WebhookDialog({ webhook, onClose, onSaved }: { webhook: WebhookDto | null; onClose: () => void; onSaved: (name: string, secret: string | null) => void }) {
  const [name, setName] = useState(webhook?.name ?? '')
  const [key, setKey] = useState(webhook?.key ?? '')
  const [keyTyped, setKeyTyped] = useState(false)
  const [connection, setConnection] = useState(webhook?.connection ?? '')
  const [path, setPath] = useState(webhook?.path ?? '/')
  const [events, setEvents] = useState<string[]>(webhook?.events ?? ['run.failed'])
  const [scope, setScope] = useState<Scope>(webhook && !webhook.allWorkflows ? 'chosen' : 'all')
  const [chosen, setChosen] = useState<string[]>(webhook?.workflows.map((w) => w.id) ?? [])
  const [errors, setErrors] = useState<Record<string, string>>({})
  const [busy, setBusy] = useState(false)

  const toggle = (list: string[], id: string, on: boolean) => (on ? [...list, id] : list.filter((x) => x !== id))

  const submit = async (e: React.FormEvent) => {
    e.preventDefault()
    setBusy(true)
    setErrors({})
    const body = { key, name, connection, path, events, workflowIds: scope === 'all' ? null : chosen }
    try {
      if (webhook) onSaved((await webhooksApi.update(webhook.key, body)).name, null)
      else {
        const created = await webhooksApi.create(body)
        onSaved(created.webhook.name, created.secret)
      }
    } catch (error) {
      const fields = error instanceof ApiError ? error.problem.errors : undefined
      if (error instanceof ApiError && error.code === 'webhook.key_taken') setErrors({ key: 'Another webhook already has this key.' })
      else if (fields) setErrors(Object.fromEntries(Object.entries(fields).map(([field, messages]) => [field, messages[0] ?? 'Not valid.'])))
      else setErrors({ form: messageOf(error, 'Could not save the webhook.') })
      setBusy(false)
    }
  }

  return (
    <Dialog
      open
      onOpenChange={(open) => !open && onClose()}
      title={webhook ? `Edit ${webhook.name}` : 'New webhook'}
      className="max-w-2xl"
      footer={
        <>
          <Button onClick={onClose}>Cancel</Button>
          <Button variant="primary" type="submit" form="webhook" disabled={busy}>
            Save webhook
          </Button>
        </>
      }
    >
      <form id="webhook" onSubmit={submit} className="flex flex-col gap-3.5" noValidate>
        <div className="grid gap-3.5 sm:grid-cols-2">
          <Field label="Name" htmlFor="hook-name" error={errors.name}>
            <Input
              id="hook-name"
              value={name}
              maxLength={100}
              autoFocus
              placeholder="Monitoring system"
              aria-invalid={!!errors.name}
              onChange={(e) => {
                setName(e.target.value)
                if (!webhook && !keyTyped) setKey(keyFrom(e.target.value))
              }}
            />
          </Field>
          <Field label="Key" htmlFor="hook-key" error={errors.key} hint={webhook ? "A key can't be changed." : 'It can’t be changed later.'}>
            <Input
              id="hook-key"
              value={key}
              maxLength={48}
              disabled={!!webhook}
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
        <Field label="API connection" htmlFor="hook-connection" error={errors.connection} hint="The receiving system: its address and sign-in.">
          <ApiConnectionSelect id="hook-connection" value={connection} onChange={setConnection} requiresSending aria-invalid={!!errors.connection} />
        </Field>
        <Field label="Path" htmlFor="hook-path" error={errors.path} hint="Added to the connection's address, such as /events/verso.">
          <Input id="hook-path" value={path} maxLength={500} spellCheck={false} className="font-mono text-[12.5px]" aria-invalid={!!errors.path} onChange={(e) => setPath(e.target.value)} />
        </Field>

        <fieldset>
          <legend className="mb-1.5 text-[12.5px] font-medium text-ink-2">Send when</legend>
          <div className="grid gap-1.5 sm:grid-cols-2">
            {EVENTS.map((e) => (
              <label key={e.id} className="flex items-center gap-2 text-[13px]">
                <input type="checkbox" className="size-4 accent-cyan" checked={events.includes(e.id)} onChange={(c) => setEvents(toggle(events, e.id, c.target.checked))} />
                {e.label}
              </label>
            ))}
          </div>
          {errors.events && <p className="mt-1 text-xs text-err">Choose at least one.</p>}
        </fieldset>

        <div>
          <Segmented<Scope>
            label="Which workflows"
            value={scope}
            onChange={setScope}
            options={[
              { value: 'all', label: 'All workflows' },
              { value: 'chosen', label: 'Chosen workflows' },
            ]}
          />
        </div>
        {scope === 'chosen' && <WorkflowChoices chosen={chosen} known={webhook?.workflows ?? []} onToggle={(id, on) => setChosen(toggle(chosen, id, on))} error={errors.workflowIds} />}
        {errors.form && (
          <p role="alert" className="text-[13px] text-err">
            {errors.form}
          </p>
        )}
      </form>
    </Dialog>
  )
}

/** The active workflows, plus those already chosen (one may have been deactivated since). Read page by page: the API gives at most 100 at once. */
function WorkflowChoices({
  chosen,
  known,
  onToggle,
  error,
}: {
  chosen: string[]
  known: { id: string; name: string }[]
  onToggle: (id: string, on: boolean) => void
  error?: string
}) {
  const [active, setActive] = useState<Pick<WorkflowSummaryDto, 'id' | 'name'>[] | null>(null)
  const [failed, setFailed] = useState(false)
  const [filter, setFilter] = useState('')
  useEffect(() => {
    const controller = new AbortController()
    const read = async () => {
      const all: WorkflowSummaryDto[] = []
      for (let page = 1; ; page++) {
        const result = await workflowsApi.list(page, 100, controller.signal)
        all.push(...result.items)
        if (result.items.length === 0 || all.length >= result.total) return all
      }
    }
    read()
      .then(setActive)
      .catch(() => {
        if (!controller.signal.aborted) setFailed(true)
      })
    return () => controller.abort()
  }, [])

  const list = [...(active ?? []), ...known.filter((k) => active !== null && !active.some((a) => a.id === k.id))]
  const shown = list.filter((w) => w.name.toLowerCase().includes(filter.trim().toLowerCase()))
  return (
    <div role="group" aria-label="Workflows" className="rounded-lg border border-line p-2.5">
      {active === null && !failed && <p className="text-[13px] text-ink-3">Loading workflows…</p>}
      {failed && (
        <p role="alert" className="text-[13px] text-err">
          The workflows could not be loaded.
        </p>
      )}
      {list.length > 8 && <Input aria-label="Find a workflow" placeholder="Find a workflow" value={filter} onChange={(e) => setFilter(e.target.value)} className="mb-2" />}
      <div className="flex max-h-52 flex-col gap-1.5 overflow-auto">
        {shown.map((w) => (
          <label key={w.id} className="flex items-center gap-2 text-[13px]">
            <input type="checkbox" className="size-4 accent-cyan" checked={chosen.includes(w.id)} onChange={(e) => onToggle(w.id, e.target.checked)} />
            {w.name}
          </label>
        ))}
      </div>
      {active !== null && list.length === 0 && <p className="text-[13px] text-ink-3">There are no workflows yet.</p>}
      {error && <p className="mt-1 text-xs text-err">{error}</p>}
    </div>
  )
}

const STATES: Record<string, { label: string; tone: PillTone }> = {
  Pending: { label: 'Waiting', tone: 'run' },
  Delivered: { label: 'Delivered', tone: 'ok' },
  GivenUp: { label: 'Given up', tone: 'err' },
}

function DeliveriesDialog({ webhook, onClose }: { webhook: WebhookDto; onClose: () => void }) {
  const [page, setPage] = useState(1)
  const [result, setResult] = useState<PageResultOfWebhookDeliveryDto | null>(null)
  const [error, setError] = useState<string | null>(null)
  const [busy, setBusy] = useState(false)

  const load = useCallback(
    async (signal?: AbortSignal) => {
      try {
        setResult(await webhooksApi.deliveries(webhook.key, page, signal))
        setError(null)
      } catch (e) {
        if (e instanceof DOMException && e.name === 'AbortError') return
        setError(messageOf(e, 'Could not load the deliveries.'))
      }
    },
    [webhook.key, page],
  )

  useEffect(() => {
    const controller = new AbortController()
    void load(controller.signal)
    return () => controller.abort()
  }, [load])

  const resend = async (id: string) => {
    setBusy(true)
    try {
      await webhooksApi.resend(webhook.key, id)
      await load()
    } catch (e) {
      setError(messageOf(e, 'Could not send the message again.'))
    } finally {
      setBusy(false)
    }
  }

  const pages = result ? Math.max(1, Math.ceil(result.total / result.pageSize)) : 1
  return (
    <Dialog
      open
      onOpenChange={(open) => !open && onClose()}
      title={`Deliveries of ${webhook.name}`}
      description="Messages of the last 30 days, newest first."
      className="max-w-3xl"
      footer={
        <>
          {pages > 1 && (
            <span className="mr-auto flex items-center gap-2 text-[13px] text-ink-2">
              <Button size="sm" onClick={() => setPage(page - 1)} disabled={page === 1}>
                Newer
              </Button>
              Page {page} of {pages}
              <Button size="sm" onClick={() => setPage(page + 1)} disabled={page >= pages}>
                Older
              </Button>
            </span>
          )}
          <Button onClick={() => void load()}>Refresh</Button>
          <Button variant="primary" onClick={onClose}>
            Close
          </Button>
        </>
      }
    >
      {error && (
        <p role="alert" className="mb-2 text-[13px] text-err">
          {error}
        </p>
      )}
      {!result && !error && <p className="text-ink-3">Loading deliveries…</p>}
      {result?.items.length === 0 && <p className="text-[13px] text-ink-2">Nothing has been sent yet.</p>}
      {result && result.items.length > 0 && (
        <ul aria-label="Deliveries" className="max-h-[55vh] divide-y divide-line overflow-auto rounded-lg border border-line">
          {result.items.map((d) => {
            const state = STATES[d.state] ?? { label: d.state, tone: 'neutral' as const }
            return (
              <li key={d.id} className="px-3 py-2.5 text-[13px]">
                <div className="flex flex-wrap items-center gap-2">
                  <StatusPill tone={state.tone}>{state.label}</StatusPill>
                  <span className="font-medium">{eventLabel(d.event)}</span>
                  {d.executionId && (
                    <span className="text-ink-2">
                      {d.workflowKey}, run <span className="font-mono text-[12px]">{shortId(d.executionId)}</span>
                    </span>
                  )}
                  {d.state !== 'Pending' && webhook.isActive && (
                    <Button size="sm" className="ml-auto" aria-label={`Send again: ${eventLabel(d.event)}, ${formatDateTime(d.createdAt)}`} onClick={() => void resend(d.id)} disabled={busy}>
                      Send again
                    </Button>
                  )}
                </div>
                <p className="mt-0.5 text-xs text-ink-3">
                  {formatDateTime(d.createdAt)}
                  {d.attempts > 0 && ` · ${d.attempts === 1 ? '1 attempt' : `${d.attempts} attempts`}`}
                  {d.httpStatus != null && ` · HTTP ${d.httpStatus}`}
                  {d.durationMs != null && ` · ${formatDuration(d.durationMs)}`}
                  {d.nextAttemptAt && d.attempts > 0 && ` · next attempt ${formatDateTime(d.nextAttemptAt)}`}
                </p>
                {d.problem && <p className="mt-0.5 text-err">{d.problem}</p>}
              </li>
            )
          })}
        </ul>
      )}
    </Dialog>
  )
}
