import { Plus } from 'lucide-react'
import { useCallback, useEffect, useState } from 'react'

import { usePermissions } from '@/app/AuthGate'
import { StatusPill } from '@/components/StatusPill'
import { Button } from '@/components/ui/button'
import { Dialog } from '@/components/ui/dialog'
import { Field, Input, Segmented, Textarea } from '@/components/ui/form'
import { DatabaseConnectionSelect } from '@/features/workflows/designer/DatabaseConnectionSelect'
import { ApiError } from '@/lib/api/client'
import { databaseCommandsApi } from '@/lib/api/databaseCommands'
import type { DatabaseCommandDto } from '@/lib/api/generated'

type ListState = { kind: 'loading' } | { kind: 'error'; message: string } | { kind: 'ready'; items: DatabaseCommandDto[] }
type Kind = 'query' | 'procedure'

const MAX_SQL = 4000
const workflows = (n: number) => (n === 1 ? '1 workflow' : `${n} workflows`)
const messageOf = (error: unknown, fallback: string) => (error instanceof ApiError ? (error.problem.detail ?? error.message) : error instanceof Error ? error.message : fallback)

/** A key suggested from the name: "Customer by id" → "customer-by-id". */
const keyFrom = (name: string) =>
  name
    .toLowerCase()
    .replace(/[^a-z0-9]+/g, '-')
    .replace(/^[^a-z]+|-+$/g, '')
    .slice(0, 48)

/**
 * Database commands tab of the Configuration drawer (ADR 0052): queries and stored procedures kept once and used by the Run command step of any workflow.
 * They only read. A workflow keeps the command it was published with; "Publish" brings the current one to the workflows on an older copy. Everyone can read
 * the list; only administrators change it.
 */
