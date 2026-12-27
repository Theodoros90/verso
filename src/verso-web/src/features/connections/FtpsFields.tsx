import { useEffect, useRef, useState } from 'react'

import { Button } from '@/components/ui/button'
import { Field, Input, Select, Switch } from '@/components/ui/form'
import { ApiError } from '@/lib/api/client'
import type { FtpsConnectionDto } from '@/lib/api/generated'

/** FTPS connection form shared by "New connection" (Authentication: FTPS) and "Configure" on an FTPS card (ADR 0064). Plain FTP is never offered. */

export const FTPS_AUTH = 'FTPS (FTP over TLS)'

export type FtpsEncryption = 'explicit' | 'implicit'

export const ftpsEncryptionName = (e: string) => (e === 'implicit' ? 'Implicit TLS' : 'Explicit TLS')

const CONNECTION_KEY = /^[a-z0-9][a-z0-9-]{1,63}$/
const HOST = /^[A-Za-z0-9]([A-Za-z0-9._-]*[A-Za-z0-9])?$/
export const THUMBPRINT = /^[0-9A-F]{64}$/

/** A pasted thumbprint without colons, spaces or dashes, in upper case, as the server stores it. */
export const normaliseThumbprint = (s: string) => s.replace(/[:\s-]/g, '').toUpperCase()

/** The default port of each TLS mode. */
export const defaultFtpsPort = (e: FtpsEncryption) => (e === 'implicit' ? 990 : 21)

export interface FtpsForm {
  key: string
  host: string
  port: string
  userName: string
  encryption: FtpsEncryption
  certificateThumbprint: string
  timeoutSeconds: string
  password: string
  clearPassword: boolean
  /** Workflows may read and move files through this connection (FTPS folder input). */
  allowReading: boolean
  /** The switch was changed in this dialog. Only then is allowReading sent when saving an existing connection. */
  readingTouched: boolean
  /** Workflows may put files on this server (Upload to FTPS step, ADR 0080). */
  allowUploads: boolean
  /** As readingTouched, for allowUploads. */
  uploadsTouched: boolean
}

export const blankFtps: FtpsForm = {
  key: '', host: '', port: '', userName: '', encryption: 'explicit', certificateThumbprint: '', timeoutSeconds: '20',
  password: '', clearPassword: false, allowReading: false, readingTouched: true, allowUploads: false, uploadsTouched: true,
}

export const toFtpsForm = (c: FtpsConnectionDto): FtpsForm => {
  const encryption: FtpsEncryption = c.encryption === 'implicit' ? 'implicit' : 'explicit'
  return {
    key: c.key,
    host: c.host,
    port: c.port > 0 && c.port !== defaultFtpsPort(encryption) ? String(c.port) : '',
    userName: c.userName,
    encryption,
    certificateThumbprint: c.certificateThumbprint,
    timeoutSeconds: String(c.timeoutSeconds),
    password: '', // never filled in: the saved password is not sent to the browser
    clearPassword: false,
    allowReading: c.allowReading === true,
    readingTouched: false,
    allowUploads: c.allowUploads === true,
    uploadsTouched: false,
  }
}

export type FtpsErrors = Record<string, string>

export function validateFtps(form: FtpsForm, name: string, existing: boolean): FtpsErrors {
  const errors: FtpsErrors = {}
  if (!name.trim()) errors.name = 'Give the connection a name.'
  if (!existing && !CONNECTION_KEY.test(form.key)) errors.key = 'Lower-case letters, digits and hyphens, 2–64 characters.'
  if (!HOST.test(form.host.trim())) errors.host = 'Enter a host name such as ftps.example.com (no user, port, path or ftp://).'
  if (form.port !== '' && (Number(form.port) < 1 || Number(form.port) > 65535)) errors.port = 'The port must be 1–65535.'
  if (!form.userName.trim()) errors.userName = 'Enter the login.'
  const tp = normaliseThumbprint(form.certificateThumbprint)
  if (tp !== '' && !THUMBPRINT.test(tp)) errors.certificateThumbprint = 'The SHA-256 thumbprint: 64 hex characters (colons and spaces are fine). Leave empty to rely on trusted certificate authorities.'
  const timeout = Number(form.timeoutSeconds)
  if (!Number.isInteger(timeout) || timeout < 1 || timeout > 120) errors.timeoutSeconds = '1–120 seconds.'
  return errors
}

