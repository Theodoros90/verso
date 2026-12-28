import { Plus, X } from 'lucide-react'

import { Button } from '@/components/ui/button'
import { Field, Input, Select, Switch } from '@/components/ui/form'
import { WorkflowChoices } from '@/features/configuration/WorkflowChoices'
import { ApiError } from '@/lib/api/client'
import type { AiConnectionDto } from '@/lib/api/generated'

import { ConfirmedSwitch } from './FtpsFields'

/** AI connection form shared by "New connection" (Authentication: AI provider) and "Configure" on an AI card (ADR 0087). */

export const AI_AUTH = 'AI provider'
export const AI_GROUP = 'AI models' as const

export type AiProvider = 'self-hosted' | 'azure-openai'
export type AiAuthType = 'none' | 'bearer' | 'api-key' | 'entra'

export const isCloudProvider = (provider: string) => provider !== 'self-hosted'
export const aiProviderName = (provider: string) => (provider === 'azure-openai' ? 'Azure OpenAI' : provider === 'self-hosted' ? 'Model server in the bank' : provider)

const CONNECTION_KEY = /^[a-z0-9][a-z0-9-]{1,63}$/
const AZURE_HOST = /^[a-z0-9][a-z0-9-]{0,62}\.(openai|services\.ai)\.azure\.com$/i
const GUID = /^[0-9a-f]{8}(-[0-9a-f]{4}){3}-[0-9a-f]{12}$/i
const MODEL = /^[A-Za-z0-9][A-Za-z0-9._:/-]{0,99}$/
const MAX_MODELS = 20

export interface AiModelRow {
  name: string
  label: string
  kind: string
}

export interface AiForm {
  key: string
  provider: AiProvider
  address: string
  authType: AiAuthType
  tenantId: string
  clientId: string
  secret: string
  models: AiModelRow[]
  processingLocation: string
  /** all: every workflow (never for a cloud provider); chosen: the ones in workflowIds; none: no workflow. */
  scope: 'all' | 'chosen' | 'none'
  workflowIds: string[]
  allowMappings: boolean
  allowAssistant: boolean
  /** A permission was changed in this dialog. Only then are they sent; otherwise the server keeps the saved ones (or the provider's defaults). */
  permissionsTouched: boolean
}

const blankModel: AiModelRow = { name: '', label: '', kind: 'standard' }

/** What a new connection of a provider allows, as the server does it: the bank's own server everything, a cloud provider nothing. */
const defaults = (provider: AiProvider) => {
  const local = !isCloudProvider(provider)
  return { scope: local ? ('all' as const) : ('none' as const), workflowIds: [], allowMappings: local, allowAssistant: local, permissionsTouched: false }
}

export const blankAi: AiForm = {
  key: '', provider: 'self-hosted', address: '', authType: 'none', tenantId: '', clientId: '', secret: '', models: [blankModel], processingLocation: '', ...defaults('self-hosted'),
}

export const toAiForm = (c: AiConnectionDto): AiForm => ({
  key: c.key,
  provider: c.provider as AiProvider,
  address: c.address,
  authType: c.authType as AiAuthType,
  tenantId: c.tenantId,
  clientId: c.clientId,
  secret: '', // never filled in: the saved secret is not sent to the browser
  models: c.models.map((m) => ({ ...m })),
  processingLocation: c.processingLocation,
  scope: c.allWorkflows ? 'all' : c.workflows.length > 0 ? 'chosen' : 'none',
  workflowIds: c.workflows.map((w) => w.id),
  allowMappings: c.allowMappings,
  allowAssistant: c.allowAssistant,
  permissionsTouched: false,
})

export type AiErrors = Record<string, string>