export function DatabaseCommandsPanel() {
  const canWrite = usePermissions().administer
  const [state, setState] = useState<ListState>({ kind: 'loading' })
  const [editing, setEditing] = useState<DatabaseCommandDto | 'new' | null>(null)
  const [republishing, setRepublishing] = useState<DatabaseCommandDto | null>(null)
  const [status, setStatus] = useState<string | null>(null)
  const [error, setError] = useState<string | null>(null)
  const [busy, setBusy] = useState(false)

  const load = useCallback(async (signal?: AbortSignal) => {
    try {
      setState({ kind: 'ready', items: await databaseCommandsApi.list(signal) })
    } catch (e) {
      if (e instanceof DOMException && e.name === 'AbortError') return
      setState({ kind: 'error', message: messageOf(e, 'Could not load the database commands.') })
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

  const setActive = (c: DatabaseCommandDto) =>
    run(async () => {
      await (c.isActive ? databaseCommandsApi.deactivate(c.key) : databaseCommandsApi.activate(c.key))
      return c.isActive ? `${c.name} is deactivated: it can't be published in a workflow. Workflows already published with it keep running.` : `${c.name} is active.`
    }, 'Could not change the command.')

  const republish = (c: DatabaseCommandDto) => {
    setRepublishing(null)
    return run(async () => {
      const done = await databaseCommandsApi.republish(c.key)
      const published = done.workflows.length > 0 ? `Published again: ${done.workflows.map((w) => `${w.name} (version ${w.versionNumber})`).join(', ')}.` : 'No workflow was published again.'
      return done.skipped.length > 0
        ? `${published} Left as they are, because their Run command step doesn't give the values the command needs now: ${done.skipped.map((w) => w.name).join(', ')}.`
        : published
    }, 'Could not publish the workflows again.')
  }

  return (
    <div className="px-5 py-4">
      <div className="mb-4 flex items-start justify-between gap-3">
        <p className="max-w-prose min-w-0 flex-1 text-[13px] text-ink-2">
          Queries and stored procedures set up once, for use in any workflow with the Run command step. They only read data. A workflow keeps the command as it was
          when the workflow was published.
        </p>
        {canWrite && (
          <Button variant="primary" onClick={() => setEditing('new')}>
            <Plus /> New command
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

      {state.kind === 'loading' && <p className="text-ink-3">Loading database commands…</p>}
      {state.kind === 'error' && (
        <p role="alert" className="rounded-lg border border-err/30 bg-err-soft px-4 py-3 text-err">
          {state.message}
        </p>
      )}
      {state.kind === 'ready' && state.items.length === 0 && (
        <section className="rounded-lg border border-dashed border-line-strong bg-surface p-5">
          <h2 className="mb-1 text-[14.5px] font-semibold">No database commands yet</h2>
          <p className="text-ink-2">{canWrite ? 'Add one to use the same query or stored procedure in several workflows.' : 'An administrator can add them here.'}</p>
        </section>
      )}
      {state.kind === 'ready' && state.items.length > 0 && (
        <ul aria-label="Database commands" className="divide-y divide-line overflow-hidden rounded-lg border border-line bg-surface">
          {state.items.map((c) => (
            <li key={c.key} className="px-3.5 py-3">
              <div className="flex flex-wrap items-center gap-2">
                <span className="text-[13.5px] font-medium">{c.name}</span>
                <span className="font-mono text-[12px] text-ink-3">{c.key}</span>
                {!c.isActive && <StatusPill tone="neutral">Inactive</StatusPill>}
                {canWrite && (
                  <span className="ml-auto flex gap-1">
                    <Button size="sm" aria-label={`Edit ${c.name}`} onClick={() => setEditing(c)} disabled={busy}>
                      Edit
                    </Button>
                    <Button size="sm" aria-label={`${c.isActive ? 'Deactivate' : 'Activate'} ${c.name}`} onClick={() => void setActive(c)} disabled={busy}>
                      {c.isActive ? 'Deactivate' : 'Activate'}
                    </Button>
                  </span>
                )}
              </div>
              {c.description && <p className="mt-0.5 text-[13px] text-ink-2">{c.description}</p>}
              <p className="mt-1 line-clamp-2 font-mono text-[12px] break-words text-ink-2">{c.text}</p>
              <p className="mt-1 text-xs text-ink-3">
                {c.kind === 'procedure' ? 'Stored procedure' : 'Query'} on {c.connection}
                {' · '}
                {c.parameters.length > 0 ? `needs ${c.parameters.join(', ')}` : 'needs no values'}
                {' · '}
                {c.workflows === 0 ? 'not used yet' : `used by ${workflows(c.workflows)}`}
                {c.outdated > 0 && `, ${c.outdated} with an older copy`}
              </p>
              {canWrite && c.outdated > 0 && c.isActive && (
                <Button size="sm" className="mt-2" onClick={() => setRepublishing(c)} disabled={busy}>
                  Publish {workflows(c.outdated)} with the current {c.name}
                </Button>
              )}
            </li>
          ))}
        </ul>
      )}

      {editing && (
        <CommandDialog
          command={editing === 'new' ? null : editing}
          onClose={() => setEditing(null)}
          onSaved={(saved) => {
            setEditing(null)
            setError(null)
            setStatus(
              saved.outdated > 0
                ? `${saved.name} is saved. Workflows published from now on use it; ${workflows(saved.outdated)} still ${saved.outdated === 1 ? 'has' : 'have'} an older copy.`
                : `${saved.name} is saved.`,
            )
            void load()
          }}
        />
      )}

      <Dialog
        open={republishing !== null}
        onOpenChange={(open) => !open && setRepublishing(null)}
        title="Publish with the current command"
        description={republishing && <>Publish the {workflows(republishing.outdated)} that {republishing.outdated === 1 ? 'has' : 'have'} an older copy of “{republishing.name}” again?</>}
        footer={
          <>
            <Button onClick={() => setRepublishing(null)}>Cancel</Button>
            <Button variant="primary" onClick={() => republishing && void republish(republishing)}>
              Publish
            </Button>
          </>
        }
      >
        <p className="text-[13px] text-ink-2">
          Each becomes a new version with the same steps; drafts are left as they are. New runs use the new version. If the command returns other columns now, the
          documents those workflows make change too.
        </p>
      </Dialog>
    </div>
  )
}

function CommandDialog({ command, onClose, onSaved }: { command: DatabaseCommandDto | null; onClose: () => void; onSaved: (saved: DatabaseCommandDto) => void }) {
  const [name, setName] = useState(command?.name ?? '')
  const [key, setKey] = useState(command?.key ?? '')
  const [keyTyped, setKeyTyped] = useState(false)
  const [description, setDescription] = useState(command?.description ?? '')
  const [connection, setConnection] = useState(command?.connection ?? '')
  const [kind, setKind] = useState<Kind>(command?.kind === 'procedure' ? 'procedure' : 'query')
  const [sql, setSql] = useState(command?.kind === 'query' ? command.text : '')
  const [procedure, setProcedure] = useState(command?.kind === 'procedure' ? command.text : '')
  const [parameters, setParameters] = useState(command?.kind === 'procedure' ? command.parameters.join(', ') : '')
  const [maxRows, setMaxRows] = useState(String(command?.maxRows ?? 1))
  const [timeLimit, setTimeLimit] = useState(String(command?.timeoutSeconds ?? 15))
  const [errors, setErrors] = useState<Record<string, string>>({})
  const [busy, setBusy] = useState(false)

  const submit = async (e: React.FormEvent) => {
    e.preventDefault()
    setBusy(true)
    setErrors({})
    const body = {
      key,
      name,
      description,
      connection,
      kind,
      text: kind === 'query' ? sql : procedure,
      parameters: kind === 'query' ? null : parameters.split(/[\s,]+/).filter(Boolean),
      maxRows: Math.trunc(Number(maxRows)), // an empty field is 0, which the server refuses with the allowed range
      timeoutSeconds: Math.trunc(Number(timeLimit)),
      revision: command?.revision ?? null,
    }
    try {
      onSaved(await (command ? databaseCommandsApi.update(command.key, body) : databaseCommandsApi.create(body)))
    } catch (error) {
      const fields = error instanceof ApiError ? error.problem.errors : undefined
      if (error instanceof ApiError && error.code === 'database_command.key_taken') setErrors({ key: 'Another command already has this key.' })
      else if (fields) setErrors(Object.fromEntries(Object.entries(fields).map(([field, messages]) => [field, messages[0] ?? 'Not valid.'])))
      else setErrors({ form: messageOf(error, 'Could not save the command.') })
      setBusy(false)
    }
  }

  return (
    <Dialog
      open
      onOpenChange={(open) => !open && onClose()}
      title={command ? `Edit ${command.name}` : 'New database command'}
      className="max-w-2xl"
      footer={
        <>
          <Button onClick={onClose}>Cancel</Button>
          <Button variant="primary" type="submit" form="database-command" disabled={busy}>
            Save command
          </Button>
        </>
      }
    >
      <form id="database-command" onSubmit={submit} className="flex flex-col gap-3.5" noValidate>
        <div className="grid gap-3.5 sm:grid-cols-2">
          <Field label="Name" htmlFor="cmd-name" error={errors.name}>
            <Input
              id="cmd-name"
              value={name}
              maxLength={100}
              autoFocus
              placeholder="Customer by id"
              aria-invalid={!!errors.name}
              onChange={(e) => {
                setName(e.target.value)
                if (!command && !keyTyped) setKey(keyFrom(e.target.value))
              }}
            />
          </Field>
          <Field label="Key" htmlFor="cmd-key" error={errors.key} hint={command ? "A key can't be changed." : 'Workflows refer to the command by this key. It can’t be changed later.'}>
            <Input
              id="cmd-key"
              value={key}
              maxLength={48}
              disabled={!!command}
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
        <Field label="Description (optional)" htmlFor="cmd-description" error={errors.description}>
          <Input id="cmd-description" value={description} maxLength={500} aria-invalid={!!errors.description} onChange={(e) => setDescription(e.target.value)} />
        </Field>

        <div>
          <Segmented<Kind>
            label="What it runs"
            value={kind}
            onChange={setKind}
            options={[
              { value: 'query', label: 'Query' },
              { value: 'procedure', label: 'Stored procedure' },
            ]}
          />
        </div>
        <Field label="Database connection" htmlFor="cmd-connection" error={errors.connection}>
          <DatabaseConnectionSelect id="cmd-connection" value={connection} onChange={setConnection} requiresProcedures={kind === 'procedure'} aria-invalid={!!errors.connection} />
        </Field>

        {kind === 'query' ? (
          <Field
            label="SQL (one SELECT)"
            htmlFor="cmd-sql"
            error={errors.text}
            hint="Write the values a workflow gives as @name, such as WHERE id = @customerId. The connection's login should be read-only."
          >
            <Textarea
              id="cmd-sql"
              value={sql}
              rows={7}
              maxLength={MAX_SQL}
              spellCheck={false}
              placeholder="SELECT name, iban FROM customers WHERE id = @customerId"
              className="font-mono text-[12px]"
              aria-invalid={!!errors.text}
              onChange={(e) => setSql(e.target.value)}
            />
          </Field>
        ) : (
          <>
            <Field
              label="Procedure"
              htmlFor="cmd-procedure"
              error={errors.text}
              hint="Its name, such as dbo.GetCustomer. Choose one that only reads: changes in the database are undone after the call."
            >
              <Input
                id="cmd-procedure"
                value={procedure}
                maxLength={257}
                spellCheck={false}
                className="font-mono text-[12.5px]"
                aria-invalid={!!errors.text}
                onChange={(e) => setProcedure(e.target.value)}
              />
            </Field>
            <Field label="Parameters" htmlFor="cmd-parameters" error={errors.parameters} hint="The names of the values a workflow gives, separated by commas, such as customerId, branch.">
              <Input
                id="cmd-parameters"
                value={parameters}
                spellCheck={false}
                className="font-mono text-[12.5px]"
                aria-invalid={!!errors.parameters}
                onChange={(e) => setParameters(e.target.value)}
              />
            </Field>
          </>
        )}

        <div className="grid gap-3.5 sm:grid-cols-2">
          <Field label="Most rows to read" htmlFor="cmd-rows" error={errors.maxRows} hint="1 to 100.">
            <Input id="cmd-rows" type="number" min={1} max={100} value={maxRows} aria-invalid={!!errors.maxRows} onChange={(e) => setMaxRows(e.target.value)} />
          </Field>
          <Field label="Time limit (seconds)" htmlFor="cmd-timeout" error={errors.timeoutSeconds} hint="1 to 60.">
            <Input id="cmd-timeout" type="number" min={1} max={60} value={timeLimit} aria-invalid={!!errors.timeoutSeconds} onChange={(e) => setTimeLimit(e.target.value)} />
          </Field>
        </div>
        {(errors.form ?? errors.kind ?? errors.revision) && (
          <p role="alert" className="text-[13px] text-err">
            {errors.form ?? errors.kind ?? errors.revision}
          </p>
        )}
      </form>
    </Dialog>
  )
}
