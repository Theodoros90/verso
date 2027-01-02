import { Field, Input, Textarea } from '@/components/ui/form'
import { ApiError } from '@/lib/api/client'
import type { AzureBlobConnectionDto } from '@/lib/api/generated'

import { ConfirmedSwitch } from './FtpsFields'

/** Azure Blob connection form shared by "New connection" (Authentication: Azure Blob Storage) and "Configure" on an Azure Blob Storage card (ADR 0098). */

export const AZURE_BLOB_AUTH = 'Azure Blob Storage'

const CONNECTION_KEY = /^[a-z0-9][a-z0-9-]{1,63}$/
const GUID = /^[0-9a-f]{8}(-[0-9a-f]{4}){3}-[0-9a-f]{12}$/i
const ACCOUNT = /^[a-z0-9]{3,24}$/
const CONTAINER = /^(?=.{3,63}$)[a-z0-9]+(-[a-z0-9]+)*$/
const MAX_CONTAINERS = 20

export interface AzureBlobForm {
  key: string
  tenantId: string
  clientId: string
  clientSecret: string
  clearClientSecret: boolean
  /** The storage account's name, not its address. */
  account: string
  /** One name per line. */
  containers: string
  timeoutSeconds: string
  allowReading: boolean
  /** The switch was changed in this dialog. Only then is allowReading sent when saving an existing connection. */
  readingTouched: boolean
}

export const blankAzureBlob: AzureBlobForm = {
  key: '', tenantId: '', clientId: '', clientSecret: '', clearClientSecret: false, account: '', containers: '', timeoutSeconds: '30', allowReading: false, readingTouched: true,
}

export const toAzureBlobForm = (c: AzureBlobConnectionDto): AzureBlobForm => ({
  key: c.key,
  tenantId: c.tenantId,
  clientId: c.clientId,
  clientSecret: '', // never filled in: the saved secret is not sent to the browser
  clearClientSecret: false,
  account: c.account,
  containers: c.containers.join('\n'),
  timeoutSeconds: String(c.timeoutSeconds),
  allowReading: c.allowReading,
  readingTouched: false,
})

const containersOf = (text: string) => text.split('\n').map((s) => s.trim()).filter(Boolean)

export type AzureBlobErrors = Record<string, string>

export function validateAzureBlob(form: AzureBlobForm, name: string, existing: boolean): AzureBlobErrors {
  const errors: AzureBlobErrors = {}
  if (!name.trim()) errors.name = 'Give the connection a name.'
  if (!existing && !CONNECTION_KEY.test(form.key)) errors.key = 'Lower-case letters, digits and hyphens, 2–64 characters.'
  if (!GUID.test(form.tenantId.trim())) errors.tenantId = 'Enter the directory (tenant) id, a GUID.'
  if (!GUID.test(form.clientId.trim())) errors.clientId = 'Enter the application (client) id, a GUID.'
  if (!ACCOUNT.test(form.account.trim())) errors.account = 'Enter the account\'s name only, such as bankdocuments: 3–24 lower-case letters and digits.'
  const containers = containersOf(form.containers)
  const wrong = containers.findIndex((s) => !CONTAINER.test(s))
  if (containers.length === 0) errors.containers = 'Enter at least one container. Workflows can read only the containers listed here.'
  else if (containers.length > MAX_CONTAINERS) errors.containers = `At most ${MAX_CONTAINERS} containers.`
  else if (wrong >= 0) errors.containers = `Line ${wrong + 1} must be a container's name such as loan-documents: lower-case letters, digits and single hyphens.`
  const timeout = Number(form.timeoutSeconds)
  if (!Number.isInteger(timeout) || timeout < 1 || timeout > 120) errors.timeoutSeconds = '1–120 seconds.'
  return errors
}

/** The request body. The client secret is null when left empty (the server keeps the saved one). */
export function azureBlobBody(form: AzureBlobForm, name: string) {
  return {
    key: form.key,
    name: name.trim(),
    tenantId: form.tenantId.trim(),
    clientId: form.clientId.trim(),
    account: form.account.trim(),
    containers: containersOf(form.containers),
    timeoutSeconds: Number(form.timeoutSeconds),
    clientSecret: form.clientSecret === '' ? null : form.clientSecret,
    clearClientSecret: form.clearClientSecret,
    allowReading: form.readingTouched ? form.allowReading : null, // null: the server keeps the saved value
  }
}

