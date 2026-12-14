import { PlugZap } from 'lucide-react'
import { useCallback, useEffect, useRef, useState } from 'react'

import { usePermissions } from '@/app/AuthGate'
import { StatusPill } from '@/components/StatusPill'
import { Button } from '@/components/ui/button'
import { Dialog } from '@/components/ui/dialog'
import { Field, Input, Switch } from '@/components/ui/form'
import { ApiError } from '@/lib/api/client'
import type { SftpConnectionDto, SftpConnectionTestDto } from '@/lib/api/generated'
import { sftpConnectionsApi } from '@/lib/api/sftpConnections'

import { normaliseFingerprint, sftpAuthName, sftpBody, sftpErrorsOf, SftpFields, toSftpForm, validateSftp, type SftpErrors } from './SftpFields'

/** The real SFTP connections (ADR 0040), loaded for administrators only. `reload` after any change. */
export function useSftpConnections() {
  const administer = usePermissions().administer
  const [connections, setConnections] = useState<SftpConnectionDto[]>([])
  const [loadError, setLoadError] = useState(false)

  const reload = useCallback(
    async (signal?: AbortSignal) => {
      if (!administer) return
      try {
        const items = await sftpConnectionsApi.list(true, signal)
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

/** One real SFTP connection, in the same card layout as the others. The switch activates or deactivates it. */
export function SftpCard({ connection, onToggle, onConfigure }: { connection: SftpConnectionDto; onToggle: (active: boolean) => void; onConfigure: () => void }) {
  const missingSecret = connection.isActive && !connection.hasSecret
  const unpinned = connection.isActive && !connection.hostKeyFingerprint
  return (
    <li className={`flex flex-col gap-3 rounded-[10px] border border-line bg-surface p-4 ${connection.isActive ? '' : 'opacity-70'}`}>
      <div className="flex items-center gap-3">
        <div aria-hidden="true" className="grid size-[38px] flex-none place-items-center rounded-[9px] bg-[#3B5B7A] text-[13px] font-bold text-white">SF</div>
        <div className="min-w-0 flex-1">
          <h3 className="m-0 text-[14.5px] font-semibold">{connection.name}</h3>
          <div className="text-xs text-ink-3">SFTP · key <code className="font-mono">{connection.key}</code></div>
        </div>
        <Switch checked={connection.isActive} onCheckedChange={onToggle} label={`Enable ${connection.name}`} hideLabel />
      </div>
      <p className="m-0 text-[13px] text-ink-2">Real: stored on the server. Test connection checks the host key, signs in and lists the home folder; nothing is written.</p>
      <dl className="m-0 mt-auto flex items-baseline justify-between gap-3 text-[12.5px]">
        <dt className="text-ink-3">Credential</dt>
        <dd className="m-0 min-w-0 text-right font-mono text-[11.5px] break-words text-ink-2">
          {sftpAuthName(connection.authMethod)} · {connection.userName}@{connection.host}{connection.port !== 22 ? `:${connection.port}` : ''}
        </dd>
      </dl>
      <div className="flex flex-wrap items-center gap-2 text-[12.5px] text-ink-3">
        <StatusPill tone={!connection.isActive ? 'neutral' : missingSecret || unpinned ? 'warn' : 'ok'}>
          {!connection.isActive ? 'Off' : missingSecret ? 'No secret' : unpinned ? 'Host key not pinned' : 'Ready'}
        </StatusPill>
        {connection.hasSecret && <span>Secret saved</span>}
        {connection.allowUploads && <StatusPill tone="warn">Uploads on</StatusPill>}
                {connection.allowReading && <StatusPill tone="warn">Reading on</StatusPill>}
        <Button type="button" size="sm" className="ml-auto" onClick={onConfigure} aria-label={`Configure ${connection.name}`}>
          Configure
        </Button>
      </div>
    </li>
  )
}

export const SFTP_TEST_POLL_MS = 1000
export const SFTP_TEST_POLL_LIMIT = 45

type TestState = { kind: 'idle' } | { kind: 'running' } | { kind: 'done'; test: SftpConnectionTestDto } | { kind: 'error'; message: string }

/** Queues a test (the Worker connects, checks the host key and signs in) and polls until it finishes. */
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
      let test = await sftpConnectionsApi.requestTest(connectionId)
      for (let i = 0; i < SFTP_TEST_POLL_LIMIT && (test.status === 'Queued' || test.status === 'Running'); i++) {
        await new Promise((resolve) => setTimeout(resolve, SFTP_TEST_POLL_MS))
        if (!alive.current) return
        test = await sftpConnectionsApi.getTest(test.id)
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

/** Edit an existing SFTP connection. The key and sign-in method cannot change; the password, key and passphrase are write-only (empty keeps them). */
export function SftpEditDialog({ connection, onClose, onSaved }: { connection: SftpConnectionDto; onClose: () => void; onSaved: (name: string) => Promise<void> }) {
  const [name, setName] = useState(connection.name)
  const [form, setForm] = useState(toSftpForm(connection))
  const [errors, setErrors] = useState<SftpErrors>({})
  const [busy, setBusy] = useState(false)
  const test = useConnectionTest(connection.id)
  const testing = test.state.kind === 'running'

  const save = async () => {
    const local = validateSftp(form, name, true)
    setErrors(local)
    if (Object.keys(local).length > 0) return
    setBusy(true)
    try {
      await sftpConnectionsApi.update(connection.id, sftpBody(form, name))
      setForm((f) => ({ ...f, secret: '', passphrase: '' }))
      await onSaved(name.trim())
    } catch (e) {
      setErrors(sftpErrorsOf(e, 'Could not save the SFTP connection.'))
    } finally {
      setBusy(false)
    }
  }

  const done = test.state.kind === 'done' ? test.state.test : null
  const presented = done?.presentedFingerprint ?? null
  const pinned = connection.hostKeyFingerprint
  const showUse = presented !== null && presented !== normaliseFingerprint(form.hostKeyFingerprint)

  return (
    <Dialog
      open
      onOpenChange={(open) => !open && onClose()}
      title={connection.name}
      description="SFTP · real. Stored on the server; Test connection checks the host key and signs in. Nothing is written."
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
        <SftpFields form={form} errors={errors} existing={connection} onChange={(patch) => { setForm((f) => ({ ...f, ...patch })); setErrors({}) }} />
        <div aria-live="polite" className="flex min-h-5 flex-col gap-2 text-[13px]">
          {testing && <span className="text-ink-3">Waiting for the Worker to connect…</span>}
          {test.state.kind === 'error' && <span role="alert" className="text-err">{test.state.message}</span>}
          {done?.status === 'Succeeded' && (
            <span className="text-ok">Host key matches, signed in{typeof done.entryCount === 'number' ? ` · ${done.entryCount} ${done.entryCount === 1 ? 'entry' : 'entries'} in the home folder` : ''}.</span>
          )}
          {done?.status === 'Failed' && (
            <span role="alert" className="text-err">
              The test failed: {done.message} <code className="font-mono text-xs">{done.code}</code>
            </span>
          )}
          {presented && (
            <div className={`flex flex-col gap-2 rounded-md border p-3 ${pinned && done?.code === 'sftp.host_key_mismatch' ? 'border-err/50 bg-err-soft' : 'border-line bg-surface-2'}`}>
              <span className="text-ink-2">
                The server presented <code className="font-mono text-xs break-all">{presented}</code>
              </span>
              {pinned && done?.code === 'sftp.host_key_mismatch' && (
                <span className="text-ink">It differs from the pinned key. Confirm the new key with the server's owner before pinning it: a changed key can mean the connection is being intercepted.</span>
              )}
              {!pinned && <span className="text-ink-2">Compare it with the fingerprint the server's owner gave you before pinning it.</span>}
              {showUse && (
                <div>
                  <Button type="button" size="sm" onClick={() => onUseFingerprint(presented)}>
                    Use this fingerprint
                  </Button>
                </div>
              )}
            </div>
          )}
        </div>
        <p className="text-xs text-ink-3">Test connection uses the saved settings (save your changes first). Without a pinned fingerprint it only reads the server's host key and does not sign in.</p>
      </form>
    </Dialog>
  )

  function onUseFingerprint(fp: string) {
    setForm((f) => ({ ...f, hostKeyFingerprint: fp }))
    setErrors({})
  }
}
