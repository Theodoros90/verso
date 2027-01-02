import { Field, Input, Textarea } from '@/components/ui/form'
import { ApiError } from '@/lib/api/client'
import type { SharePointConnectionDto } from '@/lib/api/generated'

import { ConfirmedSwitch } from './FtpsFields'

/** SharePoint connection form shared by "New connection" (Authentication: SharePoint Online) and "Configure" on a SharePoint card (ADR 0097). */

export const SHAREPOINT_AUTH = 'SharePoint Online'

const CONNECTION_KEY = /^[a-z0-9][a-z0-9-]{1,63}$/
const GUID = /^[0-9a-f]{8}(-[0-9a-f]{4}){3}-[0-9a-f]{12}$/i
const SITE = /^https:\/\/[a-z0-9-]+\.sharepoint\.com(\/(sites|teams)(\/[a-z0-9._~-]+)+)?\/?$/i
const MAX_SITES = 20

export interface SharePointForm {
  key: string
  tenantId: string
  clientId: string
  clientSecret: string
  clearClientSecret: boolean
  /** One address per line. */
  sites: string
  timeoutSeconds: string
  allowReading: boolean
  /** The switch was changed in this dialog. Only then is allowReading sent when saving an existing connection. */
  readingTouched: boolean
}

export const blankSharePoint: SharePointForm = {
  key: '', tenantId: '', clientId: '', clientSecret: '', clearClientSecret: false, sites: '', timeoutSeconds: '30', allowReading: false, readingTouched: true,
}

export const toSharePointForm = (c: SharePointConnectionDto): SharePointForm => ({
  key: c.key,
  tenantId: c.tenantId,
  clientId: c.clientId,
  clientSecret: '', // never filled in: the saved secret is not sent to the browser
  clearClientSecret: false,
  sites: c.sites.join('\n'),
  timeoutSeconds: String(c.timeoutSeconds),
  allowReading: c.allowReading,
  readingTouched: false,
})

const sitesOf = (text: string) => text.split('\n').map((s) => s.trim()).filter(Boolean)

export type SharePointErrors = Record<string, string>

export function validateSharePoint(form: SharePointForm, name: string, existing: boolean): SharePointErrors {
  const errors: SharePointErrors = {}
  if (!name.trim()) errors.name = 'Give the connection a name.'
  if (!existing && !CONNECTION_KEY.test(form.key)) errors.key = 'Lower-case letters, digits and hyphens, 2–64 characters.'
  if (!GUID.test(form.tenantId.trim())) errors.tenantId = 'Enter the directory (tenant) id, a GUID.'
  if (!GUID.test(form.clientId.trim())) errors.clientId = 'Enter the application (client) id, a GUID.'
  const sites = sitesOf(form.sites)
  const wrong = sites.findIndex((s) => !SITE.test(s))
  if (sites.length === 0) errors.sites = 'Enter at least one site. Workflows can read only the sites listed here.'
  else if (sites.length > MAX_SITES) errors.sites = `At most ${MAX_SITES} sites.`
  else if (wrong >= 0) errors.sites = `Line ${wrong + 1} must be a site address such as https://bank.sharepoint.com/sites/Loans.`
  const timeout = Number(form.timeoutSeconds)
  if (!Number.isInteger(timeout) || timeout < 1 || timeout > 120) errors.timeoutSeconds = '1–120 seconds.'
  return errors
}

/** The request body. The client secret is null when left empty (the server keeps the saved one). */
export function sharePointBody(form: SharePointForm, name: string) {
  return {
    key: form.key,
    name: name.trim(),
    tenantId: form.tenantId.trim(),
    clientId: form.clientId.trim(),
    sites: sitesOf(form.sites),
    timeoutSeconds: Number(form.timeoutSeconds),
    clientSecret: form.clientSecret === '' ? null : form.clientSecret,
    clearClientSecret: form.clearClientSecret,
    allowReading: form.readingTouched ? form.allowReading : null, // null: the server keeps the saved value
  }
}

