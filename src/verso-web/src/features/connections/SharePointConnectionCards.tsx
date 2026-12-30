import { PlugZap } from 'lucide-react'
import { useCallback, useEffect, useRef, useState } from 'react'

import { usePermissions } from '@/app/AuthGate'
import { StatusPill } from '@/components/StatusPill'
import { Button } from '@/components/ui/button'
import { Dialog } from '@/components/ui/dialog'
import { Field, Input, Switch } from '@/components/ui/form'
import { ApiError } from '@/lib/api/client'
import type { SharePointConnectionDto, SharePointConnectionTestDto } from '@/lib/api/generated'
import { sharePointConnectionsApi } from '@/lib/api/sharePointConnections'

import { sharePointBody, SharePointFields, sharePointErrorsOf, toSharePointForm, validateSharePoint, type SharePointErrors } from './SharePointFields'

/** The SharePoint connections (ADR 0097), loaded for administrators only. `reload` after any change. */
export function useSharePointConnections() {
  const administer = usePermissions().administer
  const [connections, setConnections] = useState<SharePointConnectionDto[]>([])
  const [loadError, setLoadError] = useState(false)

  const reload = useCallback(
    async (signal?: AbortSignal) => {
      if (!administer) return
      try {
        const items = await sharePointConnectionsApi.list(true, signal)
        setConnections(Array.isArray(items) ? items : [])
        setLoadError(false)
      } catch (e) {
        if (e instanceof DOMException && e.name === 'AbortError') return
        setLoadError(true)
      }
    },
    [administer],
  )

  useEffect(() => {
    const controller = new AbortController()
    void reload(controller.signal)
    return () => controller.abort()
  }, [reload])

  return { connections, loadError, reload }
}

/** One SharePoint connection, in the same card layout as the others. The switch activates or deactivates it. */
export function SharePointCard({ connection, onToggle, onConfigure }: { connection: SharePointConnectionDto; onToggle: (active: boolean) => void; onConfigure: () => void }) {
  const missingSecret = connection.isActive && !connection.hasClientSecret
  return (
    <li className={`flex flex-col gap-3 rounded-[10px] border border-line bg-surface p-4 ${connection.isActive ? '' : 'opacity-70'}`}>
      <div className="flex items-center gap-3">
        <div aria-hidden="true" className="grid size-[38px] flex-none place-items-center rounded-[9px] bg-[#03787C] text-[13px] font-bold text-white">SP</div>
        <div className="min-w-0 flex-1">
          <h3 className="m-0 text-[14.5px] font-semibold">{connection.name}</h3>
          <div className="text-xs text-ink-3">SharePoint Online · key <code className="font-mono">{connection.key}</code></div>
        </div>
        <Switch checked={connection.isActive} onCheckedChange={onToggle} label={`Enable ${connection.name}`} hideLabel />
      </div>
      <p className="m-0 text-[13px] text-ink-2">Real: stored on the server. Test connection signs in and looks at the listed sites; no file is read.</p>
      <dl className="m-0 mt-auto flex items-baseline justify-between gap-3 text-[12.5px]">
        <dt className="text-ink-3">Sites</dt>
        <dd className="m-0 min-w-0 text-right font-mono text-[11.5px] break-words text-ink-2">
          {connection.sites[0]}{connection.sites.length > 1 && ` and ${connection.sites.length - 1} more`}
        </dd>
      </dl>
      <div className="flex flex-wrap items-center gap-2 text-[12.5px] text-ink-3">
        <StatusPill tone={!connection.isActive ? 'neutral' : missingSecret ? 'warn' : 'ok'}>
          {!connection.isActive ? 'Off' : missingSecret ? 'No client secret' : 'Ready'}
        </StatusPill>
        {connection.allowReading && <StatusPill tone="warn">Reading on</StatusPill>}
        <Button type="button" size="sm" className="ml-auto" onClick={onConfigure} aria-label={`Configure ${connection.name}`}>
          Configure
        </Button>
      </div>
    </li>
  )
}

export const SHAREPOINT_TEST_POLL_MS = 1000
export const SHAREPOINT_TEST_POLL_LIMIT = 90

type TestState = { kind: 'idle' } | { kind: 'running' } | { kind: 'done'; test: SharePointConnectionTestDto } | { kind: 'error'; message: string }