export function azureBlobErrorsOf(error: unknown, fallback: string): AzureBlobErrors {
  if (error instanceof ApiError) {
    if (error.code === 'azure_blob_connection.key_taken') return { key: 'A connection with this key already exists.' }
    const out: AzureBlobErrors = {}
    for (const [field, messages] of Object.entries(error.problem.errors ?? {})) {
      if (messages[0]) out[field.charAt(0).toLowerCase() + field.slice(1)] = messages[0]
    }
    return Object.keys(out).length > 0 ? out : { form: error.message }
  }
  return { form: fallback }
}

/** The fields (no name: the dialog above owns it). `existing` is the connection being edited, or null for a new one. */
export function AzureBlobFields({ form, errors, existing, onChange }: {
  form: AzureBlobForm
  errors: AzureBlobErrors
  existing: AzureBlobConnectionDto | null
  onChange: (patch: Partial<AzureBlobForm>) => void
}) {
  return (
    <>
      <Field label="Directory (tenant) id" htmlFor="ab-tenant" error={errors.tenantId}>
        <Input id="ab-tenant" className="font-mono" value={form.tenantId} onChange={(e) => onChange({ tenantId: e.target.value })} aria-invalid={!!errors.tenantId} autoComplete="off" spellCheck={false} />
      </Field>
      <Field label="Application (client) id" htmlFor="ab-client" error={errors.clientId} hint="The application registered in the bank's Microsoft Entra ID for Verso.">
        <Input id="ab-client" className="font-mono" value={form.clientId} onChange={(e) => onChange({ clientId: e.target.value })} aria-invalid={!!errors.clientId} autoComplete="off" spellCheck={false} />
      </Field>
      <Field label="Client secret" htmlFor="ab-secret" error={errors.clientSecret} hint={existing?.hasClientSecret ? 'Saved. Leave empty to keep it; typing replaces it.' : 'Stored encrypted on the server. Never shown again.'}>
        <Input id="ab-secret" type="password" autoComplete="new-password" value={form.clientSecret} onChange={(e) => onChange({ clientSecret: e.target.value, clearClientSecret: false })} placeholder={existing?.hasClientSecret ? '••••••••' : ''} />
      </Field>
      {existing?.hasClientSecret && (
        <label className="inline-flex items-center gap-2 text-[13px] text-ink-2">
          <input type="checkbox" className="size-4 accent-cyan" checked={form.clearClientSecret} onChange={(e) => onChange({ clearClientSecret: e.target.checked, clientSecret: '' })} />
          Remove the saved client secret
        </label>
      )}
      <Field label="Storage account" htmlFor="ab-account" error={errors.account} hint="Its name only. Verso builds the address: name.blob.core.windows.net.">
        <Input id="ab-account" className="font-mono" value={form.account} onChange={(e) => onChange({ account: e.target.value.toLowerCase() })} aria-invalid={!!errors.account} placeholder="bankdocuments" autoComplete="off" spellCheck={false} />
      </Field>
      <Field label="Containers" htmlFor="ab-containers" error={errors.containers} hint="One name per line, at most 20. Workflows can read only these containers.">
        <Textarea id="ab-containers" rows={3} className="font-mono" value={form.containers} onChange={(e) => onChange({ containers: e.target.value })} aria-invalid={!!errors.containers} placeholder="loan-documents" spellCheck={false} />
      </Field>
      <div className="grid grid-cols-[1fr_8rem] gap-3">
        <Field label="Connection key" htmlFor="ab-key" error={errors.key} hint="A short name for this connection in workflows. It cannot change.">
          <Input id="ab-key" className="font-mono" value={form.key} disabled={!!existing} onChange={(e) => onChange({ key: e.target.value.toLowerCase() })} aria-invalid={!!errors.key} placeholder="bank-blob" />
        </Field>
        <Field label="Timeout (seconds)" htmlFor="ab-timeout" error={errors.timeoutSeconds}>
          <Input id="ab-timeout" inputMode="numeric" value={form.timeoutSeconds} onChange={(e) => onChange({ timeoutSeconds: e.target.value.replace(/\D/g, '') })} aria-invalid={!!errors.timeoutSeconds} />
        </Field>
      </div>
      <ConfirmedSwitch
        checked={form.allowReading}
        label="Allow workflows to read"
        groupLabel="Confirm reading"
        question="Workflows will be able to copy files from the listed containers into Verso. Verso never changes, moves or deletes anything in Azure Blob Storage."
        allow="Allow reading"
        keep="Keep reading off"
        onChange={(allowReading) => onChange({ allowReading, readingTouched: true })}
      />
      <p className="m-0 text-xs text-ink-3">The application's role in Azure is the real protection: give it Storage Blob Data Reader on these containers only, not on the whole account.</p>
      {errors.form && <p role="alert" className="text-[13px] text-err">{errors.form}</p>}
    </>
  )
}
