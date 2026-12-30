import { Plus, X } from 'lucide-react'

import { Button } from '@/components/ui/button'
import { Field, Input, Select, Switch, Textarea } from '@/components/ui/form'
import { WorkflowChoices } from '@/features/configuration/WorkflowChoices'
import { ApiError } from '@/lib/api/client'
import type { AiConnectionDto } from '@/lib/api/generated'

import { ConfirmedSwitch } from './FtpsFields'

/** AI connection form shared by "New connection" (Authentication: AI provider) and "Configure" on an AI card (ADR 0087, ADR 0088). */

export const AI_AUTH = 'AI provider'
export const AI_GROUP = 'AI models' as const

export type AiProvider = 'ollama' | 'vllm' | 'self-hosted' | 'custom-rest' | 'azure-openai' | 'openai' | 'anthropic' | 'google-gemini' | 'aws-bedrock'
export type AiAuthType = 'none' | 'bearer' | 'api-key' | 'entra' | 'service-account' | 'access-key'

interface ProviderInfo {
  name: string
  authType: AiAuthType
  /** Where data may be processed, when the provider offers a fixed choice. */
  locations?: { value: string; label: string }[]
  /** The kind suggested for a new model: current Claude models think before they answer. */
  kind: 'standard' | 'reasoning'
  model: string
  key: string
  /** Local and self-hosted servers: an example address and what to type. */
  address?: string
  hint?: string
}

const LOCATION = { eu: 'EU', us: 'United States', global: 'Global (any region)' }

/** The providers as the server knows them (AiProviders). */
const PROVIDERS: Record<AiProvider, ProviderInfo> = {
  ollama: {
    name: 'Ollama', authType: 'none', kind: 'standard', model: 'qwen2.5:7b-instruct', key: 'ollama', address: 'https://ollama.bank.internal/v1',
    hint: 'Ollama’s OpenAI-compatible address, ending in /v1. Ollama itself has no https: put a reverse proxy with a certificate in front of it.',
  },
  vllm: {
    name: 'vLLM', authType: 'none', kind: 'standard', model: 'Qwen/Qwen2.5-7B-Instruct', key: 'vllm', address: 'https://vllm.bank.internal/v1',
    hint: 'vLLM’s OpenAI-compatible address, ending in /v1. If vLLM was started with an API key, choose Bearer token below.',
  },
  'self-hosted': {
    name: 'Custom OpenAI-compatible API', authType: 'none', kind: 'standard', model: 'qwen2.5:7b-instruct', key: 'bank-llm', address: 'https://ai.bank.internal/v1',
    hint: 'The OpenAI-compatible root, usually ending in /v1.',
  },
  'custom-rest': {
    name: 'Custom REST AI endpoint', authType: 'none', kind: 'standard', model: 'qwen2.5:7b-instruct', key: 'bank-ai-rest', address: 'https://ai.bank.internal/api/generate',
    hint: 'The whole address Verso posts to.',
  },
  'azure-openai': { name: 'Azure OpenAI', authType: 'api-key', kind: 'standard', model: 'Deployment name', key: 'azure-eu' },
  openai: {
    name: 'OpenAI (GPT)', authType: 'api-key', kind: 'standard', model: 'Model id', key: 'openai-eu',
    locations: [{ value: 'eu', label: 'Europe' }, { value: 'us', label: LOCATION.us }, { value: 'global', label: LOCATION.global }],
  },
  anthropic: {
    name: 'Anthropic (Claude)', authType: 'api-key', kind: 'reasoning', model: 'claude-sonnet-5-6', key: 'claude',
    locations: [{ value: 'us', label: LOCATION.us }, { value: 'global', label: LOCATION.global }],
  },
  'google-gemini': {
    name: 'Google Gemini', authType: 'service-account', kind: 'standard', model: 'Gemini model id', key: 'gemini-eu',
    locations: [{ value: 'eu', label: LOCATION.eu }, { value: 'us', label: LOCATION.us }, { value: 'global', label: LOCATION.global }],
  },
  'aws-bedrock': { name: 'AWS Bedrock', authType: 'access-key', kind: 'standard', model: 'eu.anthropic.claude-sonnet-5-6', key: 'bedrock-eu' },
}
/** Run by the bank (AiProviders.Local). */
const LOCAL: readonly string[] = ['ollama', 'vllm', 'self-hosted', 'custom-rest']
const GROUPS = [
  { label: 'Local & Self-Hosted AI', cloud: false },
  { label: 'Cloud', cloud: true },
]

