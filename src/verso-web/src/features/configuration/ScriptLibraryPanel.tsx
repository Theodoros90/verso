import { FileCode2, Plus, Trash2 } from 'lucide-react'
import { useEffect, useRef, useState } from 'react'

import { usePermissions } from '@/app/AuthGate'
import { Button } from '@/components/ui/button'
import { Dialog } from '@/components/ui/dialog'
import { Field, Input, Textarea } from '@/components/ui/form'
import { ApiError } from '@/lib/api/client'
import type { ScriptFileDto, ScriptLibraryDto } from '@/lib/api/generated'
import { declaredFunctions, forgetSharedFunctionNames, scriptLibraryApi } from '@/lib/api/scriptLibrary'
import { cn } from '@/lib/utils'

type State = { kind: 'loading' } | { kind: 'error'; message: string } | { kind: 'ready'; library: ScriptLibraryDto }

/** A file being edited; `id` only keys the list on screen. */
type Draft = { id: number; name: string; script: string }

// The API's limits (ScriptLimits, ADR 0054).
const MAX = 50_000
const MAX_FILES = 20
const MAX_NAME = 60

const PLACEHOLDER = `// Functions every Run JavaScript rule can call, for example:
function riskBand(amount) {
  return amount > 10000 ? 'High' : amount > 1000 ? 'Medium' : 'Low';
}`

const workflows = (n: number) => (n === 1 ? '1 workflow' : `${n} workflows`)
const functionCount = (n: number) => (n === 1 ? '1 function' : `${n} functions`)

let nextId = 1
const toDrafts = (files: ScriptFileDto[]): Draft[] => files.map((f) => ({ id: nextId++, name: f.name, script: f.script }))
const same = (drafts: Draft[], files: ScriptFileDto[]) =>
  drafts.length === files.length && drafts.every((d, i) => d.name.trim() === files[i]!.name && d.script === files[i]!.script)

/** A name no other file has: "Functions", then "Functions 2", "Functions 3"… */
function freeName(drafts: Draft[]): string {
  const taken = new Set(drafts.map((d) => d.name.trim().toLowerCase()))
  for (let n = 1; ; n++) {
    const name = n === 1 ? 'Functions' : `Functions ${n}`
    if (!taken.has(name.toLowerCase())) return name
  }
}

/** The problem's messages: one per file name (`files[i].name`), and one for the whole set. */
function problemOf(error: unknown, fallback: string): { message: string; names: Record<number, string> } {
  if (!(error instanceof ApiError)) return { message: error instanceof Error ? error.message : fallback, names: {} }
  const names: Record<number, string> = {}
  for (const [key, messages] of Object.entries(error.problem.errors ?? {})) {
    const m = /^files\[(\d+)\]\.name$/.exec(key)
    if (m && messages[0]) names[Number(m[1])] = messages[0]
  }
  const message =
    error.problem.errors?.files?.[0] ?? (Object.keys(names).length > 0 ? 'Check the names of the files.' : (error.problem.detail ?? error.message))
  return { message, names }
}

/**
 * JavaScript functions tab of the Configuration drawer (ADR 0051): JavaScript that every Transform data Run JavaScript rule can call, kept as
 * several named files (ADR 0054) that all run, in their order, before each rule. A workflow keeps the functions in force when it is published;
 * "Publish again" brings the current ones to the workflows still on another revision. Everyone can read them; only administrators save and republish.
 */