/** Queues a test (the Worker signs in and looks at each site) and polls until it finishes. */
function useConnectionTest(connectionId: string) {
  const [state, setState] = useState<TestState>({ kind: 'idle' })
  const alive = useRef(true)
  useEffect(() => {
    alive.current = true
    return () => {
      alive.current = false
    }
  }, [])

  const run = async () => {
    setState({ kind: 'running' })
    try {
      let test = await sharePointConnectionsApi.requestTest(connectionId)
      for (let i = 0; i < SHAREPOINT_TEST_POLL_LIMIT && (test.status === 'Queued' || test.status === 'Running'); i++) {
        await new Promise((resolve) => setTimeout(resolve, SHAREPOINT_TEST_POLL_MS))
        if (!alive.current) return
        test = await sharePointConnectionsApi.getTest(test.id)
      }
      if (!alive.current) return
      setState(test.status === 'Queued' || test.status === 'Running'
        ? { kind: 'error', message: 'The Worker has not run the test yet. Is the Worker running?' }
        : { kind: 'done', test })
    } catch (e) {
      if (!alive.current) return
      setState({ kind: 'error', message: e instanceof ApiError || e instanceof Error ? e.message : 'Could not run the test.' })
    }
  }
  return { state, run }
}

const count = (n: number, one: string, many: string) => `${n} ${n === 1 ? one : many}`

/** Edit an existing SharePoint connection. The key cannot change; the client secret is write-only (empty keeps it). */
export function SharePointEditDialog({ connection, onClose, onSaved }: { connection: SharePointConnectionDto; onClose: () => void; onSaved: (name: string) => Promise<void> }) {
  const [name, setName] = useState(connection.name)
  const [form, setForm] = useState(toSharePointForm(connection))
  const [errors, setErrors] = useState<SharePointErrors>({})
  const [busy, setBusy] = useState(false)
  const test = useConnectionTest(connection.id)
  const testing = test.state.kind === 'running'

  const save = async () => {
    const local = validateSharePoint(form, name, true)
    setErrors(local)
    if (Object.keys(local).length > 0) return
    setBusy(true)
    try {
      await sharePointConnectionsApi.update(connection.id, sharePointBody(form, name))
      setForm((f) => ({ ...f, clientSecret: '' }))
      await onSaved(name.trim())
    } catch (e) {
      setErrors(sharePointErrorsOf(e, 'Could not save the SharePoint connection.'))
    } finally {
      setBusy(false)
    }
  }

  const done = test.state.kind === 'done' ? test.state.test : null
  return (
    <Dialog
      open
      onOpenChange={(open) => !open && onClose()}
      title={connection.name}
      description="SharePoint Online · real. Stored on the server; Test connection signs in and looks at each site. No file is read."
      footer={
        <>
          <Button type="button" onClick={() => void test.run()} disabled={testing || !connection.isActive} className="mr-auto">
            <PlugZap />
            {testing ? 'Testing…' : 'Test connection'}
          </Button>
          <Button type="button" onClick={onClose}>
            Cancel
          </Button>
          <Button type="button" variant="primary" onClick={() => void save()} disabled={busy}>
            Save settings
          </Button>
        </>
      }
    >
      <form className="flex flex-col gap-3.5" onSubmit={(e) => { e.preventDefault(); void save() }} noValidate>
        <Field label="Name" htmlFor="cn-name" error={errors.name}>
          <Input id="cn-name" value={name} onChange={(e) => setName(e.target.value)} aria-invalid={!!errors.name} />
        </Field>
        <SharePointFields form={form} errors={errors} existing={connection} onChange={(patch) => { setForm((f) => ({ ...f, ...patch })); setErrors({}) }} />
        <div aria-live="polite" className="flex min-h-5 flex-col gap-2 text-[13px]">
          {testing && <span className="text-ink-3">Waiting for the Worker to sign in…</span>}
          {test.state.kind === 'error' && <span role="alert" className="text-err">{test.state.message}</span>}
          {done?.status === 'Succeeded' && <span className="text-ok">Signed in, and every site can be read.</span>}
          {done?.status === 'Failed' && (
            <span role="alert" className="text-err">
              The test failed: {done.message} <code className="font-mono text-xs">{done.code}</code>
            </span>
          )}
          {done && done.sites.length > 0 && (
            <ul aria-label="Sites tested" className="m-0 flex list-none flex-col gap-1.5 p-0">
              {done.sites.map((s) => (
                <li key={s.site} className="rounded-md border border-line bg-surface-2 px-3 py-2">
                  <span className="font-mono text-xs break-all">{s.site}</span>
                  <span className={`block ${s.ok ? 'text-ink-2' : 'text-err'}`}>
                    {s.ok ? `${s.name ? `${s.name}: ` : ''}${count(s.libraries ?? 0, 'library', 'libraries')}, ${count(s.lists ?? 0, 'list', 'lists')}` : s.message}
                  </span>
                </li>
              ))}
            </ul>
          )}
        </div>
        <p className="text-xs text-ink-3">Test connection uses the saved settings (save your changes first).</p>
      </form>
    </Dialog>
  )
}