/** The request suggested for a new custom REST endpoint: the form of Ollama's own /api/generate, whose reply has the answer in "response". */
export const REST_EXAMPLE = {
  requestTemplate: `{
  "model": "{{model}}",
  "system": "{{system}}",
  "prompt": "{{prompt}}",
  "format": "{{schema}}",
  "stream": false
}`,
  answerPath: 'response',
}

/** Claude and Bedrock models take only a few values that may be empty, unless marked as accepting large forms (AiProviders.LimitsEmptyValues). */
export const limitsEmptyValues = (provider: string) => provider === 'anthropic' || provider === 'aws-bedrock'

export const isCloudProvider = (provider: string) => !LOCAL.includes(provider)
export const aiProviderName = (provider: string) => (Object.hasOwn(PROVIDERS, provider) ? PROVIDERS[provider as AiProvider].name : provider)

const CONNECTION_KEY = /^[a-z0-9][a-z0-9-]{1,63}$/
const AZURE_HOST = /^[a-z0-9][a-z0-9-]{0,62}\.(openai|services\.ai)\.azure\.com$/i
const GUID = /^[0-9a-f]{8}(-[0-9a-f]{4}){3}-[0-9a-f]{12}$/i
const MODEL = /^[A-Za-z0-9][A-Za-z0-9._:/-]{0,99}$/
const MAX_MODELS = 20
const HEADER_NAME = /^[A-Za-z0-9][A-Za-z0-9_-]{0,99}$/
const GOOGLE_PROJECT = /^[a-z][a-z0-9-]{4,28}[a-z0-9]$/
const AWS_REGION = /^[a-z]{2}(-[a-z]{2,12}){1,2}-[0-9]{1,2}$/
const AWS_KEY_ID = /^AKIA[A-Z0-9]{12,124}$/
/** AWS regions in EU countries. London (eu-west-2) and Zurich (eu-central-2) are in Europe but not in the EU. */
const AWS_EU_REGIONS = ['eu-central-1', 'eu-north-1', 'eu-south-1', 'eu-south-2', 'eu-west-1', 'eu-west-3']

export interface AiModelRow {
  name: string
  label: string
  kind: string
  largeForms?: boolean
  /** The model reads pictures (ADR 0090). */
  pictures?: boolean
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
  /** Custom REST endpoints only: the JSON to send and where the answer is in the reply. */
  requestTemplate: string
  answerPath: string
  /** The administrator confirmed that data may be processed outside the EU. Asked here only; the server keeps the location, not the tick. */
  outsideEuConfirmed: boolean
  /** all: every workflow (never for a cloud provider); chosen: the ones in workflowIds; none: no workflow. */
  scope: 'all' | 'chosen' | 'none'
  workflowIds: string[]
  allowMappings: boolean
  allowAssistant: boolean
  /** The same workflows may also use Run AI prompt, which can send any field its author names (ADR 0089). */
  allowPrompts: boolean
  /** Their Extract fields steps may also send pictures of scanned pages (ADR 0090). */
  allowPictures: boolean
  /** The same workflows may also use Check data with AI, which usually sends whole records (ADR 0091). */
  allowChecks: boolean
  /** Template authors may ask it for wording: field names and their own description (ADR 0093). */
  allowTemplateText: boolean
  /** A permission was changed in this dialog. Only then are they sent; otherwise the server keeps the saved ones (or the provider's defaults). */
  permissionsTouched: boolean
}

const blankModel = (provider: AiProvider): AiModelRow => ({ name: '', label: '', kind: PROVIDERS[provider].kind, ...(limitsEmptyValues(provider) ? { largeForms: false } : {}) })