/** The request body. The password is null when left empty (the server keeps the saved one). Port 0 means the TLS mode's default. */
export function ftpsBody(form: FtpsForm, name: string) {
  return {
    key: form.key,
    name: name.trim(),
    host: form.host.trim(),
    port: form.port === '' ? 0 : Number(form.port),
    userName: form.userName.trim(),
    encryption: form.encryption,
    certificateThumbprint: normaliseThumbprint(form.certificateThumbprint),
    timeoutSeconds: Number(form.timeoutSeconds),
    password: form.password === '' ? null : form.password,
    clearPassword: form.clearPassword,
    allowReading: form.readingTouched ? form.allowReading : null, // null: the server keeps the saved value
    allowUploads: form.uploadsTouched ? form.allowUploads : null,
  }
}

export function ftpsErrorsOf(error: unknown, fallback: string): FtpsErrors {
  if (error instanceof ApiError) {
    if (error.code === 'ftps_connection.key_taken') return { key: 'A connection with this key already exists.' }
    const out: FtpsErrors = {}
    for (const [field, messages] of Object.entries(error.problem.errors ?? {})) {
      if (messages[0]) out[field.charAt(0).toLowerCase() + field.slice(1)] = messages[0]
    }
    return Object.keys(out).length > 0 ? out : { form: error.message }
  }
  return { form: fallback }
}

/** A switch that asks before it goes on (the safe choice has focus, Escape keeps it off) and goes off at once. */
export function ConfirmedSwitch({ checked, label, groupLabel, question, allow, keep, onChange }: {
  checked: boolean
  label: string
  groupLabel: string
  question: string
  allow: string
  keep: string
  onChange: (on: boolean) => void
}) {
  const [confirming, setConfirming] = useState(false)
  const keepOff = useRef<HTMLButtonElement>(null)
  useEffect(() => {
    if (!confirming) return
    keepOff.current?.focus() // the safe choice has focus
    const onKey = (e: KeyboardEvent) => {
      if (e.key !== 'Escape') return
      e.stopPropagation()
      setConfirming(false)
    }
    window.addEventListener('keydown', onKey, true)
    return () => window.removeEventListener('keydown', onKey, true)
  }, [confirming])

  return (
    <div className="flex flex-col gap-1.5">
      <Switch
        checked={checked}
        onCheckedChange={(on) => {
          setConfirming(on)
          if (!on) onChange(false)
        }}
        label={label}
      />
      {confirming && (
        <div role="group" aria-label={groupLabel} className="flex flex-col gap-2 rounded-md border border-warn/50 bg-warn-soft p-3 text-[13px] text-ink">
          <p className="m-0">{question}</p>
          <div className="flex gap-2">
            <Button type="button" size="sm" variant="primary" onClick={() => { setConfirming(false); onChange(true) }}>
              {allow}
            </Button>
            <Button ref={keepOff} type="button" size="sm" onClick={() => setConfirming(false)}>
              {keep}
            </Button>
          </div>
        </div>
      )}
    </div>
  )
}

