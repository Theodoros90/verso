import { useEffect, useRef, useState } from 'react'

import { Button } from '@/components/ui/button'
import { Field, Input, Select, Switch, Textarea } from '@/components/ui/form'
import { ApiError } from '@/lib/api/client'
import type { SignatureConnectionDto } from '@/lib/api/generated'

/** E-signature connection form shared by "New connection" (Authentication: E-signature (DocuSign)) and "Configure" on a DocuSign card (ADR 0042). */

export const SIGNATURE_AUTH = 'E-signature (DocuSign)'

export type SignatureEnvironment = 'demo' | 'production'

export const environmentName = (e: string) => (e === 'production' ? 'Production' : 'Developer sandbox (demo)')

const CONNECTION_KEY = /^[a-z0-9][a-z0-9-]{1,63}$/
const GUID = /^[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}$/
const EMPTY_GUID = '00000000-0000-0000-0000-000000000000'

export interface SignatureForm {
  key: string
  environment: SignatureEnvironment
  integrationKey: string
  userId: string
  accountId: string
  timeoutSeconds: string
  privateKey: string
  clearPrivateKey: boolean
  /** Workflows may send envelopes through this connection (Request e-signature step). */
  allowSending: boolean
  /** The switch was changed in this dialog. Only then is allowSending sent when saving an existing connection. */
  sendingTouched: boolean
}

export const blankSignature: SignatureForm = {
  key: '', environment: 'demo', integrationKey: '', userId: '', accountId: '', timeoutSeconds: '30',
  privateKey: '', clearPrivateKey: false, allowSending: false, sendingTouched: true,
}

export const toSignatureForm = (c: SignatureConnectionDto): SignatureForm => ({
  key: c.key,
  environment: c.environment === 'production' ? 'production' : 'demo',
  integrationKey: c.integrationKey,
  userId: c.userId,
  accountId: c.accountId,
  timeoutSeconds: String(c.timeoutSeconds),
  privateKey: '', // never filled in: the saved key is not sent to the browser
  clearPrivateKey: false,
  allowSending: c.allowSending === true,
  sendingTouched: false,
})

export type SignatureErrors = Record<string, string>

const isId = (s: string) => GUID.test(s.trim()) && s.trim() !== EMPTY_GUID

export function validateSignature(form: SignatureForm, name: string, existing: boolean): SignatureErrors {
  const errors: SignatureErrors = {}
  if (!name.trim()) errors.name = 'Give the connection a name.'
  if (!existing && !CONNECTION_KEY.test(form.key)) errors.key = 'Lower-case letters, digits and hyphens, 2–64 characters.'
  const guidHint = 'A GUID as DocuSign shows it, such as 1a2b3c4d-0000-1111-2222-333344445555.'
  if (!isId(form.integrationKey)) errors.integrationKey = guidHint
  if (!isId(form.userId)) errors.userId = guidHint
  if (!isId(form.accountId)) errors.accountId = guidHint
  const timeout = Number(form.timeoutSeconds)
  if (!Number.isInteger(timeout) || timeout < 1 || timeout > 120) errors.timeoutSeconds = '1–120 seconds.'
  if (form.privateKey !== '' && !(form.privateKey.includes('-----BEGIN ') && form.privateKey.includes('PRIVATE KEY-----'))) {
    errors.privateKey = 'Paste the RSA private key in PEM form (-----BEGIN … PRIVATE KEY-----).'
  }
  return errors
}

/** The request body. The key is null when left empty (the server keeps the saved one). */
export function signatureBody(form: SignatureForm, name: string) {
  return {
    key: form.key,
    name: name.trim(),
    environment: form.environment,
    integrationKey: form.integrationKey.trim(),
    userId: form.userId.trim(),
    accountId: form.accountId.trim(),
    timeoutSeconds: Number(form.timeoutSeconds),
    privateKey: form.privateKey === '' ? null : form.privateKey,
    clearPrivateKey: form.clearPrivateKey,
    allowSending: form.sendingTouched ? form.allowSending : null, // null: the server keeps the saved value
  }
}

export function signatureErrorsOf(error: unknown, fallback: string): SignatureErrors {
  if (error instanceof ApiError) {
    if (error.code === 'signature_connection.key_taken') return { key: 'A connection with this key already exists.' }
    const out: SignatureErrors = {}
    for (const [field, messages] of Object.entries(error.problem.errors ?? {})) {
      if (messages[0]) out[field.charAt(0).toLowerCase() + field.slice(1)] = messages[0]
    }
    return Object.keys(out).length > 0 ? out : { form: error.message }
  }
  return { form: fallback }
}

