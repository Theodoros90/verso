import { useEffect, useRef, useState } from 'react'

import { Button } from '@/components/ui/button'
import { Field, Input, Select, Switch, Textarea } from '@/components/ui/form'
import { ApiError } from '@/lib/api/client'
import type { ApiConnectionDto } from '@/lib/api/generated'

/** HTTP API connection form shared by "New connection" (Authentication: HTTP API) and "Configure" on an API card (ADR 0017). */

export const API_AUTH = 'HTTP API'

export type ApiAuthType = 'None' | 'ApiKeyHeader' | 'ApiKeyQuery' | 'Bearer' | 'Basic' | 'OAuthClientCredentials' | 'OAuthCertificate'

export const API_AUTH_TYPES: { id: ApiAuthType; name: string }[] = [
  { id: 'None', name: 'No authentication' },
  { id: 'ApiKeyHeader', name: 'API key in a header' },
  { id: 'ApiKeyQuery', name: 'API key in the address (query)' },
  { id: 'Bearer', name: 'Bearer token' },
  { id: 'Basic', name: 'Basic (user name and password)' },
  { id: 'OAuthClientCredentials', name: 'OAuth 2.0 client credentials' },
  { id: 'OAuthCertificate', name: 'OAuth 2.0 with a certificate (NetSuite)' },
]

/** An access token is asked for at the token URL before the call. */
const usesToken = (t: ApiAuthType) => t === 'OAuthClientCredentials' || t === 'OAuthCertificate'

export const authTypeName = (id: string) => API_AUTH_TYPES.find((a) => a.id === id)?.name ?? id

const CONNECTION_KEY = /^[a-z0-9][a-z0-9-]{1,63}$/
const HEADER_NAME = /^[A-Za-z0-9][A-Za-z0-9_-]{0,63}$/
const CERTIFICATE_ID = /^[A-Za-z0-9_-]{1,100}$/
const QUERY_NAME = /^[A-Za-z0-9_.[\]-]{1,64}$/

export interface ApiForm {
  key: string
  baseUrl: string
  testPath: string
  authType: ApiAuthType
  authName: string
  tokenUrl: string
  scope: string
  /** OAuth with a certificate (ADR 0096): the id the API shows for the uploaded certificate. */
  certificateId: string
  secret: string
  clearSecret: boolean
  timeoutSeconds: string
  /** Deliver via API steps may POST through this connection (ADR 0041). */
  allowSending: boolean
  /** The switch was changed in this dialog. Only then is allowSending sent when saving an existing connection, so an unrelated edit never overwrites a change made by someone else. */
  sendingTouched: boolean
  /** Deliver via API steps may also PUT, PATCH and DELETE (ADR 0081). Touched as above. */
  allowModifying: boolean
  modifyingTouched: boolean
  /** An ERP connector may read records on a schedule (ADR 0096). Touched as above. */
  allowReading: boolean
  readingTouched: boolean
}

export const blankApi: ApiForm = { key: '', baseUrl: '', testPath: '', authType: 'None', authName: '', tokenUrl: '', scope: '', certificateId: '', secret: '', clearSecret: false, timeoutSeconds: '15', allowSending: false, sendingTouched: true, allowModifying: false, modifyingTouched: true, allowReading: false, readingTouched: true }

const asAuth = (t: string): ApiAuthType => (API_AUTH_TYPES.some((a) => a.id === t) ? (t as ApiAuthType) : 'None')

export const toApiForm = (c: ApiConnectionDto): ApiForm => ({
  key: c.key,
  baseUrl: c.baseUrl,
  testPath: c.testPath,
  authType: asAuth(c.authType),
  authName: c.authName,
  tokenUrl: c.tokenUrl,
  scope: c.scope,
  certificateId: c.certificateId ?? '',
  secret: '', // never filled in: the saved secret is not sent to the browser
  clearSecret: false,
  timeoutSeconds: String(c.timeoutSeconds),
  allowSending: c.allowSending === true,
  sendingTouched: false,
  allowModifying: c.allowModifying === true,
  modifyingTouched: false,
  allowReading: c.allowReading === true,
  readingTouched: false,
})