export function validateAi(form: AiForm, name: string, existing: AiConnectionDto | null): AiErrors {
  const errors: AiErrors = {}
  const azure = form.provider === 'azure-openai'
  if (!name.trim()) errors.name = 'Give the connection a name.'
  if (!existing && !CONNECTION_KEY.test(form.key)) errors.key = 'Lower-case letters, digits and hyphens, 2–64 characters.'
  const address = form.address.trim()
  if (azure ? !AZURE_HOST.test(address) : !/^https:\/\/[^\s?#@]+$/i.test(address)) {
    errors.address = azure ? 'Enter the host name only, such as bank-ai.openai.azure.com.' : 'Enter an address starting with https://, such as https://ai.bank.internal/v1.'
  }
  if (form.authType === 'entra') {
    if (!GUID.test(form.tenantId.trim())) errors.tenantId = 'Enter the Directory (tenant) ID.'
    if (!GUID.test(form.clientId.trim())) errors.clientId = 'Enter the Application (client) ID.'
  }
  const keepsSecret = existing?.hasSecret === true && existing.authType === form.authType
  if (form.authType !== 'none' && form.secret === '' && !keepsSecret) errors.secret = 'This sign-in needs a key or secret.'
  const names = form.models.map((m) => m.name.trim())
  if (names.length === 0) errors.models = 'List at least one approved model.'
  else if (names.some((n) => !MODEL.test(n))) errors.models = 'Each model needs a name: letters, digits and . _ : / -.'
  else if (new Set(names).size !== names.length) errors.models = 'Each model can be listed once.'
  if (azure && !form.processingLocation.trim()) errors.processingLocation = 'Write where the deployment processes data.'
  if (form.scope === 'chosen' && form.workflowIds.length === 0) errors.workflowIds = 'Choose at least one workflow.'
  return errors
}

/** The request body. The secret is null when left empty and the permissions when untouched (the server keeps the saved ones). */
export function aiBody(form: AiForm, name: string) {
  const azure = form.provider === 'azure-openai'
  const entra = form.authType === 'entra'
  const touched = form.permissionsTouched
  return {
    key: form.key,
    name: name.trim(),
    provider: form.provider,
    address: form.address.trim(),
    authType: form.authType,
    tenantId: entra ? form.tenantId.trim() : null,
    clientId: entra ? form.clientId.trim() : null,
    secret: form.authType === 'none' || form.secret === '' ? null : form.secret,
    clearSecret: null,
    models: form.models.map((m) => ({ name: m.name.trim(), label: m.label.trim(), kind: m.kind })),
    processingLocation: azure ? form.processingLocation.trim() : null,
    allWorkflows: touched ? form.scope === 'all' : null,
    workflowIds: !touched || form.scope === 'all' ? null : form.scope === 'chosen' ? form.workflowIds : [],
    allowMappings: touched ? form.allowMappings : null,
    allowAssistant: touched ? form.allowAssistant : null,
  }
}

export function aiErrorsOf(error: unknown, fallback: string): AiErrors {
  if (error instanceof ApiError) {
    if (error.code === 'ai_connection.key_taken') return { key: 'An AI or API connection with this key already exists.' }
    const out: AiErrors = {}
    for (const [field, messages] of Object.entries(error.problem.errors ?? {})) {
      if (messages[0]) out[field.charAt(0).toLowerCase() + field.slice(1)] = messages[0]
    }
    return Object.keys(out).length > 0 ? out : { form: error.message }
  }
  return { form: fallback }
}

/** The fields (no name: the dialog above owns it). `existing` is the connection being edited, or null for a new one. */
export function AiFields({ form, errors, existing, onChange }: {
  form: AiForm
  errors: AiErrors
  existing: AiConnectionDto | null
  onChange: (patch: Partial<AiForm>) => void
}) {
  const azure = form.provider === 'azure-openai'
  const cloud = isCloudProvider(form.provider)
  const permit = (patch: Partial<AiForm>) => onChange({ ...patch, permissionsTouched: true })
  const setModel = (index: number, patch: Partial<AiModelRow>) => onChange({ models: form.models.map((m, i) => (i === index ? { ...m, ...patch } : m)) })
  const keepsSecret = existing?.hasSecret === true && existing.authType === form.authType
  return (
    <>
      <Field label="Provider" htmlFor="ai-provider" error={errors.provider} hint={existing ? 'It cannot change: create another connection instead.' : undefined}>
        <Select
          id="ai-provider"
          value={form.provider}
          disabled={!!existing}
          onChange={(e) => {
            const provider = e.target.value as AiProvider
            onChange({ provider, address: '', secret: '', authType: provider === 'azure-openai' ? 'api-key' : 'none', ...defaults(provider) })
          }}
        >
          <option value="self-hosted">Model server in the bank (OpenAI-compatible)</option>
          <option value="azure-openai">Azure OpenAI (cloud)</option>
        </Select>
      </Field>
      {cloud && (
        <p className="m-0 rounded-md bg-warn-soft px-3 py-2 text-[13px] text-ink">
          What is sent through this connection leaves the bank, and documents are not masked. Nothing is sent until you allow it below and the Worker has{' '}
          <code className="font-mono text-xs">AiConnections:CloudEnabled</code> on.
        </p>
      )}
      <Field
        label={azure ? 'Resource host name' : 'Server address'}
        htmlFor="ai-address"
        error={errors.address}
        hint={azure ? 'From the Azure portal, without https:// or a path.' : 'The OpenAI-compatible root, usually ending in /v1. The server needs a private address, or its network listed on the Worker.'}
      >
        <Input id="ai-address" className="font-mono" value={form.address} onChange={(e) => onChange({ address: e.target.value })} aria-invalid={!!errors.address} placeholder={azure ? 'bank-ai.openai.azure.com' : 'https://ai.bank.internal/v1'} autoComplete="off" spellCheck={false} />
      </Field>
      <div className="grid grid-cols-2 gap-3">
        <Field label="Sign-in" htmlFor="ai-auth" error={errors.authType}>
          <Select id="ai-auth" value={form.authType} onChange={(e) => onChange({ authType: e.target.value as AiAuthType, secret: '' })}>
            {!azure && <option value="none">None</option>}
            {!azure && <option value="bearer">Bearer token</option>}
            <option value="api-key">API key</option>
            {azure && <option value="entra">Microsoft Entra application</option>}
          </Select>
        </Field>
        {form.authType !== 'none' && (
          <Field label={form.authType === 'entra' ? 'Client secret' : form.authType === 'bearer' ? 'Token' : 'API key'} htmlFor="ai-secret" error={errors.secret} hint={keepsSecret ? 'Saved. Leave empty to keep it; typing replaces it.' : 'Stored encrypted on the server. Never shown again.'}>
            <Input id="ai-secret" type="password" autoComplete="new-password" value={form.secret} onChange={(e) => onChange({ secret: e.target.value })} aria-invalid={!!errors.secret} placeholder={keepsSecret ? '••••••••' : ''} />
          </Field>
        )}
      </div>
      {form.authType === 'entra' && (
        <div className="grid grid-cols-2 gap-3">
          <Field label="Directory (tenant) ID" htmlFor="ai-tenant" error={errors.tenantId}>
            <Input id="ai-tenant" className="font-mono" value={form.tenantId} onChange={(e) => onChange({ tenantId: e.target.value })} aria-invalid={!!errors.tenantId} autoComplete="off" spellCheck={false} />
          </Field>
          <Field label="Application (client) ID" htmlFor="ai-client" error={errors.clientId}>
            <Input id="ai-client" className="font-mono" value={form.clientId} onChange={(e) => onChange({ clientId: e.target.value })} aria-invalid={!!errors.clientId} autoComplete="off" spellCheck={false} />
          </Field>
        </div>
      )}
      {azure && (
        <Field label="Where data is processed" htmlFor="ai-location" error={errors.processingLocation} hint="Such as EU Data Zone or Sweden Central. A note for the audit: Verso can't check it, and a Global deployment may process data in any region.">
          <Input id="ai-location" value={form.processingLocation} maxLength={100} onChange={(e) => onChange({ processingLocation: e.target.value })} aria-invalid={!!errors.processingLocation} placeholder="EU Data Zone" />
        </Field>
      )}
      <Field label="Connection key" htmlFor="ai-key" error={errors.key} hint="A short name for this connection in workflows. It cannot change.">
        <Input id="ai-key" className="font-mono" value={form.key} disabled={!!existing} onChange={(e) => onChange({ key: e.target.value.toLowerCase() })} aria-invalid={!!errors.key} placeholder={azure ? 'azure-eu' : 'bank-llm'} />
      </Field>

      <fieldset className="m-0 flex flex-col gap-2 border-0 p-0">
        <legend className="mb-1 p-0 text-[12.5px] font-medium text-ink-2">Approved models</legend>
        {form.models.map((m, i) => (
          <div key={i} className="grid grid-cols-[1fr_1fr_7.5rem_auto] items-center gap-2">
            <Input aria-label={`Model ${i + 1} name`} className="font-mono" value={m.name} maxLength={100} onChange={(e) => setModel(i, { name: e.target.value })} placeholder={azure ? 'Deployment name' : 'qwen2.5:7b-instruct'} spellCheck={false} />
            <Input aria-label={`Model ${i + 1} label`} value={m.label} maxLength={100} onChange={(e) => setModel(i, { label: e.target.value })} placeholder="Label (optional)" />
            <Select aria-label={`Model ${i + 1} kind`} value={m.kind} onChange={(e) => setModel(i, { kind: e.target.value })}>
              <option value="standard">Standard</option>
              <option value="reasoning">Reasoning</option>
            </Select>
            <Button type="button" size="sm" variant="ghost" aria-label={`Remove model ${i + 1}`} disabled={form.models.length === 1} onClick={() => onChange({ models: form.models.filter((_, j) => j !== i) })}>
              <X />
            </Button>
          </div>
        ))}
        <div>
          <Button type="button" size="sm" disabled={form.models.length >= MAX_MODELS} onClick={() => onChange({ models: [...form.models, blankModel] })}>
            <Plus /> Add model
          </Button>
        </div>
        <p className="m-0 text-xs text-ink-3">Steps can use only these.{azure ? ' The name is the deployment name.' : ''} Choose Reasoning for models that think before they answer, such as the o-series and GPT-5.</p>
        {errors.models && <p role="alert" className="m-0 text-xs text-err">{errors.models}</p>}
      </fieldset>

      <fieldset className="m-0 flex flex-col gap-2.5 border-0 p-0">
        <legend className="mb-1 p-0 text-[12.5px] font-medium text-ink-2">What may use it</legend>
        {cloud ? (
          <ConfirmedSwitch
            checked={form.scope !== 'none'}
            label="Allow chosen workflows"
            groupLabel="Confirm workflows"
            question="The AI steps of the workflows you choose will send the text of their documents and the facts they list to Azure OpenAI, outside the bank. Names and account numbers are not masked. Each request is recorded in the audit."
            allow="Choose workflows"
            keep="Keep it off"
            onChange={(on) => permit({ scope: on ? 'chosen' : 'none' })}
          />
        ) : (
          <Field label="Workflows" htmlFor="ai-scope">
            <Select id="ai-scope" value={form.scope} onChange={(e) => permit({ scope: e.target.value as AiForm['scope'] })}>
              <option value="all">All workflows</option>
              <option value="chosen">Chosen workflows</option>
              <option value="none">No workflow</option>
            </Select>
          </Field>
        )}
        {form.scope === 'chosen' && (
          <WorkflowChoices
            chosen={form.workflowIds}
            known={existing?.workflows ?? []}
            onToggle={(id, on) => permit({ workflowIds: on ? [...form.workflowIds, id] : form.workflowIds.filter((w) => w !== id) })}
            error={errors.workflowIds}
          />
        )}
        {cloud ? (
          <>
            <ConfirmedSwitch
              checked={form.allowMappings}
              label="Allow Suggest mappings"
              groupLabel="Confirm Suggest mappings"
              question="When a workflow author asks for suggestions, the names of the source and template fields will go to Azure OpenAI. Values are never sent."
              allow="Allow Suggest mappings"
              keep="Keep it off"
              onChange={(allowMappings) => permit({ allowMappings })}
            />
            <ConfirmedSwitch
              checked={form.allowAssistant}
              label="Allow the Assistant"
              groupLabel="Confirm the Assistant"
              question="Every question to the Assistant will go to Azure OpenAI with what the person can see: run failures, template and workflow structure, archive metadata and, for Auditors and Administrators, run data with personal data masked."
              allow="Allow the Assistant"
              keep="Keep it off"
              onChange={(allowAssistant) => permit({ allowAssistant })}
            />
          </>
        ) : (
          <>
            <Switch checked={form.allowMappings} onCheckedChange={(allowMappings) => permit({ allowMappings })} label="Allow Suggest mappings" />
            <Switch checked={form.allowAssistant} onCheckedChange={(allowAssistant) => permit({ allowAssistant })} label="Allow the Assistant" />
          </>
        )}
      </fieldset>
      {errors.form && <p role="alert" className="text-[13px] text-err">{errors.form}</p>}
    </>
  )
}
