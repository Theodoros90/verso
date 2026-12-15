import { useEffect, useState } from 'react'

import { usePermissions } from '@/app/AuthGate'
import { Button } from '@/components/ui/button'
import { Dialog } from '@/components/ui/dialog'
import { Field, Textarea } from '@/components/ui/form'
import { ApiError } from '@/lib/api/client'
import type { ScriptLibraryDto } from '@/lib/api/generated'
import { declaredFunctions, forgetSharedFunctionNames, scriptLibraryApi } from '@/lib/api/scriptLibrary'

type State = { kind: 'loading' } | { kind: 'error'; message: string } | { kind: 'ready'; library: ScriptLibraryDto }

const MAX = 50_000

const PLACEHOLDER = `// Functions every Run JavaScript rule can call, for example:
function riskBand(amount) {
  return amount > 10000 ? 'High' : amount > 1000 ? 'Medium' : 'Low';
}`

const workflows = (n: number) => (n === 1 ? '1 workflow' : `${n} workflows`)

function messageOf(error: unknown, fallback: string): string {
  if (error instanceof ApiError) return error.problem.errors?.script?.[0] ?? error.problem.detail ?? error.message
  return error instanceof Error ? error.message : fallback
}

/**
 * JavaScript functions tab of the Configuration drawer (ADR 0051): one library of JavaScript that every Transform data Run JavaScript rule can
 * call. A workflow keeps the functions in force when it is published; "Publish again" brings the current ones to the workflows still on another
 * revision. Everyone can read it; only administrators save and republish.
 */
export function ScriptLibraryPanel() {
  const canWrite = usePermissions().administer
  const [state, setState] = useState<State>({ kind: 'loading' })
  const [text, setText] = useState('')
  const [error, setError] = useState<string | null>(null)
  const [status, setStatus] = useState<string | null>(null)
  const [busy, setBusy] = useState(false)
  const [confirming, setConfirming] = useState(false)

  const load = (signal?: AbortSignal) =>
    scriptLibraryApi
      .get(signal)
      .then((library) => {
        setText(library.script)
        setState({ kind: 'ready', library })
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
  const changed = text !== library.script
  const functions = declaredFunctions(text)

  const save = async (e: React.FormEvent) => {
    e.preventDefault()
    setBusy(true)
    setError(null)
    setStatus(null)
    try {
      const saved = await scriptLibraryApi.update({ script: text, revision: library.revision })
      forgetSharedFunctionNames()
      setState({ kind: 'ready', library: saved })
      setText(saved.script)
      setStatus(
        saved.outdated > 0
          ? `Saved as revision ${saved.revision}. Workflows published from now on use it; ${workflows(saved.outdated)} still use another revision.`
          : `Saved as revision ${saved.revision}. Workflows published from now on use it.`,
      )
    } catch (err) {
      setError(messageOf(err, 'Could not save the JavaScript functions.'))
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
      setError(messageOf(err, 'Could not publish the workflows again.'))
    } finally {
      setBusy(false)
    }
  }

  return (
    <form onSubmit={save} noValidate className="flex flex-col gap-4 px-5 py-4">
      <p className="max-w-prose text-[13px] text-ink-2">
        JavaScript that every Run JavaScript rule of Transform data can call, such as <code>riskBand(data.amount)</code>. It runs in the Worker before each rule,
        with the rule's limits (no files, network or timers; at most 2 seconds). A workflow keeps the functions in force when it is published: a change here applies to
        workflows published after you save, or that you publish again below. Try a change with Test run in the workflow designer.
      </p>

      <Field
        label="JavaScript functions"
        htmlFor="script-library"
        hint={
          library.revision === 0
            ? 'Nothing saved yet.'
            : `Revision ${library.revision}, saved by ${library.updatedBy ?? 'unknown'}${library.updatedAt ? ` on ${new Date(library.updatedAt).toLocaleString()}` : ''}.`
        }
      >
        <Textarea
          id="script-library"
          value={text}
          rows={18}
          maxLength={MAX}
          spellCheck={false}
          readOnly={!canWrite}
          placeholder={PLACEHOLDER}
          className="font-mono text-[12px]"
          onChange={(e) => {
            setText(e.target.value)
            setStatus(null)
          }}
        />
      </Field>
      <div className="-mt-2 flex items-start justify-between gap-3 text-xs text-ink-3">
        <span aria-label="Functions">{functions.length > 0 ? `Functions: ${functions.join(', ')}` : 'No functions declared yet.'}</span>
        <span className="flex-none tabular-nums">
          {text.length.toLocaleString()} / {MAX.toLocaleString()}
        </span>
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
          <Button variant="primary" type="submit" disabled={busy || !changed}>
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