/**
 * A pasted full address such as https://api.frankfurter.dev/v1/latest?base=EUR becomes the base address (everything up to the last "/" before
 * the query) and the test path (the last segment and the query). Without a query the address is left as it is.
 */
export function splitFullUrl(url: string): { baseUrl: string; testPath: string } | null {
  const trimmed = url.trim()
  const q = trimmed.indexOf('?')
  if (q < 0) return null
  const beforeQuery = trimmed.slice(0, q)
  const lastSlash = beforeQuery.lastIndexOf('/')
  if (lastSlash < 0 || beforeQuery.slice(0, lastSlash).endsWith('/') || !/^https?:\/\/[^/]+\/./.test(beforeQuery)) return null
  return { baseUrl: beforeQuery.slice(0, lastSlash), testPath: trimmed.slice(lastSlash) }
}

const isHttps = (u: string, allowQuery: boolean) => {
  try {
    const url = new URL(u.trim())
    return url.protocol === 'https:' && url.username === '' && url.password === '' && url.hash === '' && (allowQuery || url.search === '')
  } catch {
    return false
  }
}

export type ApiErrors = Record<string, string>

export function validateApi(form: ApiForm, name: string, existing: boolean): ApiErrors {
  const errors: ApiErrors = {}
  if (!name.trim()) errors.name = 'Give the connection a name.'
  if (!existing && !CONNECTION_KEY.test(form.key)) errors.key = 'Lower-case letters, digits and hyphens, 2–64 characters.'
  if (!isHttps(form.baseUrl, false)) errors.baseUrl = 'Enter the base address starting with https:// (no login and no ? query), such as https://api.example.com/v1.'
  if (!form.testPath.startsWith('/') || form.testPath.startsWith('//') || /\s/.test(form.testPath)) errors.testPath = 'Enter the test request path starting with /, such as /status or /latest?base=EUR (no spaces).'
  const name2 = form.authName.trim()
  if (form.authType === 'ApiKeyHeader' && !HEADER_NAME.test(name2)) errors.authName = 'Enter the header name, such as X-API-Key.'
  if (form.authType === 'ApiKeyQuery' && !QUERY_NAME.test(name2)) errors.authName = 'Enter the query parameter name, such as api_key.'
  if (form.authType === 'Basic' && (name2 === '' || name2.includes(':'))) errors.authName = 'Enter the user name (no colon).'
  if (form.authType === 'OAuthCertificate' && !CERTIFICATE_ID.test(form.certificateId.trim())) errors.certificateId = 'Enter the certificate id the API shows for the uploaded certificate.'
  if (usesToken(form.authType)) {
    if (name2 === '') errors.authName = 'Enter the client id.'
    if (!isHttps(form.tokenUrl, true)) errors.tokenUrl = 'Enter the token endpoint address starting with https://.'
  }
  return errors
}

/** The request body. The secret is null when left empty (the server keeps the saved one). */
export function apiBody(form: ApiForm, name: string) {
  const needsName = form.authType !== 'None' && form.authType !== 'Bearer'
  return {
    key: form.key,
    name: name.trim(),
    baseUrl: form.baseUrl.trim(),
    testPath: form.testPath.trim(),
    authType: form.authType,
    authName: needsName ? form.authName.trim() : '',
    tokenUrl: usesToken(form.authType) ? form.tokenUrl.trim() : '',
    scope: usesToken(form.authType) ? form.scope.trim() : '',
    certificateId: form.authType === 'OAuthCertificate' ? form.certificateId.trim() : '',
    timeoutSeconds: Number(form.timeoutSeconds),
    secret: form.authType === 'None' || form.secret === '' ? null : form.secret,
    clearSecret: form.clearSecret,
    allowSending: form.sendingTouched ? form.allowSending : null, // null: the server keeps the saved value
    allowModifying: form.modifyingTouched ? form.allowModifying : null,
    allowReading: form.readingTouched ? form.allowReading : null,
  }
}