/** Whether the choices allow processing outside the EU. Azure OpenAI's location is typed, so it can't be told there. */
export function outsideEu(form: Pick<AiForm, 'provider' | 'address' | 'models'>): boolean {
  if (form.provider === 'aws-bedrock') {
    const region = form.address.trim()
    return (region !== '' && !AWS_EU_REGIONS.includes(region)) || form.models.some((m) => m.name.trim().startsWith('global.'))
  }
  return PROVIDERS[form.provider].locations !== undefined && form.address !== '' && form.address !== 'eu'
}

/** What a new connection of a provider allows, as the server does it: the bank's own server everything, a cloud provider nothing. */
const defaults = (provider: AiProvider) => {
  const local = !isCloudProvider(provider)
  return { scope: local ? ('all' as const) : ('none' as const), workflowIds: [], allowMappings: local, allowAssistant: local, allowPrompts: local, allowPictures: local, allowChecks: local, allowTemplateText: local, permissionsTouched: false }
}

export const blankAi: AiForm = {
  key: '', provider: 'self-hosted', address: '', authType: 'none', tenantId: '', clientId: '', secret: '', models: [blankModel('self-hosted')], processingLocation: '', ...REST_EXAMPLE, outsideEuConfirmed: false, ...defaults('self-hosted'),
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
  requestTemplate: c.requestTemplate,
  answerPath: c.answerPath,
  outsideEuConfirmed: outsideEu({ provider: c.provider as AiProvider, address: c.address, models: c.models }), // confirmed when it was saved
  scope: c.allWorkflows ? 'all' : c.workflows.length > 0 ? 'chosen' : 'none',
  workflowIds: c.workflows.map((w) => w.id),
  allowMappings: c.allowMappings,
  allowAssistant: c.allowAssistant,
  allowPrompts: c.allowPrompts,
  allowPictures: c.allowPictures,
  allowChecks: c.allowChecks,
  allowTemplateText: c.allowTemplateText,
  permissionsTouched: false,
})

export type AiErrors = Record<string, string>