/** The fields (no name: the dialog above owns it). `existing` is the connection being edited, or null for a new one. */
export function SignatureFields({
  form,
  errors,
  existing,
  onChange,
}: {
  form: SignatureForm
  errors: SignatureErrors
  existing: SignatureConnectionDto | null
  onChange: (patch: Partial<SignatureForm>) => void
}) {
  const [confirmingSending, setConfirmingSending] = useState(false)
  const keepOff = useRef<HTMLButtonElement>(null)
  useEffect(() => {
    if (!confirmingSending) return
    keepOff.current?.focus() // the safe choice has focus
    const onKey = (e: KeyboardEvent) => {
      if (e.key !== 'Escape') return
      e.stopPropagation()
      setConfirmingSending(false)
    }
    window.addEventListener('keydown', onKey, true)
    return () => window.removeEventListener('keydown', onKey, true)
  }, [confirmingSending])

  return (
    <>
      <Field label="Environment" htmlFor="es-env" hint="The sandbox signs in at account-d.docusign.com, production at account.docusign.com.">
        <Select id="es-env" value={form.environment} onChange={(e) => onChange({ environment: e.target.value as SignatureEnvironment })}>
          <option value="demo">{environmentName('demo')}</option>
          <option value="production">{environmentName('production')}</option>
        </Select>
      </Field>
      <Field label="Integration key" htmlFor="es-ik" error={errors.integrationKey} hint="Apps and Keys in DocuSign's admin: the app's integration key.">
        <Input id="es-ik" className="font-mono" value={form.integrationKey} onChange={(e) => onChange({ integrationKey: e.target.value })} aria-invalid={!!errors.integrationKey} autoComplete="off" spellCheck={false} />
      </Field>
      <div className="grid grid-cols-2 gap-3">
        <Field label="User id" htmlFor="es-user" error={errors.userId} hint="The API user the app sends as.">
          <Input id="es-user" className="font-mono" value={form.userId} onChange={(e) => onChange({ userId: e.target.value })} aria-invalid={!!errors.userId} autoComplete="off" spellCheck={false} />
        </Field>
        <Field label="Account id" htmlFor="es-account" error={errors.accountId} hint="The API account id.">
          <Input id="es-account" className="font-mono" value={form.accountId} onChange={(e) => onChange({ accountId: e.target.value })} aria-invalid={!!errors.accountId} autoComplete="off" spellCheck={false} />
        </Field>
      </div>
      <Field
        label="RSA private key"
        htmlFor="es-key"
        error={errors.privateKey}
        hint={existing?.hasPrivateKey ? 'Saved. Leave empty to keep it; pasting replaces it.' : 'The key pair generated for the app in DocuSign. Stored encrypted on the server. Never shown again.'}
      >
        <Textarea id="es-key" rows={4} className="font-mono" value={form.privateKey} onChange={(e) => onChange({ privateKey: e.target.value, clearPrivateKey: false })} placeholder={existing?.hasPrivateKey ? '••••••••' : '-----BEGIN RSA PRIVATE KEY-----'} autoComplete="off" spellCheck={false} />
      </Field>
      {existing?.hasPrivateKey && (
        <label className="inline-flex items-center gap-2 text-[13px] text-ink-2">
          <input type="checkbox" className="size-4 accent-cyan" checked={form.clearPrivateKey} onChange={(e) => onChange({ clearPrivateKey: e.target.checked, privateKey: '' })} />
          Remove the saved key
        </label>
      )}
      <div className="grid grid-cols-[1fr_8rem] gap-3">
        <Field label="Connection key" htmlFor="es-ckey" error={errors.key} hint="A short name for this connection in workflows. It cannot change.">
          <Input id="es-ckey" className="font-mono" value={form.key} disabled={!!existing} onChange={(e) => onChange({ key: e.target.value.toLowerCase() })} aria-invalid={!!errors.key} placeholder="docusign" />
        </Field>
        <Field label="Timeout (seconds)" htmlFor="es-timeout" error={errors.timeoutSeconds}>
          <Input id="es-timeout" inputMode="numeric" value={form.timeoutSeconds} onChange={(e) => onChange({ timeoutSeconds: e.target.value.replace(/\D/g, '') })} />
        </Field>
      </div>
      <div className="flex flex-col gap-1.5">
        <Switch
          checked={form.allowSending}
          onCheckedChange={(on) => {
            if (on) {
              setConfirmingSending(true) // turning sending on asks first
            } else {
              setConfirmingSending(false)
              onChange({ allowSending: false, sendingTouched: true })
            }
          }}
          label="Allow workflows to send for signature"
        />
        <p className="m-0 text-xs text-ink-3">Envelopes already sent are followed to the end even when this is off.</p>
        {confirmingSending && (
          <div role="group" aria-label="Confirm sending" className="flex flex-col gap-2 rounded-md border border-warn/50 bg-warn-soft p-3 text-[13px] text-ink">
            <p className="m-0">Request e-signature steps will send the run's document to the signers named in its data, by email from DocuSign. An envelope once sent cannot be taken back by Verso.</p>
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
      </div>
      <p className="m-0 text-xs text-ink-3">The DocuSign user must grant the app consent once before the first sign-in (see the runbook).</p>
      {errors.form && <p role="alert" className="text-[13px] text-err">{errors.form}</p>}
    </>
  )
}
