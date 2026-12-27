import { PlugZap } from 'lucide-react'
import { useCallback, useEffect, useRef, useState } from 'react'

import { usePermissions } from '@/app/AuthGate'
import { StatusPill } from '@/components/StatusPill'
import { Button } from '@/components/ui/button'
import { Dialog } from '@/components/ui/dialog'
import { Field, Input, Switch } from '@/components/ui/form'
import { ApiError } from '@/lib/api/client'
import { printerConnectionsApi } from '@/lib/api/printerConnections'
import type { PrinterConnectionDto, PrinterConnectionTestDto } from '@/lib/api/generated'

import { normaliseThumbprint } from './FtpsFields'
import { DEFAULT_PRINTER_PORT, describeCapabilities, printerBody, printerErrorsOf, PrinterFields, toPrinterForm, validatePrinter, type PrinterErrors } from './PrinterFields'

/** The printer connections (ADR 0084), loaded for administrators only. `reload` after any change. */
export function usePrinterConnections() {
  const administer = usePermissions().administer
  const [connections, setConnections] = useState<PrinterConnectionDto[]>([])
  const [loadError, setLoadError] = useState(false)

  const reload = useCallback(
    async (signal?: AbortSignal) => {
      if (!administer) return
      try {
        const items = await printerConnectionsApi.list(true, signal)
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

/** One printer connection, in the same card layout as the others. The switch activates or deactivates it. */
export function PrinterCard({ connection, onToggle, onConfigure }: { connection: PrinterConnectionDto; onToggle: (active: boolean) => void; onConfigure: () => void }) {
  const missingPassword = connection.isActive && connection.authType === 'basic' && !connection.hasPassword
  return (
    <li className={`flex flex-col gap-3 rounded-[10px] border border-line bg-surface p-4 ${connection.isActive ? '' : 'opacity-70'}`}>
      <div className="flex items-center gap-3">
        <div aria-hidden="true" className="grid size-[38px] flex-none place-items-center rounded-[9px] bg-[#5A4B8A] text-[13px] font-bold text-white">PR</div>
        <div className="min-w-0 flex-1">
          <h3 className="m-0 text-[14.5px] font-semibold">{connection.name}</h3>
          <div className="text-xs text-ink-3">Printer (IPP over TLS) · key <code className="font-mono">{connection.key}</code></div>
        </div>
        <Switch checked={connection.isActive} onCheckedChange={onToggle} label={`Enable ${connection.name}`} hideLabel />
      </div>
      <p className="m-0 text-[13px] text-ink-2">Real: stored on the server. Test connection checks the certificate and asks the printer what it offers; nothing is printed.</p>
      <dl className="m-0 mt-auto flex items-baseline justify-between gap-3 text-[12.5px]">
        <dt className="text-ink-3">Printer</dt>
        <dd className="m-0 min-w-0 text-right font-mono text-[11.5px] break-words text-ink-2">
          {connection.authType === 'basic' ? `${connection.userName}@` : ''}{connection.host}{connection.port !== DEFAULT_PRINTER_PORT ? `:${connection.port}` : ''}{connection.path}
        </dd>
      </dl>
      <div className="flex flex-wrap items-center gap-2 text-[12.5px] text-ink-3">
        <StatusPill tone={!connection.isActive ? 'neutral' : missingPassword ? 'warn' : 'ok'}>
          {!connection.isActive ? 'Off' : missingPassword ? 'No password' : 'Ready'}
        </StatusPill>
        <span>{connection.certificateThumbprint ? 'Certificate pinned' : 'Trusted certificate authorities'}</span>
        {connection.allowPrinting && <StatusPill tone="warn">Printing on</StatusPill>}
        <Button type="button" size="sm" className="ml-auto" onClick={onConfigure} aria-label={`Configure ${connection.name}`}>
          Configure
        </Button>
      </div>
    </li>
  )
}

export const PRINTER_TEST_POLL_MS = 1000
export const PRINTER_TEST_POLL_LIMIT = 45

type TestState = { kind: 'idle' } | { kind: 'running' } | { kind: 'done'; test: PrinterConnectionTestDto } | { kind: 'error'; message: string }

/** Queues a test (the Worker connects, checks the certificate and asks what the printer offers) and polls until it finishes. */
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
      let test = await printerConnectionsApi.requestTest(connectionId)
      for (let i = 0; i < PRINTER_TEST_POLL_LIMIT && (test.status === 'Queued' || test.status === 'Running'); i++) {
        await new Promise((resolve) => setTimeout(resolve, PRINTER_TEST_POLL_MS))
        if (!alive.current) return
        test = await printerConnectionsApi.getTest(test.id)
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

/** Edit an existing printer connection. The key cannot change; the password is write-only (empty keeps it). */
export function PrinterEditDialog({ connection, onClose, onSaved }: { connection: PrinterConnectionDto; onClose: () => void; onSaved: (name: string) => Promise<void> }) {
  const [name, setName] = useState(connection.name)
  const [form, setForm] = useState(toPrinterForm(connection))
  const [errors, setErrors] = useState<PrinterErrors>({})
  const [busy, setBusy] = useState(false)
  const test = useConnectionTest(connection.id)
  const testing = test.state.kind === 'running'

  const save = async () => {
    const local = validatePrinter(form, name, true)
    setErrors(local)
    if (Object.keys(local).length > 0) return
    setBusy(true)
    try {
      await printerConnectionsApi.update(connection.id, printerBody(form, name))
      setForm((f) => ({ ...f, password: '' }))
      await onSaved(name.trim())
    } catch (e) {
      setErrors(printerErrorsOf(e, 'Could not save the printer connection.'))
    } finally {
      setBusy(false)
    }
  }

  const done = test.state.kind === 'done' ? test.state.test : null
  const presented = done?.presentedThumbprint ?? null
  const pinned = connection.certificateThumbprint
  const mismatch = done?.code === 'print.certificate_mismatch'
  const showUse = presented !== null && presented !== normaliseThumbprint(form.certificateThumbprint)

  return (
    <Dialog
      open
      onOpenChange={(open) => !open && onClose()}
      title={connection.name}
      description="Printer · real. Stored on the server; Test connection checks the certificate and asks the printer what it offers. Nothing is printed."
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
        <PrinterFields form={form} errors={errors} existing={connection} onChange={(patch) => { setForm((f) => ({ ...f, ...patch })); setErrors({}) }} />
        <div aria-live="polite" className="flex min-h-5 flex-col gap-2 text-[13px]">
          {testing && <span className="text-ink-3">Waiting for the Worker to connect…</span>}
          {test.state.kind === 'error' && <span role="alert" className="text-err">{test.state.message}</span>}
          {done?.status === 'Succeeded' && (
            <span className="text-ok">The printer answered over TLS{done.capabilities ? `: ${describeCapabilities(done.capabilities)}` : ''}.</span>
          )}
          {done?.status === 'Failed' && (
            <span role="alert" className="text-err">
              The test failed: {done.message} <code className="font-mono text-xs">{done.code}</code>
            </span>
          )}
          {presented && (
            <div className={`flex flex-col gap-2 rounded-md border p-3 ${mismatch ? 'border-err/50 bg-err-soft' : 'border-line bg-surface-2'}`}>
              <span className="text-ink-2">
                The printer presented a certificate with the SHA-256 thumbprint <code className="font-mono text-xs break-all">{presented}</code>
                {done?.certificateTrusted === true && ', trusted by the Worker for this printer.'}
                {done?.certificateTrusted === false && ', not trusted by the Worker for this printer.'}
              </span>
              {mismatch && (
                <span className="text-ink">It differs from the pinned thumbprint. Confirm the new certificate with the printer's owner before pinning it: a changed certificate can mean the connection is being intercepted.</span>
              )}
              {!pinned && <span className="text-ink-2">Compare it with the thumbprint the printer's owner gave you before pinning it.</span>}
              {showUse && (
                <div>
                  <Button type="button" size="sm" onClick={() => onUseThumbprint(presented)}>
                    Use this thumbprint
                  </Button>
                </div>
              )}
            </div>
          )}
        </div>
        <p className="text-xs text-ink-3">Test connection uses the saved settings (save your changes first).</p>
      </form>
    </Dialog>
  )

  function onUseThumbprint(tp: string) {
    setForm((f) => ({ ...f, certificateThumbprint: tp }))
    setErrors({})
  }
}