export function ScriptLibraryPanel() {
  const canWrite = usePermissions().administer
  const [state, setState] = useState<State>({ kind: 'loading' })
  const [drafts, setDrafts] = useState<Draft[]>([])
  const [selected, setSelected] = useState(0)
  const [error, setError] = useState<string | null>(null)
  const [nameErrors, setNameErrors] = useState<Record<number, string>>({})
  const [status, setStatus] = useState<string | null>(null)
  const [busy, setBusy] = useState(false)
  const [confirming, setConfirming] = useState(false)
  const nameRef = useRef<HTMLInputElement>(null)

  const show = (library: ScriptLibraryDto) => {
    setDrafts(toDrafts(library.files))
    setSelected((s) => Math.min(s, Math.max(library.files.length - 1, 0)))
    setNameErrors({})
    setState({ kind: 'ready', library })
  }

  const load = (signal?: AbortSignal) =>
    scriptLibraryApi
      .get(signal)
      .then((library) => {
        // An API older than ADR 0054 answers { script } without files: say so rather than offer a Save it would read as "no functions".
        if (!Array.isArray(library?.files)) {
          setState({ kind: 'error', message: 'The API is an older version than this page and has no function files. Restart the API (and the Worker) with the current build.' })
          return
        }
        show(library)
      })
      .catch((e: unknown) => {
        if (e instanceof DOMException && e.name === 'AbortError') return
        setState({ kind: 'error', message: e instanceof Error ? e.message : 'Could not load the JavaScript functions.' })
      })

  useEffect(() => {
    const controller = new AbortController()
    void load(controller.signal)
    return () => controller.abort()
  }, [])

  if (state.kind === 'loading') return <p className="px-5 py-4 text-ink-3">Loading JavaScript functions…</p>
  if (state.kind === 'error')
    return (
      <p role="alert" className="m-5 rounded-lg border border-err/30 bg-err-soft px-4 py-3 text-err">
        {state.message}
      </p>
    )

  const { library } = state
  const changed = !same(drafts, library.files)
  const total = drafts.reduce((n, d) => n + d.script.length, 0)
  const current = drafts[selected]
  const functions = current ? declaredFunctions(current.script) : []

  const edit = (patch: Partial<Draft>) => {
    setDrafts((ds) => ds.map((d, i) => (i === selected ? { ...d, ...patch } : d)))
    setStatus(null)
    if (patch.name !== undefined) setNameErrors(({ [selected]: _, ...rest }) => rest)
  }

  const add = () => {
    setDrafts((ds) => [...ds, { id: nextId++, name: freeName(ds), script: '' }])
    setSelected(drafts.length)
    setStatus(null)
    setNameErrors({})
    requestAnimationFrame(() => nameRef.current?.select())
  }

  const remove = () => {
    setDrafts((ds) => ds.filter((_, i) => i !== selected))
    setSelected((s) => Math.max(0, Math.min(s, drafts.length - 2)))
    setStatus(null)
    setNameErrors({})
  }

  const save = async (e: React.FormEvent) => {
    e.preventDefault()
    setBusy(true)
    setError(null)
    setNameErrors({})
    setStatus(null)
    try {
      const saved = await scriptLibraryApi.update({ files: drafts.map((d) => ({ name: d.name.trim(), script: d.script })), revision: library.revision })
      forgetSharedFunctionNames()
      show(saved)
      setStatus(
        saved.outdated > 0
          ? `Saved as revision ${saved.revision}. Workflows published from now on use it; ${workflows(saved.outdated)} still use another revision.`
          : `Saved as revision ${saved.revision}. Workflows published from now on use it.`,
      )
    } catch (err) {
      const problem = problemOf(err, 'Could not save the JavaScript functions.')
      setError(problem.message)
      setNameErrors(problem.names)
      const first = Object.keys(problem.names).map(Number).sort((a, b) => a - b)[0]
      if (first !== undefined) setSelected(first)
    } finally {
      setBusy(false)
    }
  }

  const republish = async () => {
    setBusy(true)
    setError(null)
    try {
      const done = await scriptLibraryApi.republish()
      setConfirming(false)
      setStatus(
        done.workflows.length === 0
          ? 'Every workflow already uses this revision.'
          : `Published again: ${done.workflows.map((w) => `${w.name} (version ${w.versionNumber})`).join(', ')}.`,
      )
      await load()
    } catch (err) {
      setConfirming(false)
      setError(problemOf(err, 'Could not publish the workflows again.').message)
    } finally {
      setBusy(false)
    }
  }

  return (
    <form onSubmit={save} noValidate className="flex flex-col gap-4 px-5 py-4">
      <p className="max-w-prose text-[13px] text-ink-2">
        JavaScript that every Run JavaScript rule of Transform data can call, such as <code>riskBand(data.amount)</code>. Keep it in as many files as you like: all
        of them run in the Worker, in this order, before each rule, with the rule's limits (no files, network or timers; at most 2 seconds), and can use each
        other's functions. A workflow keeps the functions in force when it is published: a change here applies to workflows published after you save, or that you
        publish again below. Try a change with Test run in the workflow designer.
      </p>

      <p className="-mt-2 text-xs text-ink-3">
        {library.revision === 0
          ? 'Nothing saved yet.'
          : `Revision ${library.revision}, saved by ${library.updatedBy ?? 'unknown'}${library.updatedAt ? ` on ${new Date(library.updatedAt).toLocaleString()}` : ''}.`}
      </p>

      <div className="flex min-h-[340px] gap-4">
        <div className="flex w-48 flex-none flex-col gap-1">
          <ul aria-label="Function files" className="flex flex-col gap-1">
            {drafts.map((d, i) => {
              const count = declaredFunctions(d.script).length
              return (
                <li key={d.id}>
                  <button
                    type="button"
                    aria-current={i === selected ? 'true' : undefined}
                    onClick={() => setSelected(i)}
                    className={cn(
                      'flex w-full items-start gap-2 rounded-[7px] px-2.5 py-2 text-left text-[13px] text-ink-2 hover:bg-surface-2 hover:text-ink',
                      i === selected && 'bg-cyan-soft text-cyan-strong hover:bg-cyan-soft hover:text-cyan-strong',
                      nameErrors[i] && 'text-err',
                    )}
                  >
                    <FileCode2 className="mt-0.5 size-4 flex-none" aria-hidden />
                    <span className="min-w-0">
                      <span className="block truncate font-medium">{d.name.trim() || 'Untitled'}</span>
                      <span className="block text-xs text-ink-3">{functionCount(count)}</span>
                    </span>
                  </button>
                </li>
              )
            })}
          </ul>
          {drafts.length === 0 && <p className="px-2.5 py-2 text-[13px] text-ink-3">No shared functions yet.</p>}
          {canWrite && (
            <Button type="button" className="mt-1 justify-start" onClick={add} disabled={busy || drafts.length >= MAX_FILES}>
              <Plus className="size-4" aria-hidden /> Add file
            </Button>
          )}
          {canWrite && drafts.length >= MAX_FILES && <p className="px-1 text-xs text-ink-3">At most {MAX_FILES} files.</p>}
        </div>

        {current ? (
          <div className="flex min-w-0 flex-1 flex-col gap-3">
            <div className="flex items-end gap-2">
              <div className="flex-1">
                <Field label="File name" htmlFor="script-file-name" error={nameErrors[selected]}>
                  <Input
                    id="script-file-name"
                    ref={nameRef}
                    value={current.name}
                    maxLength={MAX_NAME}
                    readOnly={!canWrite}
                    onChange={(e) => edit({ name: e.target.value })}
                  />
                </Field>
              </div>
              {canWrite && (
                <Button type="button" variant="ghost" onClick={remove} disabled={busy} aria-label={`Remove ${current.name.trim() || 'this file'}`}>
                  <Trash2 className="size-4" aria-hidden /> Remove
                </Button>
              )}
            </div>
            <Field label="JavaScript functions" htmlFor="script-library">
              <Textarea
                id="script-library"
                value={current.script}
                rows={16}
                spellCheck={false}
                readOnly={!canWrite}
                placeholder={PLACEHOLDER}
                className="font-mono text-[12px]"
                onChange={(e) => edit({ script: e.target.value })}
              />
            </Field>
            <div className="-mt-2 flex items-start justify-between gap-3 text-xs text-ink-3">
              <span aria-label="Functions">{functions.length > 0 ? `Functions: ${functions.join(', ')}` : 'No functions declared yet.'}</span>
              <span className={cn('flex-none tabular-nums', total > MAX && 'text-err')} title="All files together">
                {total.toLocaleString()} / {MAX.toLocaleString()}
              </span>
            </div>
          </div>
        ) : (
          <div className="flex flex-1 items-center justify-center rounded-lg border border-dashed border-line px-6 text-center text-[13px] text-ink-3">
            {canWrite ? 'Add a file to write functions every Run JavaScript rule can call.' : 'No shared functions yet.'}
          </div>
        )}
      </div>

      <section className="rounded-lg border border-line bg-surface px-4 py-3 text-[13px]">
        <p>
          {library.workflows === 0
            ? 'No published workflow has a Run JavaScript rule yet.'
            : `${workflows(library.workflows)} with a Run JavaScript rule; ${library.outdated === 0 ? 'all use this revision' : `${library.outdated} on another revision`}.`}
        </p>
        {canWrite && library.outdated > 0 && (
          <Button type="button" className="mt-2" onClick={() => setConfirming(true)} disabled={busy || changed}>
            Publish {workflows(library.outdated)} with these functions
          </Button>
        )}
        {canWrite && library.outdated > 0 && changed && <p className="mt-1 text-xs text-ink-3">Save your change first.</p>}
      </section>

      {error && (
        <p role="alert" className="text-[13px] text-err">
          {error}
        </p>
      )}

      {canWrite ? (
        <div className="flex items-center gap-3">
          <Button variant="primary" type="submit" disabled={busy || !changed || total > MAX}>
            Save functions
          </Button>
          {status && (
            <span role="status" className="text-[13px] text-ok">
              {status}
            </span>
          )}
        </div>
      ) : (
        <p className="text-[13px] text-ink-3">Only administrators can change the JavaScript functions.</p>
      )}

      <Dialog
        open={confirming}
        onOpenChange={(open) => !open && setConfirming(false)}
        title="Publish with these functions"
        description={<>Publish the {workflows(library.outdated)} that use another revision again, with revision {library.revision}?</>}
        footer={
          <>
            <Button onClick={() => setConfirming(false)}>Cancel</Button>
            <Button variant="primary" onClick={() => void republish()} disabled={busy}>
              Publish
            </Button>
          </>
        }
      >
        <p className="text-[13px] text-ink-2">
          Each becomes a new version with the same steps and formats; drafts are left as they are. New runs use the new version. If a function changed what it
          returns, the documents those workflows make change too.
        </p>
      </Dialog>
    </form>
  )
}
