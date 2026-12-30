import { PlugZap } from 'lucide-react'
import { useCallback, useEffect, useRef, useState } from 'react'

import { usePermissions } from '@/app/AuthGate'
import { StatusPill } from '@/components/StatusPill'
import { Button } from '@/components/ui/button'
import { Dialog } from '@/components/ui/dialog'
import { Field, Input, Select, Switch } from '@/components/ui/form'
import { aiConnectionsApi } from '@/lib/api/aiConnections'
import { ApiError } from '@/lib/api/client'
import type { AiConnectionDto, AiConnectionTestDto } from '@/lib/api/generated'

import { aiBody, aiErrorsOf, AiFields, aiProviderName, isCloudProvider, toAiForm, validateAi, type AiErrors } from './AiFields'

/** The AI connections (ADR 0087), loaded for administrators only. `reload` after any change. */
export function useAiConnections() {
  const administer = usePermissions().administer
  const [connections, setConnections] = useState<AiConnectionDto[]>([])
  const [loadError, setLoadError] = useState(false)

  const reload = useCallback(
    async (signal?: AbortSignal) => {
      if (!administer) return
      try {
        const items = await aiConnectionsApi.list(true, signal)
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

/** What may use a connection, in a few words. */
export function describeAiUse(c: AiConnectionDto): string {
  const uses = [
    c.allWorkflows ? 'all workflows' : c.workflows.length > 0 ? `${c.workflows.length} ${c.workflows.length === 1 ? 'workflow' : 'workflows'}` : '',
    c.allowPrompts && (c.allWorkflows || c.workflows.length > 0) ? 'Run AI prompt' : '',
    c.allowChecks && (c.allWorkflows || c.workflows.length > 0) ? 'Check data with AI' : '',
    c.allowPictures && c.models.some((m) => m.pictures) && (c.allWorkflows || c.workflows.length > 0) ? 'page pictures' : '',
    c.allowMappings ? 'Suggest mappings' : '',
    c.allowTemplateText ? 'Write with AI' : '',
    c.allowAssistant ? 'the Assistant' : '',
  ].filter(Boolean)
  return uses.length > 0 ? uses.join(', ') : 'nothing yet'
}

/** One AI connection, in the same card layout as the others. The switch activates or deactivates it. */
export function AiCard({ connection, onToggle, onConfigure }: { connection: AiConnectionDto; onToggle: (active: boolean) => void; onConfigure: () => void }) {
  const cloud = isCloudProvider(connection.provider)
  const missingSecret = connection.isActive && connection.authType !== 'none' && !connection.hasSecret
  return (
    <li className={`flex flex-col gap-3 rounded-[10px] border border-line bg-surface p-4 ${connection.isActive ? '' : 'opacity-70'}`}>
      <div className="flex items-center gap-3">
        <div aria-hidden="true" className="grid size-[38px] flex-none place-items-center rounded-[9px] bg-[#2F6B5E] text-[13px] font-bold text-white">AI</div>
        <div className="min-w-0 flex-1">
          <h3 className="m-0 text-[14.5px] font-semibold">{connection.name}</h3>
          <div className="text-xs text-ink-3">{aiProviderName(connection.provider)} · key <code className="font-mono">{connection.key}</code></div>
        </div>
        <Switch checked={connection.isActive} onCheckedChange={onToggle} label={`Enable ${connection.name}`} hideLabel />
      </div>
      <p className="m-0 text-[13px] text-ink-2">Real: stored on the server. Used by {describeAiUse(connection)}.</p>
      <dl className="m-0 mt-auto grid grid-cols-[auto_1fr] items-baseline gap-x-3 gap-y-1 text-[12.5px]">
        {(!cloud || connection.provider === 'azure-openai') && (
          <>
            <dt className="text-ink-3">Address</dt>
            <dd className="m-0 min-w-0 text-right font-mono text-[11.5px] break-words text-ink-2">{connection.address}</dd>
          </>
        )}
        <dt className="text-ink-3">Models</dt>
        <dd className="m-0 min-w-0 text-right break-words text-ink-2">{connection.models.map((m) => m.label || m.name).join(', ')}</dd>
        {cloud && (
          <>
            <dt className="text-ink-3">Processed in</dt>
            <dd className="m-0 min-w-0 text-right break-words text-ink-2">{connection.processingLocation}</dd>
          </>
        )}
      </dl>
      <div className="flex flex-wrap items-center gap-2 text-[12.5px] text-ink-3">
        <StatusPill tone={!connection.isActive ? 'neutral' : missingSecret ? 'warn' : 'ok'}>{!connection.isActive ? 'Off' : missingSecret ? 'No secret' : 'Ready'}</StatusPill>
        {cloud && <StatusPill tone="warn">Outside the bank</StatusPill>}
        <Button type="button" size="sm" className="ml-auto" onClick={onConfigure} aria-label={`Configure ${connection.name}`}>
          Configure
        </Button>
      </div>
    </li>
  )
}

export const AI_TEST_POLL_MS = 1000
/** The Worker gives the model 150 seconds; poll a little longer than that. */
export const AI_TEST_POLL_LIMIT = 170

type TestState = { kind: 'idle' } | { kind: 'running' } | { kind: 'done'; test: AiConnectionTestDto } | { kind: 'error'; message: string }

/** Queues a test (the Worker asks the model about a made-up invoice) and polls until it finishes. */
function useConnectionTest(connectionId: string) {
  const [state, setState] = useState<TestState>({ kind: 'idle' })
  const alive = useRef(true)
  useEffect(() => {
    alive.current = true
    return () => {
      alive.current = false
    }
  }, [])

  const run = async (model: string) => {
    setState({ kind: 'running' })
    try {
      let test = await aiConnectionsApi.requestTest(connectionId, model)
      for (let i = 0; i < AI_TEST_POLL_LIMIT && (test.status === 'Queued' || test.status === 'Running'); i++) {
        await new Promise((resolve) => setTimeout(resolve, AI_TEST_POLL_MS))
        if (!alive.current) return
        test = await aiConnectionsApi.getTest(test.id)
      }
      if (!alive.current) return
      setState(test.status === 'Queued' || test.status === 'Running'
        ? { kind: 'error', message: 'The Worker has not finished the test yet. Is the Worker running?' }
        : { kind: 'done', test })
    } catch (e) {
      if (!alive.current) return
      setState({ kind: 'error', message: e instanceof ApiError || e instanceof Error ? e.message : 'Could not run the test.' })
    }
  }
  return { state, run }
}

/** Edit an existing AI connection. The key and the provider cannot change; the secret is write-only (empty keeps it). */
export function AiEditDialog({ connection, onClose, onSaved }: { connection: AiConnectionDto; onClose: () => void; onSaved: (name: string) => Promise<void> }) {
  const [name, setName] = useState(connection.name)
  const [form, setForm] = useState(toAiForm(connection))
  const [errors, setErrors] = useState<AiErrors>({})
  const [busy, setBusy] = useState(false)
  const [model, setModel] = useState(connection.models[0]?.name ?? '')
  const test = useConnectionTest(connection.id)
  const testing = test.state.kind === 'running'
  const done = test.state.kind === 'done' ? test.state.test : null

  const save = async () => {
    const local = validateAi(form, name, connection)
    setErrors(local)
    if (Object.keys(local).length > 0) return
    setBusy(true)
    try {
      await aiConnectionsApi.update(connection.id, aiBody(form, name))
      setForm((f) => ({ ...f, secret: '' }))
      await onSaved(name.trim())
    } catch (e) {
      setErrors(aiErrorsOf(e, 'Could not save the AI connection.'))
    } finally {
      setBusy(false)
    }
  }

  return (
    <Dialog
      open
      onOpenChange={(open) => !open && onClose()}
      title={connection.name}
      description={`${aiProviderName(connection.provider)} · real. Stored on the server.`}
      className="max-w-2xl"
      footer={
        <>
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
        <AiFields form={form} errors={errors} existing={connection} onChange={(patch) => { setForm((f) => ({ ...f, ...patch })); setErrors({}) }} />
        <section aria-label="Test connection" className="flex flex-col gap-2 rounded-md border border-line p-3">
          <div className="flex items-end gap-2">
            <Field label="Model to test" htmlFor="ai-test-model">
              <Select id="ai-test-model" value={model} disabled={testing} onChange={(e) => setModel(e.target.value)}>
                {connection.models.map((m) => (
                  <option key={m.name} value={m.name}>{m.label || m.name}</option>
                ))}
              </Select>
            </Field>
            <Button type="button" onClick={() => void test.run(model)} disabled={testing || !connection.isActive || !model}>
              <PlugZap />
              {testing ? 'Testing…' : 'Test connection'}
            </Button>
          </div>
          <div aria-live="polite" className="min-h-5 text-[13px]">
            {testing && <span className="text-ink-3">Waiting for the model to answer…</span>}
            {test.state.kind === 'error' && <span role="alert" className="text-err">{test.state.message}</span>}
            {done?.status === 'Succeeded' && <span className="text-ok">The model answered in the form Verso needs{done.elapsedMs !== null ? ` (${(done.elapsedMs / 1000).toFixed(1)} s)` : ''}.</span>}
            {done?.status === 'Failed' && (
              <span role="alert" className="text-err">
                The test failed: {done.message} <code className="font-mono text-xs">{done.code}</code>
              </span>
            )}
          </div>
          <p className="m-0 text-xs text-ink-3">
            It sends one made-up invoice to the saved connection (save your changes first).{isCloudProvider(connection.provider) ? ' The provider may charge for it, and the first request can take a minute or two.' : ''}
          </p>
        </section>
      </form>
    </Dialog>
  )
}