export function apiErrorsOf(error: unknown, fallback: string): ApiErrors {
  if (error instanceof ApiError) {
    if (error.code === 'api_connection.key_taken') return { key: 'A connection with this key already exists.' }
    const out: ApiErrors = {}
    for (const [field, messages] of Object.entries(error.problem.errors ?? {})) {
      if (messages[0]) out[field.charAt(0).toLowerCase() + field.slice(1)] = messages[0]
    }
    return Object.keys(out).length > 0 ? out : { form: error.message }
  }
  return { form: fallback }
}

/** The fields (no name: the dialog above owns it). `existing` is the connection being edited, or null for a new one. */
export function ApiFields({
  form,
  errors,
  existing,
  onChange,
}: {
  form: ApiForm
  errors: ApiErrors
  existing: ApiConnectionDto | null
  onChange: (patch: Partial<ApiForm>) => void
}) {
  const t = form.authType
  const nameLabel = t === 'ApiKeyHeader' ? 'Header name' : t === 'ApiKeyQuery' ? 'Query parameter name' : t === 'Basic' ? 'User name' : 'Client id'
  const namePlaceholder = t === 'ApiKeyHeader' ? 'X-API-Key' : t === 'ApiKeyQuery' ? 'api_key' : ''
  const secretLabel = t === 'Bearer' ? 'Bearer token' : t === 'Basic' ? 'Password' : t === 'OAuthClientCredentials' ? 'Client secret' : t === 'OAuthCertificate' ? 'Private key (PEM)' : 'API key'
  const [confirmingSending, setConfirmingSending] = useState(false)
  const [confirmingModifying, setConfirmingModifying] = useState(false)
  const [confirmingReading, setConfirmingReading] = useState(false)
  const keepOff = useRef<HTMLButtonElement>(null)
  useEffect(() => {
    if (!confirmingSending && !confirmingModifying && !confirmingReading) return
    keepOff.current?.focus() // the safe choice has focus
    // Escape cancels the question only; the window listener runs before the dialog's own Escape handling.
    const onKey = (e: KeyboardEvent) => {
      if (e.key !== 'Escape') return
      e.stopPropagation()
      setConfirmingSending(false)
      setConfirmingModifying(false)
      setConfirmingReading(false)
    }
    window.addEventListener('keydown', onKey, true)
    return () => window.removeEventListener('keydown', onKey, true)
  }, [confirmingSending, confirmingModifying, confirmingReading])
  return (
    <>
      <Field
        label="Base address"
        htmlFor="api-base"
        error={errors.baseUrl}
        hint="https only. You can paste a full address with a query; it is split into the base and the test path."
      >
        <Input
          id="api-base"
          className="font-mono"
          value={form.baseUrl}
          onChange={(e) => onChange({ baseUrl: e.target.value })}
          onBlur={() => {
            const split = splitFullUrl(form.baseUrl)
            if (split && form.testPath === '') onChange(split)
          }}
          aria-invalid={!!errors.baseUrl}
          placeholder="https://api.frankfurter.dev/v1"
          autoComplete="off"
        />
      </Field>
      <Field label="Test request path" htmlFor="api-path" error={errors.testPath} hint="The one GET that Test connection sends, added to the base address.">
        <Input id="api-path" className="font-mono" value={form.testPath} onChange={(e) => onChange({ testPath: e.target.value })} aria-invalid={!!errors.testPath} placeholder="/latest?base=EUR&symbols=USD,GBP" autoComplete="off" />
      </Field>
      <div className="grid grid-cols-[1fr_8rem] gap-3">
        <Field label="API credentials" htmlFor="api-auth">
          <Select id="api-auth" value={form.authType} onChange={(e) => onChange({ authType: e.target.value as ApiAuthType, clearSecret: false, secret: '' })}>
            {API_AUTH_TYPES.map((a) => (
              <option key={a.id} value={a.id}>
                {a.name}
              </option>
            ))}
          </Select>
        </Field>
        <Field label="Timeout (seconds)" htmlFor="api-timeout" error={errors.timeoutSeconds}>
          <Input id="api-timeout" inputMode="numeric" value={form.timeoutSeconds} onChange={(e) => onChange({ timeoutSeconds: e.target.value.replace(/\D/g, '') })} />
        </Field>
      </div>
      {t !== 'None' && t !== 'Bearer' && (
        <Field label={nameLabel} htmlFor="api-authname" error={errors.authName}>
          <Input id="api-authname" className="font-mono" value={form.authName} onChange={(e) => onChange({ authName: e.target.value })} aria-invalid={!!errors.authName} placeholder={namePlaceholder} autoComplete="off" />
        </Field>
      )}
      {usesToken(t) && (
        <>
          <Field label="Token URL" htmlFor="api-token" error={errors.tokenUrl} hint="Where the access token is requested. https only.">
            <Input id="api-token" className="font-mono" value={form.tokenUrl} onChange={(e) => onChange({ tokenUrl: e.target.value })} aria-invalid={!!errors.tokenUrl} placeholder="https://auth.example.com/oauth/token" autoComplete="off" />
          </Field>
          {t === 'OAuthCertificate' && (
            <Field label="Certificate id" htmlFor="api-certificate" error={errors.certificateId} hint="Shown by NetSuite after the certificate is uploaded (OAuth 2.0 Client Credentials Setup).">
              <Input id="api-certificate" className="font-mono" value={form.certificateId} onChange={(e) => onChange({ certificateId: e.target.value })} aria-invalid={!!errors.certificateId} autoComplete="off" />
            </Field>
          )}
          <Field label="Scope (optional)" htmlFor="api-scope" error={errors.scope} hint={t === 'OAuthCertificate' ? 'NetSuite: rest_webservices' : undefined}>
            <Input id="api-scope" className="font-mono" value={form.scope} onChange={(e) => onChange({ scope: e.target.value })} autoComplete="off" />
          </Field>
        </>
      )}
      {t !== 'None' && (
        <Field
          label={secretLabel}
          htmlFor="api-secret"
          error={errors.secret}
          hint={
            existing?.hasSecret
              ? 'A secret is saved. Leave empty to keep it; typing replaces it.'
              : t === 'OAuthCertificate'
                ? 'RSA, at least 3072 bits, without a password. Stored encrypted on the server. Never shown again.'
              : t === 'ApiKeyQuery'
                ? 'Stored encrypted on the server. It is sent in the address, which some servers log.'
                : 'Stored encrypted on the server. Never shown again.'
          }
        >
          {t === 'OAuthCertificate' ? (
            <Textarea id="api-secret" rows={4} className="font-mono" value={form.secret} onChange={(e) => onChange({ secret: e.target.value, clearSecret: false })} placeholder={existing?.hasSecret ? '••••••••' : '-----BEGIN PRIVATE KEY-----'} autoComplete="off" spellCheck={false} />
          ) : (
            <Input
              id="api-secret"
              type="password"
              autoComplete="new-password"
              value={form.secret}
              onChange={(e) => onChange({ secret: e.target.value, clearSecret: false })}
              placeholder={existing?.hasSecret ? '••••••••' : ''}
            />
          )}
        </Field>
      )}
      {existing?.hasSecret && t !== 'None' && (
        <label className="inline-flex items-center gap-2 text-[13px] text-ink-2">
          <input type="checkbox" className="size-4 accent-cyan" checked={form.clearSecret} onChange={(e) => onChange({ clearSecret: e.target.checked, secret: '' })} />
          Remove the saved secret
        </label>
      )}
      <div className="flex flex-col gap-1.5">
        <Switch
          checked={form.allowReading}
          onCheckedChange={(on) => {
            setConfirmingSending(false)
            setConfirmingModifying(false)
            setConfirmingReading(on) // turning it on asks first
            if (!on) onChange({ allowReading: false, readingTouched: true })
          }}
          label="Allow workflows to read records on a schedule"
        />
        {confirmingReading && (
          <div role="group" aria-label="Confirm reading" className="flex flex-col gap-2 rounded-md border border-warn/50 bg-warn-soft p-3 text-[13px] text-ink">
            <p className="m-0">ERP connector steps will read records from this system by themselves, at the times a workflow author chose, and start a run for each new one. They see everything this login can read, so give it only what the workflows need.</p>
            <div className="flex gap-2">
              <Button type="button" size="sm" variant="primary" onClick={() => { setConfirmingReading(false); onChange({ allowReading: true, readingTouched: true }) }}>
                Allow reading
              </Button>
              <Button ref={keepOff} type="button" size="sm" onClick={() => setConfirmingReading(false)}>
                Keep reading off
              </Button>
            </div>
          </div>
        )}
        <p className="m-0 text-xs text-ink-3">
          {form.allowReading ? 'ERP connector steps can read records through this connection. They never change anything.' : 'Off: ERP connector steps cannot use this connection. Fetch from API steps are not affected.'}
        </p>
      </div>
      <div className="flex flex-col gap-1.5">
        <Switch
          checked={form.allowSending}
          onCheckedChange={(on) => {
            setConfirmingModifying(false)
            setConfirmingReading(false)
            if (on) {
              setConfirmingSending(true) // turning sending on asks first
            } else {
              setConfirmingSending(false)
              // Changing needs sending: it goes off with it, so switching sending on again never brings it back unasked.
              onChange({ allowSending: false, sendingTouched: true, ...(form.allowModifying ? { allowModifying: false, modifyingTouched: true } : {}) })
            }
          }}
          label="Allow workflows to send"
        />
        {confirmingSending && (
          <div role="group" aria-label="Confirm sending" className="flex flex-col gap-2 rounded-md border border-warn/50 bg-warn-soft p-3 text-[13px] text-ink">
            <p className="m-0">Deliver via API and Call SOAP service steps will be able to post documents and data from their runs to this API. A SOAP operation can do whatever this login is allowed to do. A delivery cannot be recalled, and Verso never repeats one by itself. Webhooks can use this connection too.</p>
            <div className="flex gap-2">
              <Button type="button" size="sm" variant="primary" onClick={() => { setConfirmingSending(false); onChange({ allowSending: true, sendingTouched: true }) }}>
                Allow sending
              </Button>
              <Button ref={keepOff} type="button" size="sm" onClick={() => setConfirmingSending(false)}>
                Keep sending off
              </Button>
            </div>
          </div>
        )}
        <p className="m-0 text-xs text-ink-3">
          {form.allowSending
            ? 'Deliver via API and Call SOAP service steps in workflows can post to this API. Fetch from API steps only read and need no switch.'
            : 'Off: workflows cannot post through this connection. Fetch from API steps and Test connection still work.'}
        </p>
      </div>
      {form.allowSending && (
        <div className="flex flex-col gap-1.5">
          <Switch
            checked={form.allowModifying}
            onCheckedChange={(on) => {
              setConfirmingReading(false)
              setConfirmingModifying(on) // turning it on asks first
              if (!on) onChange({ allowModifying: false, modifyingTouched: true })
            }}
            label="Allow workflows to replace, change and delete"
          />
          {confirmingModifying && (
            <div role="group" aria-label="Confirm changing" className="flex flex-col gap-2 rounded-md border border-warn/50 bg-warn-soft p-3 text-[13px] text-ink">
              <p className="m-0">Deliver via API steps will be able to replace, change and delete what this API holds (PUT, PATCH and DELETE). Verso cannot undo it.</p>
              <div className="flex gap-2">
                <Button type="button" size="sm" variant="primary" onClick={() => { setConfirmingModifying(false); onChange({ allowModifying: true, modifyingTouched: true }) }}>
                  Allow changes
                </Button>
                <Button ref={keepOff} type="button" size="sm" onClick={() => setConfirmingModifying(false)}>
                  Keep changes off
                </Button>
              </div>
            </div>
          )}
          <p className="m-0 text-xs text-ink-3">{form.allowModifying ? 'Steps can use POST, PUT, PATCH and DELETE.' : 'Off: steps can only add with POST.'}</p>
        </div>
      )}
      <Field label="Connection key" htmlFor="api-key" error={errors.key} hint="A short name for this connection in workflows later. It cannot change.">
        <Input id="api-key" className="font-mono" value={form.key} disabled={!!existing} onChange={(e) => onChange({ key: e.target.value.toLowerCase() })} aria-invalid={!!errors.key} placeholder="frankfurter" />
      </Field>
      {errors.form && <p role="alert" className="text-[13px] text-err">{errors.form}</p>}
    </>
  )
}