export function validateAi(form: AiForm, name: string, existing: AiConnectionDto | null): AiErrors {
  const errors: AiErrors = {}
  const azure = form.provider === 'azure-openai'
  if (!name.trim()) errors.name = 'Give the connection a name.'
  if (!existing && !CONNECTION_KEY.test(form.key)) errors.key = 'Lower-case letters, digits and hyphens, 2–64 characters.'
  const address = form.address.trim()
  if (PROVIDERS[form.provider].locations) {
    if (!address) errors.address = 'Choose where data is processed.'
  } else if (form.provider === 'aws-bedrock') {
    if (!AWS_REGION.test(address)) errors.address = 'Enter an AWS region, such as eu-central-1.'
  } else if (azure ? !AZURE_HOST.test(address) : !/^https:\/\/[^\s?#@]+$/i.test(address)) {
    errors.address = azure ? 'Enter the host name only, such as bank-ai.openai.azure.com.' : `Enter an address starting with https://, such as ${PROVIDERS[form.provider].address}.`
  }
  if (form.authType === 'entra') {
    if (!GUID.test(form.tenantId.trim())) errors.tenantId = 'Enter the Directory (tenant) ID.'
    if (!GUID.test(form.clientId.trim())) errors.clientId = 'Enter the Application (client) ID.'
  }
  if (form.provider === 'google-gemini' && !GOOGLE_PROJECT.test(form.tenantId.trim())) errors.tenantId = 'Enter the Google Cloud project id, such as bank-ai-prod.'
  if (form.provider === 'aws-bedrock' && !AWS_KEY_ID.test(form.clientId.trim())) errors.clientId = 'Enter the access key id, which starts with AKIA.'
  if (form.provider === 'custom-rest') {
    if (!isJsonObject(form.requestTemplate)) errors.requestTemplate = 'Write one JSON object. Pieces such as {{prompt}} go inside quotes.'
    if (!form.answerPath.trim()) errors.answerPath = 'Enter where the answer is in the reply, such as response.'
    if (form.authType === 'api-key' && !HEADER_NAME.test(form.clientId.trim())) errors.clientId = 'Enter the header name, such as X-API-Key.'
  }
  if (outsideEu(form) && !form.outsideEuConfirmed) errors.outsideEu = 'Confirm that the bank allows this, or choose a location in the EU.'
  const keepsSecret = keepsAiSecret(form, existing)
  if (form.authType !== 'none' && form.secret === '' && !keepsSecret) errors.secret = 'This sign-in needs a key or secret.'
  const names = form.models.map((m) => m.name.trim())
  if (names.length === 0) errors.models = 'List at least one approved model.'
  else if (names.some((n) => !MODEL.test(n))) errors.models = 'Each model needs a name: letters, digits and . _ : / -.'
  else if (new Set(names).size !== names.length) errors.models = 'Each model can be listed once.'
  if (azure && !form.processingLocation.trim()) errors.processingLocation = 'Write where the deployment processes data.'
  if (form.scope === 'chosen' && form.workflowIds.length === 0) errors.workflowIds = 'Choose at least one workflow.'
  return errors
}

/** The server checks the rest: the pieces, and names used twice. */
function isJsonObject(text: string): boolean {
  try {
    const value: unknown = JSON.parse(text)
    return typeof value === 'object' && value !== null && !Array.isArray(value)
  } catch {
    return false
  }
}

/** Whether the saved secret stays in use when none is typed. It belongs to its sign-in type and, for AWS, to its access key id. */
const keepsAiSecret = (form: AiForm, existing: AiConnectionDto | null) =>
  existing?.hasSecret === true && existing.authType === form.authType && (form.authType !== 'access-key' || existing.clientId === form.clientId.trim())

/** The request body. The secret is null when left empty and the permissions when untouched (the server keeps the saved ones). */
export function aiBody(form: AiForm, name: string) {
  const azure = form.provider === 'azure-openai'
  const entra = form.authType === 'entra'
  const touched = form.permissionsTouched
  const rest = form.provider === 'custom-rest'
  return {
    key: form.key,
    name: name.trim(),
    provider: form.provider,
    address: form.address.trim(),
    authType: form.authType,
    tenantId: entra || form.provider === 'google-gemini' ? form.tenantId.trim() : null,
    clientId: entra || form.provider === 'aws-bedrock' || (rest && form.authType === 'api-key') ? form.clientId.trim() : null, // Google's comes from the key file
    secret: form.authType === 'none' || form.secret === '' ? null : form.secret,
    clearSecret: null,
    models: form.models.map((m) => ({ name: m.name.trim(), label: m.label.trim(), kind: m.kind, ...(limitsEmptyValues(form.provider) ? { largeForms: m.largeForms === true } : {}), ...(rest ? {} : { pictures: m.pictures === true }) })),
    processingLocation: azure ? form.processingLocation.trim() : null,
    requestTemplate: rest ? form.requestTemplate.trim() : null,
    answerPath: rest ? form.answerPath.trim() : null,
    allWorkflows: touched ? form.scope === 'all' : null,
    workflowIds: !touched || form.scope === 'all' ? null : form.scope === 'chosen' ? form.workflowIds : [],
    allowMappings: touched ? form.allowMappings : null,
    allowAssistant: touched ? form.allowAssistant : null,
    allowPrompts: touched ? form.allowPrompts : null,
    allowPictures: touched ? form.allowPictures : null,
    allowChecks: touched ? form.allowChecks : null,
    allowTemplateText: touched ? form.allowTemplateText : null,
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

const SECRET_LABELS: Partial<Record<AiAuthType, string>> = { entra: 'Client secret', bearer: 'Token', 'service-account': 'Key file (JSON)', 'access-key': 'Secret access key' }

const LOCATION_HINTS: Partial<Record<AiProvider, string>> = {
  openai: 'Europe and United States work only for an OpenAI project created for that region; OpenAI must approve the account first.',
  anthropic: 'Anthropic offers no processing in the EU. For Claude in the EU, use AWS Bedrock with an eu. model id.',
  'google-gemini': 'Not every Gemini model is offered in the EU.',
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
  const aws = form.provider === 'aws-bedrock'
  const google = form.provider === 'google-gemini'
  const rest = form.provider === 'custom-rest'
  const info = PROVIDERS[form.provider]
  const providerName = info.name
  const largeForms = limitsEmptyValues(form.provider)
  const permit = (patch: Partial<AiForm>) => onChange({ ...patch, permissionsTouched: true })
  const setModel = (index: number, patch: Partial<AiModelRow>) => onChange({ models: form.models.map((m, i) => (i === index ? { ...m, ...patch } : m)) })
  const keepsSecret = keepsAiSecret(form, existing)
  return (
    <>
      <Field label="Provider" htmlFor="ai-provider" error={errors.provider} hint={existing ? 'It cannot change: create another connection instead.' : undefined}>
        <Select
          id="ai-provider"
          value={form.provider}
          disabled={!!existing}
          onChange={(e) => {
            const provider = e.target.value as AiProvider
            onChange({ provider, address: '', secret: '', tenantId: '', clientId: '', authType: PROVIDERS[provider].authType, models: [blankModel(provider)], outsideEuConfirmed: false, ...REST_EXAMPLE, ...defaults(provider) })
          }}
        >
          {GROUPS.map((g) => (
            <optgroup key={g.label} label={g.label}>
              {(Object.keys(PROVIDERS) as AiProvider[]).filter((p) => isCloudProvider(p) === g.cloud).map((p) => (
                <option key={p} value={p}>{PROVIDERS[p].name}</option>
              ))}
            </optgroup>
          ))}
        </Select>
      </Field>
      {cloud && (
        <p className="m-0 rounded-md bg-warn-soft px-3 py-2 text-[13px] text-ink">
          What is sent through this connection leaves the bank, and documents are not masked. Nothing is sent until you allow it below and the Worker has{' '}
          <code className="font-mono text-xs">AiConnections:CloudEnabled</code> on and <code className="font-mono text-xs">{form.provider}</code> in{' '}
          <code className="font-mono text-xs">AiConnections:CloudProviders</code>. Test connection tells you if it doesn't.
        </p>
      )}
      {google && (
        <Field label="Google Cloud project id" htmlFor="ai-tenant" error={errors.tenantId} hint="The project with Vertex AI switched on.">
          <Input id="ai-tenant" className="font-mono" value={form.tenantId} onChange={(e) => onChange({ tenantId: e.target.value })} aria-invalid={!!errors.tenantId} placeholder="bank-ai-prod" autoComplete="off" spellCheck={false} />
        </Field>
      )}
      {info.locations ? (
        <Field label="Where data is processed" htmlFor="ai-address" error={errors.address} hint={LOCATION_HINTS[form.provider]}>
          <Select id="ai-address" value={form.address} onChange={(e) => onChange({ address: e.target.value, outsideEuConfirmed: false })} aria-invalid={!!errors.address}>
            <option value="">Choose…</option>
            {info.locations.map((l) => (
              <option key={l.value} value={l.value}>{l.label}</option>
            ))}
          </Select>
        </Field>
      ) : aws ? (
        <Field label="AWS region" htmlFor="ai-address" error={errors.address} hint="Model ids that start with eu. are processed in the EU, ids without an area in this region, and ids that start with global. anywhere.">
          <Input id="ai-address" className="font-mono" value={form.address} onChange={(e) => onChange({ address: e.target.value.toLowerCase(), outsideEuConfirmed: false })} aria-invalid={!!errors.address} placeholder="eu-central-1" autoComplete="off" spellCheck={false} />
        </Field>
      ) : (
      <Field
        label={azure ? 'Resource host name' : rest ? 'Endpoint address' : 'Server address'}
        htmlFor="ai-address"
        error={errors.address}
        hint={azure ? 'From the Azure portal, without https:// or a path.' : `${info.hint} The server needs a private address, or its network listed on the Worker.`}
      >
        <Input id="ai-address" className="font-mono" value={form.address} onChange={(e) => onChange({ address: e.target.value })} aria-invalid={!!errors.address} placeholder={azure ? 'bank-ai.openai.azure.com' : info.address} autoComplete="off" spellCheck={false} />
      </Field>
      )}
      {rest && (
        <>
          <Field
            label="Request (JSON)"
            htmlFor="ai-request"
            error={errors.requestTemplate}
            hint={<>What Verso sends. Pieces, inside quotes: <code className="font-mono">{'{{model}}'}</code>, <code className="font-mono">{'{{system}}'}</code> (Verso’s instructions), <code className="font-mono">{'{{prompt}}'}</code> (the text), <code className="font-mono">{'{{messages}}'}</code> (both, as a chat list), <code className="font-mono">{'{{schema}}'}</code> (the JSON schema of the answer) and <code className="font-mono">{'{{maxTokens}}'}</code>. The example is the form of Ollama’s own API. The reply must be JSON in one piece, not streamed.</>}
          >
            <Textarea id="ai-request" className="min-h-40 font-mono text-[12.5px]" value={form.requestTemplate} maxLength={20000} onChange={(e) => onChange({ requestTemplate: e.target.value })} aria-invalid={!!errors.requestTemplate} spellCheck={false} />
          </Field>
          <Field label="Where the answer is in the reply" htmlFor="ai-answer" error={errors.answerPath} hint="Such as response, choices[0].message.content or [0].generated_text. The answer there must be the JSON object Verso asked for, or text that holds it.">
            <Input id="ai-answer" className="font-mono" value={form.answerPath} maxLength={200} onChange={(e) => onChange({ answerPath: e.target.value })} aria-invalid={!!errors.answerPath} placeholder="response" autoComplete="off" spellCheck={false} />
          </Field>
        </>
      )}
      {outsideEu(form) && (
        <div className="flex flex-col gap-1.5 rounded-md border border-warn/50 bg-warn-soft px-3 py-2 text-[13px] text-ink">
          <p className="m-0">With these choices, data can be processed outside the EU.</p>
          <label className="flex items-start gap-2">
            <input type="checkbox" className="mt-0.5" checked={form.outsideEuConfirmed} onChange={(e) => onChange({ outsideEuConfirmed: e.target.checked })} />
            The bank allows processing outside the EU for this connection
          </label>
          {errors.outsideEu && <p role="alert" className="m-0 text-xs text-err">{errors.outsideEu}</p>}
        </div>
      )}
      <div className="grid grid-cols-2 gap-3">
        <Field label="Sign-in" htmlFor="ai-auth" error={errors.authType}>
          <Select id="ai-auth" value={form.authType} onChange={(e) => onChange({ authType: e.target.value as AiAuthType, secret: '' })}>
            {!cloud && <option value="none">None</option>}
            {!cloud && <option value="bearer">Bearer token</option>}
            {!google && !aws && <option value="api-key">API key</option>}
            {google && <option value="service-account">Service account key</option>}
            {aws && <option value="access-key">Access key</option>}
            {azure && <option value="entra">Microsoft Entra application</option>}
          </Select>
        </Field>
        {form.authType !== 'none' && (
          <Field label={SECRET_LABELS[form.authType] ?? 'API key'} htmlFor="ai-secret" error={errors.secret} hint={keepsSecret ? 'Saved. Leave empty to keep it; typing replaces it.' : google ? 'Paste the whole JSON key file. Only the account and its private key are kept, encrypted.' : 'Stored encrypted on the server. Never shown again.'}>
            <Input id="ai-secret" type="password" autoComplete="new-password" value={form.secret} onChange={(e) => onChange({ secret: e.target.value })} aria-invalid={!!errors.secret} placeholder={keepsSecret ? '••••••••' : ''} />
          </Field>
        )}
      </div>
      {google && existing?.clientId && <p className="m-0 text-xs text-ink-3">Service account: <code className="font-mono">{existing.clientId}</code></p>}
      {aws && (
        <Field label="Access key id" htmlFor="ai-client" error={errors.clientId} hint="Of an IAM user that may only call the approved models (see the runbook). Another id needs its own secret key.">
          <Input id="ai-client" className="font-mono" value={form.clientId} onChange={(e) => onChange({ clientId: e.target.value })} aria-invalid={!!errors.clientId} placeholder="AKIA…" autoComplete="off" spellCheck={false} />
        </Field>
      )}
      {rest && form.authType === 'api-key' && (
        <Field label="Header name" htmlFor="ai-client" error={errors.clientId} hint="The header the endpoint takes its key in.">
          <Input id="ai-client" className="font-mono" value={form.clientId} onChange={(e) => onChange({ clientId: e.target.value })} aria-invalid={!!errors.clientId} placeholder="X-API-Key" autoComplete="off" spellCheck={false} />
        </Field>
      )}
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
        <Input id="ai-key" className="font-mono" value={form.key} disabled={!!existing} onChange={(e) => onChange({ key: e.target.value.toLowerCase() })} aria-invalid={!!errors.key} placeholder={info.key} />
      </Field>

      <fieldset className="m-0 flex flex-col gap-2 border-0 p-0">
        <legend className="mb-1 p-0 text-[12.5px] font-medium text-ink-2">Approved models</legend>
        {form.models.map((m, i) => (
          <div key={i} className="grid grid-cols-[1fr_1fr_7.5rem_auto] items-center gap-2">
            <Input aria-label={`Model ${i + 1} name`} className="font-mono" value={m.name} maxLength={100} onChange={(e) => setModel(i, { name: e.target.value })} placeholder={info.model} spellCheck={false} />
            <Input aria-label={`Model ${i + 1} label`} value={m.label} maxLength={100} onChange={(e) => setModel(i, { label: e.target.value })} placeholder="Label (optional)" />
            <Select aria-label={`Model ${i + 1} kind`} value={m.kind} onChange={(e) => setModel(i, { kind: e.target.value })}>
              <option value="standard">Standard</option>
              <option value="reasoning">Reasoning</option>
            </Select>
            <Button type="button" size="sm" variant="ghost" aria-label={`Remove model ${i + 1}`} disabled={form.models.length === 1} onClick={() => onChange({ models: form.models.filter((_, j) => j !== i) })}>
              <X />
            </Button>
            {form.provider !== 'custom-rest' && (
              <div className="col-span-4 flex flex-wrap gap-x-4 gap-y-1">
                <label className="flex items-center gap-1.5 text-xs text-ink-2">
                  <input type="checkbox" aria-label={`Model ${i + 1} reads pictures`} checked={m.pictures === true} onChange={(e) => setModel(i, { pictures: e.target.checked })} />
                  Reads pictures
                </label>
                {largeForms && (
                  <label className="flex items-center gap-1.5 text-xs text-ink-2">
                    <input type="checkbox" aria-label={`Model ${i + 1} accepts large forms`} checked={m.largeForms === true} onChange={(e) => setModel(i, { largeForms: e.target.checked })} />
                    Accepts large forms
                  </label>
                )}
              </div>
            )}
          </div>
        ))}
        <div>
          <Button type="button" size="sm" disabled={form.models.length >= MAX_MODELS} onClick={() => onChange({ models: [...form.models, blankModel(form.provider)] })}>
            <Plus /> Add model
          </Button>
        </div>
        <p className="m-0 text-xs text-ink-3">Steps can use only these.{azure ? ' The name is the deployment name.' : ''} Choose Reasoning for models that think before they answer, such as the o-series, GPT-5 and current Claude models.</p>
        {form.provider !== 'custom-rest' && <p className="m-0 text-xs text-ink-3">Tick “Reads pictures” only for a vision model. Extract fields needs one to read handwriting. Test connection then also sends a made-up picture.</p>}
        {largeForms && <p className="m-0 text-xs text-ink-3">Tick “Accepts large forms” only for a model whose documentation allows more than 16 values that may be empty. Without it, a step that asks for more is refused before anything is sent.</p>}
        {errors.models && <p role="alert" className="m-0 text-xs text-err">{errors.models}</p>}
      </fieldset>

      <fieldset className="m-0 flex flex-col gap-2.5 border-0 p-0">
        <legend className="mb-1 p-0 text-[12.5px] font-medium text-ink-2">What may use it</legend>
        {cloud ? (
          <ConfirmedSwitch
            checked={form.scope !== 'none'}
            label="Allow chosen workflows"
            groupLabel="Confirm workflows"
            question={`The AI steps of the workflows you choose will send the text of their documents and the facts they list to ${providerName}, outside the bank. Names and account numbers are not masked. Each request is recorded in the audit.`}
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
              checked={form.allowPrompts}
              label="Allow Run AI prompt in those workflows"
              groupLabel="Confirm Run AI prompt"
              question={`Authors of the workflows chosen above write their own prompts. A prompt can send any field of the run's data and the document's text to ${providerName}, outside the bank. Nothing is masked. Each request is recorded in the audit.`}
              allow="Allow Run AI prompt"
              keep="Keep it off"
              onChange={(allowPrompts) => permit({ allowPrompts })}
            />
            <ConfirmedSwitch
              checked={form.allowChecks}
              label="Allow Check data with AI in those workflows"
              groupLabel="Confirm Check data with AI"
              question={`Authors of the workflows chosen above choose the data to check, which is often the whole record with names, addresses and account numbers. It goes to ${providerName}, outside the bank. Nothing is masked. Each request is recorded in the audit.`}
              allow="Allow Check data with AI"
              keep="Keep it off"
              onChange={(allowChecks) => permit({ allowChecks })}
            />
            <ConfirmedSwitch
              checked={form.allowPictures}
              label="Allow page pictures in those workflows"
              groupLabel="Confirm page pictures"
              question={`Extract fields steps that read handwriting will send pictures of whole scanned pages to ${providerName}, outside the bank, with every signature, photo and note on them. Nothing is masked. Each request is recorded in the audit.`}
              allow="Allow page pictures"
              keep="Keep it off"
              onChange={(allowPictures) => permit({ allowPictures })}
            />
            <ConfirmedSwitch
              checked={form.allowMappings}
              label="Allow Suggest mappings"
              groupLabel="Confirm Suggest mappings"
              question={`When a workflow author asks for suggestions, field names will go to ${providerName}: source and template fields, database parameters, column headers and partner form fields. Values are never sent.`}
              allow="Allow Suggest mappings"
              keep="Keep it off"
              onChange={(allowMappings) => permit({ allowMappings })}
            />
            <ConfirmedSwitch
              checked={form.allowTemplateText}
              label="Allow Write with AI"
              groupLabel="Confirm Write with AI"
              question={`When a template author asks for a text, their description and the names of the fields they tick will go to ${providerName}. Sample data is never sent, but Verso can't tell whether an author types customer details into the description.`}
              allow="Allow Write with AI"
              keep="Keep it off"
              onChange={(allowTemplateText) => permit({ allowTemplateText })}
            />
            <ConfirmedSwitch
              checked={form.allowAssistant}
              label="Allow the Assistant"
              groupLabel="Confirm the Assistant"
              question={`Every question to the Assistant will go to ${providerName} with what the person can see: run failures, template and workflow structure, archive metadata and, for Auditors and Administrators, run data with personal data masked.`}
              allow="Allow the Assistant"
              keep="Keep it off"
              onChange={(allowAssistant) => permit({ allowAssistant })}
            />
          </>
        ) : (
          <>
            <Switch checked={form.allowPrompts} onCheckedChange={(allowPrompts) => permit({ allowPrompts })} label="Allow Run AI prompt in those workflows" />
            <Switch checked={form.allowChecks} onCheckedChange={(allowChecks) => permit({ allowChecks })} label="Allow Check data with AI in those workflows" />
            {form.provider !== 'custom-rest' && <Switch checked={form.allowPictures} onCheckedChange={(allowPictures) => permit({ allowPictures })} label="Allow page pictures in those workflows" />}
            <Switch checked={form.allowMappings} onCheckedChange={(allowMappings) => permit({ allowMappings })} label="Allow Suggest mappings" />
            <Switch checked={form.allowTemplateText} onCheckedChange={(allowTemplateText) => permit({ allowTemplateText })} label="Allow Write with AI" />
            <Switch checked={form.allowAssistant} onCheckedChange={(allowAssistant) => permit({ allowAssistant })} label="Allow the Assistant" />
          </>
        )}
      </fieldset>
      {errors.form && <p role="alert" className="text-[13px] text-err">{errors.form}</p>}
    </>
  )
}