/** The fields (no name: the dialog above owns it). `existing` is the connection being edited, or null for a new one. */
export function FtpsFields({
  form,
  errors,
  existing,
  onChange,
}: {
  form: FtpsForm
  errors: FtpsErrors
  existing: FtpsConnectionDto | null
  onChange: (patch: Partial<FtpsForm>) => void
}) {
  return (
    <>
      <div className="grid grid-cols-[1fr_6.5rem] gap-3">
        <Field label="Server name" htmlFor="ft-host" error={errors.host} hint="Host name or address.">
          <Input id="ft-host" className="font-mono" value={form.host} onChange={(e) => onChange({ host: e.target.value })} aria-invalid={!!errors.host} placeholder="ftps.example.com" autoComplete="off" />
        </Field>
        <Field label="Port" htmlFor="ft-port" error={errors.port}>
          <Input id="ft-port" inputMode="numeric" className="font-mono" value={form.port} onChange={(e) => onChange({ port: e.target.value.replace(/\D/g, '') })} placeholder={String(defaultFtpsPort(form.encryption))} aria-invalid={!!errors.port} />
        </Field>
      </div>
      <div className="grid grid-cols-2 gap-3">
        <Field label="Login" htmlFor="ft-user" error={errors.userName}>
          <Input id="ft-user" value={form.userName} onChange={(e) => onChange({ userName: e.target.value })} aria-invalid={!!errors.userName} autoComplete="off" />
        </Field>
        <Field label="TLS" htmlFor="ft-encryption" error={errors.encryption} hint="Plain FTP is never used.">
          <Select id="ft-encryption" value={form.encryption} onChange={(e) => onChange({ encryption: e.target.value as FtpsEncryption })}>
            <option value="explicit">Explicit (AUTH TLS, usually port 21)</option>
            <option value="implicit">Implicit (usually port 990)</option>
          </Select>
        </Field>
      </div>
      <Field label="Password" htmlFor="ft-password" error={errors.password} hint={existing?.hasPassword ? 'Saved. Leave empty to keep it; typing replaces it.' : 'Stored encrypted on the server. Never shown again.'}>
        <Input id="ft-password" type="password" autoComplete="new-password" value={form.password} onChange={(e) => onChange({ password: e.target.value, clearPassword: false })} placeholder={existing?.hasPassword ? '••••••••' : ''} />
      </Field>
      {existing?.hasPassword && (
        <label className="inline-flex items-center gap-2 text-[13px] text-ink-2">
          <input type="checkbox" className="size-4 accent-cyan" checked={form.clearPassword} onChange={(e) => onChange({ clearPassword: e.target.checked, password: '' })} />
          Remove the saved password
        </label>
      )}
      <Field
        label="Certificate thumbprint (optional)"
        htmlFor="ft-thumbprint"
        error={errors.certificateThumbprint}
        hint="The SHA-256 of the server's certificate, as its owner gives it. Pinned, only that certificate is accepted (self-signed included). Empty, the certificate must be trusted by the Worker's Windows and name the server."
      >
        <Input id="ft-thumbprint" className="font-mono" value={form.certificateThumbprint} onChange={(e) => onChange({ certificateThumbprint: e.target.value })} aria-invalid={!!errors.certificateThumbprint} placeholder="AB:CD:…" autoComplete="off" spellCheck={false} />
      </Field>
      <div className="grid grid-cols-[1fr_8rem] gap-3">
        <Field label="Connection key" htmlFor="ft-key" error={errors.key} hint="A short name for this connection in workflows. It cannot change.">
          <Input id="ft-key" className="font-mono" value={form.key} disabled={!!existing} onChange={(e) => onChange({ key: e.target.value.toLowerCase() })} aria-invalid={!!errors.key} placeholder="partner-ftps" />
        </Field>
        <Field label="Timeout (seconds)" htmlFor="ft-timeout" error={errors.timeoutSeconds}>
          <Input id="ft-timeout" inputMode="numeric" value={form.timeoutSeconds} onChange={(e) => onChange({ timeoutSeconds: e.target.value.replace(/\D/g, '') })} />
        </Field>
      </div>
      <ConfirmedSwitch
        checked={form.allowReading}
        label="Allow workflows to read files"
        groupLabel="Confirm reading"
        question="FTPS folder inputs will be able to read the files in their folders on this server and move each one to their processed or failed folder after reading it."
        allow="Allow reading"
        keep="Keep reading off"
        onChange={(allowReading) => onChange({ allowReading, readingTouched: true })}
      />
      <ConfirmedSwitch
        checked={form.allowUploads}
        label="Allow workflows to upload"
        groupLabel="Confirm uploads"
        question="Upload to FTPS steps will be able to put files on this server, and to replace a file of the same name when a step says to. A file once in place cannot be taken back by Verso."
        allow="Allow uploads"
        keep="Keep uploads off"
        onChange={(allowUploads) => onChange({ allowUploads, uploadsTouched: true })}
      />
      <p className="m-0 text-xs text-ink-3">The login is the real protection: a dedicated account limited to the delivery folders.</p>
      {errors.form && <p role="alert" className="text-[13px] text-err">{errors.form}</p>}
    </>
  )
}