export function sharePointErrorsOf(error: unknown, fallback: string): SharePointErrors {
  if (error instanceof ApiError) {
    if (error.code === 'sharepoint_connection.key_taken') return { key: 'A connection with this key already exists.' }
    const out: SharePointErrors = {}
    for (const [field, messages] of Object.entries(error.problem.errors ?? {})) {
      if (messages[0]) out[field.charAt(0).toLowerCase() + field.slice(1)] = messages[0]
    }
    return Object.keys(out).length > 0 ? out : { form: error.message }
  }
  return { form: fallback }
}

/** The fields (no name: the dialog above owns it). `existing` is the connection being edited, or null for a new one. */
export function SharePointFields({ form, errors, existing, onChange }: {
  form: SharePointForm
  errors: SharePointErrors
  existing: SharePointConnectionDto | null
  onChange: (patch: Partial<SharePointForm>) => void
}) {
  return (
    <>
      <Field label="Directory (tenant) id" htmlFor="sp-tenant" error={errors.tenantId}>
        <Input id="sp-tenant" className="font-mono" value={form.tenantId} onChange={(e) => onChange({ tenantId: e.target.value })} aria-invalid={!!errors.tenantId} autoComplete="off" spellCheck={false} />
      </Field>
      <Field label="Application (client) id" htmlFor="sp-client" error={errors.clientId} hint="The application registered in the bank's Microsoft Entra ID for Verso.">
        <Input id="sp-client" className="font-mono" value={form.clientId} onChange={(e) => onChange({ clientId: e.target.value })} aria-invalid={!!errors.clientId} autoComplete="off" spellCheck={false} />
      </Field>
      <Field label="Client secret" htmlFor="sp-secret" error={errors.clientSecret} hint={existing?.hasClientSecret ? 'Saved. Leave empty to keep it; typing replaces it.' : 'Stored encrypted on the server. Never shown again.'}>
        <Input id="sp-secret" type="password" autoComplete="new-password" value={form.clientSecret} onChange={(e) => onChange({ clientSecret: e.target.value, clearClientSecret: false })} placeholder={existing?.hasClientSecret ? '••••••••' : ''} />
      </Field>
      {existing?.hasClientSecret && (
        <label className="inline-flex items-center gap-2 text-[13px] text-ink-2">
          <input type="checkbox" className="size-4 accent-cyan" checked={form.clearClientSecret} onChange={(e) => onChange({ clearClientSecret: e.target.checked, clientSecret: '' })} />
          Remove the saved client secret
        </label>
      )}
      <Field label="Sites" htmlFor="sp-sites" error={errors.sites} hint="One address per line, at most 20. Workflows can read only these sites.">
        <Textarea id="sp-sites" rows={3} className="font-mono" value={form.sites} onChange={(e) => onChange({ sites: e.target.value })} aria-invalid={!!errors.sites} placeholder="https://bank.sharepoint.com/sites/Loans" spellCheck={false} />
      </Field>
      <div className="grid grid-cols-[1fr_8rem] gap-3">
        <Field label="Connection key" htmlFor="sp-key" error={errors.key} hint="A short name for this connection in workflows. It cannot change.">
          <Input id="sp-key" className="font-mono" value={form.key} disabled={!!existing} onChange={(e) => onChange({ key: e.target.value.toLowerCase() })} aria-invalid={!!errors.key} placeholder="bank-sharepoint" />
        </Field>
        <Field label="Timeout (seconds)" htmlFor="sp-timeout" error={errors.timeoutSeconds}>
          <Input id="sp-timeout" inputMode="numeric" value={form.timeoutSeconds} onChange={(e) => onChange({ timeoutSeconds: e.target.value.replace(/\D/g, '') })} aria-invalid={!!errors.timeoutSeconds} />
        </Field>
      </div>
      <ConfirmedSwitch
        checked={form.allowReading}
        label="Allow workflows to read"
        groupLabel="Confirm reading"
        question="Workflows will be able to copy files from the listed sites into Verso. Verso never changes, moves or deletes anything in SharePoint."
        allow="Allow reading"
        keep="Keep reading off"
        onChange={(allowReading) => onChange({ allowReading, readingTouched: true })}
      />
      <p className="m-0 text-xs text-ink-3">The application's permission is the real protection: grant it Sites.Selected with the read role on these sites only.</p>
      {errors.form && <p role="alert" className="text-[13px] text-err">{errors.form}</p>}
    </>
  )
}
