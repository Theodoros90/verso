import { PlugZap } from 'lucide-react'
import { useCallback, useEffect, useRef, useState } from 'react'

import { usePermissions } from '@/app/AuthGate'
import { StatusPill } from '@/components/StatusPill'
import { Button } from '@/components/ui/button'
import { Dialog } from '@/components/ui/dialog'
import { Field, Input, Switch } from '@/components/ui/form'
import { ApiError } from '@/lib/api/client'
import type { SignatureConnectionDto, SignatureConnectionTestDto } from '@/lib/api/generated'
import { signatureConnectionsApi } from '@/lib/api/signatureConnections'

import { environmentName, signatureBody, signatureErrorsOf, SignatureFields, toSignatureForm, validateSignature, type SignatureErrors } from './SignatureFields'

/** The real e-signature connections (ADR 0042), loaded for administrators only. `reload` after any change. */
export function useSignatureConnections() {
  const administer = usePermissions().administer
  const [connections, setConnections] = useState<SignatureConnectionDto[]>([])
  const [loadError, setLoadError] = useState(false)

  const reload = useCallback(
    async (signal?: AbortSignal) => {
      if (!administer) return
      try {
        const items = await signatureConnectionsApi.list(true, signal)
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

/** One real DocuSign connection, in the same card layout as the others. The switch activates or deactivates it. */
export function SignatureCard({ connection, onToggle, onConfigure }: { connection: SignatureConnectionDto; onToggle: (active: boolean) => void; onConfigure: () => void }) {
  const missingKey = connection.isActive && !connection.hasPrivateKey
  return (
    <li className={`flex flex-col gap-3 rounded-[10px] border border-line bg-surface p-4 ${connection.isActive ? '' : 'opacity-70'}`}>
      <div className="flex items-center gap-3">
        <div aria-hidden="true" className="grid size-[38px] flex-none place-items-center rounded-[9px] bg-[#4C3B7A] text-[13px] font-bold text-white">DS</div>
        <div className="min-w-0 flex-1">
          <h3 className="m-0 text-[14.5px] font-semibold">{connection.name}</h3>
          <div className="text-xs text-ink-3">DocuSign · key <code className="font-mono">{connection.key}</code></div>
        </div>
        <Switch checked={connection.isActive} onCheckedChange={onToggle} label={`Enable ${connection.name}`} hideLabel />
      </div>
      <p className="m-0 text-[13px] text-ink-2">Real: stored on the server. Test connection signs in to DocuSign and reads the account; nothing is sent.</p>
      <dl className="m-0 mt-auto flex items-baseline justify-between gap-3 text-[12.5px]">
        <dt className="text-ink-3">Environment</dt>
        <dd className="m-0 min-w-0 text-right text-ink-2">{environmentName(connection.environment)}</dd>
      </dl>
      <div className="flex flex-wrap items-center gap-2 text-[12.5px] text-ink-3">
        <StatusPill tone={!connection.isActive ? 'neutral' : missingKey ? 'warn' : 'ok'}>{!connection.isActive ? 'Off' : missingKey ? 'No key' : 'Ready'}</StatusPill>
        {connection.hasPrivateKey && <span>Key saved</span>}
        {connection.allowSending && <StatusPill tone="warn">Sending on</StatusPill>}
        <Button type="button" size="sm" className="ml-auto" onClick={onConfigure} aria-label={`Configure ${connection.name}`}>
          Configure
        </Button>
      </div>
    </li>
  )
}

export const SIGNATURE_TEST_POLL_MS = 1000
export const SIGNATURE_TEST_POLL_LIMIT = 45

type TestState = { kind: 'idle' } | { kind: 'running' } | { kind: 'done'; test: SignatureConnectionTestDto } | { kind: 'error'; message: string }

/** Queues a test (the Worker signs in and reads the account) and polls until it finishes. */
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
      let test = await signatureConnectionsApi.requestTest(connectionId)
      for (let i = 0; i < SIGNATURE_TEST_POLL_LIMIT && (test.status === 'Queued' || test.status === 'Running'); i++) {
        await new Promise((resolve) => setTimeout(resolve, SIGNATURE_TEST_POLL_MS))
        if (!alive.current) return
        test = await signatureConnectionsApi.getTest(test.id)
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

/** Edit an existing DocuSign connection. The key cannot change; the private key is write-only (empty keeps it). */
export function SignatureEditDialog({ connection, onClose, onSaved }: { connection: SignatureConnectionDto; onClose: () => void; onSaved: (name: string) => Promise<void> }) {
  const [name, setName] = useState(connection.name)
  const [form, setForm] = useState(toSignatureForm(connection))
  const [errors, setErrors] = useState<SignatureErrors>({})
  const [busy, setBusy] = useState(false)
  const test = useConnectionTest(connection.id)
  const testing = test.state.kind === 'running'

  const save = async () => {
    const local = validateSignature(form, name, true)
    setErrors(local)
    if (Object.keys(local).length > 0) return
    setBusy(true)
    try {
      await signatureConnectionsApi.update(connection.id, signatureBody(form, name))
      setForm((f) => ({ ...f, privateKey: '' }))
      await onSaved(name.trim())
    } catch (e) {
      setErrors(signatureErrorsOf(e, 'Could not save the e-signature connection.'))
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
      description="DocuSign · real. Stored on the server; Test connection signs in and reads the account. Nothing is sent."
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
        <SignatureFields form={form} errors={errors} existing={connection} onChange={(patch) => { setForm((f) => ({ ...f, ...patch })); setErrors({}) }} />
        <div aria-live="polite" className="flex min-h-5 flex-col gap-2 text-[13px]">
          {testing && <span className="text-ink-3">Waiting for the Worker to sign in…</span>}
          {test.state.kind === 'error' && <span role="alert" className="text-err">{test.state.message}</span>}
          {done?.status === 'Succeeded' && <span className="text-ok">Signed in{done.accountName ? ` · account ${done.accountName}` : ''}.</span>}
          {done?.status === 'Failed' && (
            <span role="alert" className="text-err">
              The test failed: {done.message} <code className="font-mono text-xs">{done.code}</code>
            </span>
          )}
        </div>
        <p className="text-xs text-ink-3">Test connection uses the saved settings (save your changes first).</p>
      </form>
    </Dialog>
  )
}
