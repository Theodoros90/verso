import { useEffect, useRef, useState } from 'react'

import { Button } from '@/components/ui/button'
import { Field, Input, Select, Switch, Textarea } from '@/components/ui/form'
import { ApiError } from '@/lib/api/client'
import type { SftpConnectionDto } from '@/lib/api/generated'

/** SFTP connection form shared by "New connection" (Authentication: SFTP (SSH)) and "Configure" on an SFTP card (ADR 0040). */

export const SFTP_AUTH = 'SFTP (SSH)'

export type SftpAuthMethod = 'password' | 'private-key'

export const sftpAuthName = (m: string) => (m === 'private-key' ? 'Private key' : 'Password')

const CONNECTION_KEY = /^[a-z0-9][a-z0-9-]{1,63}$/
const HOST = /^[A-Za-z0-9]([A-Za-z0-9._-]*[A-Za-z0-9])?$/
export const FINGERPRINT = /^SHA256:[A-Za-z0-9+/]{43}$/

/** A pasted fingerprint without the spaces and padding ssh-keygen may print, as the server stores it. */
export const normaliseFingerprint = (s: string) => s.trim().replace(/=+$/, '')

export interface SftpForm {
  key: string
  host: string
  port: string
  userName: string
  authMethod: SftpAuthMethod
  hostKeyFingerprint: string
  timeoutSeconds: string
  secret: string
  clearSecret: boolean
  passphrase: string
  clearPassphrase: boolean
  /** Workflows may upload through this connection (Upload to SFTP step). */
  allowUploads: boolean
  /** The switch was changed in this dialog. Only then is allowUploads sent when saving an existing connection. */
  uploadsTouched: boolean
  /** Workflows may read and move files through this connection (SFTP folder input, ADR 0044). */
  allowReading: boolean
  /** The switch was changed in this dialog. Only then is allowReading sent when saving an existing connection. */
  readingTouched: boolean
}

export const blankSftp: SftpForm = {
  key: '', host: '', port: '', userName: '', authMethod: 'password', hostKeyFingerprint: '', timeoutSeconds: '20',
  secret: '', clearSecret: false, passphrase: '', clearPassphrase: false, allowUploads: false, uploadsTouched: true,
  allowReading: false, readingTouched: true,
}

export const toSftpForm = (c: SftpConnectionDto): SftpForm => ({
  key: c.key,
  host: c.host,
  port: c.port > 0 && c.port !== 22 ? String(c.port) : '',
  userName: c.userName,
  authMethod: c.authMethod === 'private-key' ? 'private-key' : 'password',
  hostKeyFingerprint: c.hostKeyFingerprint,
  timeoutSeconds: String(c.timeoutSeconds),
  secret: '', // never filled in: the saved password or key is not sent to the browser
  clearSecret: false,
  passphrase: '',
  clearPassphrase: false,
  allowUploads: c.allowUploads === true,
  uploadsTouched: false,
  allowReading: c.allowReading === true,
  readingTouched: false,
})

export type SftpErrors = Record<string, string>

export function validateSftp(form: SftpForm, name: string, existing: boolean): SftpErrors {
  const errors: SftpErrors = {}
  if (!name.trim()) errors.name = 'Give the connection a name.'
  if (!existing && !CONNECTION_KEY.test(form.key)) errors.key = 'Lower-case letters, digits and hyphens, 2–64 characters.'
  if (!HOST.test(form.host.trim())) errors.host = 'Enter a host name such as sftp.example.com (no user, port or path).'
  if (form.port !== '' && (Number(form.port) < 1 || Number(form.port) > 65535)) errors.port = 'The port must be 1–65535.'
  if (!form.userName.trim()) errors.userName = 'Enter the login.'
  const fp = normaliseFingerprint(form.hostKeyFingerprint)
  if (fp !== '' && !FINGERPRINT.test(fp)) errors.hostKeyFingerprint = 'SHA256: followed by 43 characters, as ssh-keygen -lf prints it. Leave empty to read it with Test connection.'
  const timeout = Number(form.timeoutSeconds)
  if (!Number.isInteger(timeout) || timeout < 1 || timeout > 120) errors.timeoutSeconds = '1–120 seconds.'
  if (form.authMethod === 'private-key' && form.secret !== '' && !(form.secret.includes('-----BEGIN ') && form.secret.includes('PRIVATE KEY-----'))) {
    errors.secret = 'Paste the private key in OpenSSH or PEM form (-----BEGIN … PRIVATE KEY-----).'
  }
  return errors
}

/** The request body. Secret and passphrase are null when left empty (the server keeps the saved ones). Port 0 means 22. */
export function sftpBody(form: SftpForm, name: string) {
  return {
    key: form.key,
    name: name.trim(),
    host: form.host.trim(),
    port: form.port === '' ? 0 : Number(form.port),
    userName: form.userName.trim(),
    authMethod: form.authMethod,
    hostKeyFingerprint: normaliseFingerprint(form.hostKeyFingerprint),
    timeoutSeconds: Number(form.timeoutSeconds),
    secret: form.secret === '' ? null : form.secret,
    clearSecret: form.clearSecret,
    passphrase: form.authMethod === 'private-key' && form.passphrase !== '' ? form.passphrase : null,
    clearPassphrase: form.clearPassphrase,
    allowUploads: form.uploadsTouched ? form.allowUploads : null, // null: the server keeps the saved value
    allowReading: form.readingTouched ? form.allowReading : null,
  }
}

export function sftpErrorsOf(error: unknown, fallback: string): SftpErrors {
  if (error instanceof ApiError) {
    if (error.code === 'sftp_connection.key_taken') return { key: 'A connection with this key already exists.' }
    const out: SftpErrors = {}
    for (const [field, messages] of Object.entries(error.problem.errors ?? {})) {
      if (messages[0]) out[field.charAt(0).toLowerCase() + field.slice(1)] = messages[0]
    }
    return Object.keys(out).length > 0 ? out : { form: error.message }
  }
  return { form: fallback }
}

/** The fields (no name: the dialog above owns it). `existing` is the connection being edited, or null for a new one. */
export function SftpFields({
  form,
  errors,
  existing,
  onChange,
}: {
  form: SftpForm
  errors: SftpErrors
  existing: SftpConnectionDto | null
  onChange: (patch: Partial<SftpForm>) => void
}) {
  const [confirming, setConfirming] = useState<'uploads' | 'reading' | null>(null)
  const confirmingUploads = confirming === 'uploads'
  const setConfirmingUploads = (on: boolean) => setConfirming(on ? 'uploads' : null)
  const keepOff = useRef<HTMLButtonElement>(null)
  useEffect(() => {
    if (!confirming) return
    keepOff.current?.focus() // the safe choice has focus
    const onKey = (e: KeyboardEvent) => {
      if (e.key !== 'Escape') return
      e.stopPropagation()
      setConfirming(null)
    }
    window.addEventListener('keydown', onKey, true)
    return () => window.removeEventListener('keydown', onKey, true)
  }, [confirming])

  const key = form.authMethod === 'private-key'
  return (
    <>
      <div className="grid grid-cols-[1fr_6.5rem] gap-3">
        <Field label="Server name" htmlFor="sf-host" error={errors.host} hint="Host name or address.">
          <Input id="sf-host" className="font-mono" value={form.host} onChange={(e) => onChange({ host: e.target.value })} aria-invalid={!!errors.host} placeholder="sftp.example.com" autoComplete="off" />
        </Field>
        <Field label="Port" htmlFor="sf-port" error={errors.port}>
          <Input id="sf-port" inputMode="numeric" className="font-mono" value={form.port} onChange={(e) => onChange({ port: e.target.value.replace(/\D/g, '') })} placeholder="22" aria-invalid={!!errors.port} />
        </Field>
      </div>
      <div className="grid grid-cols-2 gap-3">
        <Field label="Login" htmlFor="sf-user" error={errors.userName}>
          <Input id="sf-user" value={form.userName} onChange={(e) => onChange({ userName: e.target.value })} aria-invalid={!!errors.userName} autoComplete="off" />
        </Field>
        <Field label="Sign in with" htmlFor="sf-auth" hint={existing ? 'The sign-in method cannot change after creation.' : undefined}>
          <Select id="sf-auth" value={form.authMethod} disabled={!!existing} onChange={(e) => onChange({ authMethod: e.target.value as SftpAuthMethod, secret: '', passphrase: '' })}>
            <option value="password">Password</option>
            <option value="private-key">Private key</option>
          </Select>
        </Field>
      </div>
      <Field
        label={key ? 'Private key' : 'Password'}
        htmlFor="sf-secret"
        error={errors.secret}
        hint={existing?.hasSecret ? 'Saved. Leave empty to keep it; typing replaces it.' : 'Stored encrypted on the server. Never shown again.'}
      >
        {key ? (
          <Textarea id="sf-secret" rows={4} className="font-mono" value={form.secret} onChange={(e) => onChange({ secret: e.target.value, clearSecret: false })} placeholder={existing?.hasSecret ? '••••••••' : '-----BEGIN OPENSSH PRIVATE KEY-----'} autoComplete="off" spellCheck={false} />
        ) : (
          <Input id="sf-secret" type="password" autoComplete="new-password" value={form.secret} onChange={(e) => onChange({ secret: e.target.value, clearSecret: false })} placeholder={existing?.hasSecret ? '••••••••' : ''} />
        )}
      </Field>
      {existing?.hasSecret && (
        <label className="inline-flex items-center gap-2 text-[13px] text-ink-2">
          <input type="checkbox" className="size-4 accent-cyan" checked={form.clearSecret} onChange={(e) => onChange({ clearSecret: e.target.checked, secret: '' })} />
          Remove the saved {key ? 'key' : 'password'}
        </label>
      )}
      {key && (
        <>
          <Field label="Key passphrase (optional)" htmlFor="sf-passphrase" error={errors.passphrase} hint={existing?.hasPassphrase ? 'Saved. Leave empty to keep it.' : 'Only if the key is protected by one.'}>
            <Input id="sf-passphrase" type="password" autoComplete="new-password" value={form.passphrase} onChange={(e) => onChange({ passphrase: e.target.value, clearPassphrase: false })} placeholder={existing?.hasPassphrase ? '••••••••' : ''} />
          </Field>
          {existing?.hasPassphrase && (
            <label className="inline-flex items-center gap-2 text-[13px] text-ink-2">
              <input type="checkbox" className="size-4 accent-cyan" checked={form.clearPassphrase} onChange={(e) => onChange({ clearPassphrase: e.target.checked, passphrase: '' })} />
              Remove the saved passphrase
            </label>
          )}
        </>
      )}
      <Field
        label="Host key fingerprint"
        htmlFor="sf-fingerprint"
        error={errors.hostKeyFingerprint}
        hint="The server's key, as its owner gives it (ssh-keygen -lf): SHA256:… Verso never signs in to a server whose key differs. Leave empty, then Test connection shows the key the server presents."
      >
        <Input id="sf-fingerprint" className="font-mono" value={form.hostKeyFingerprint} onChange={(e) => onChange({ hostKeyFingerprint: e.target.value })} aria-invalid={!!errors.hostKeyFingerprint} placeholder="SHA256:…" autoComplete="off" spellCheck={false} />
      </Field>
      <div className="grid grid-cols-[1fr_8rem] gap-3">
        <Field label="Connection key" htmlFor="sf-key" error={errors.key} hint="A short name for this connection in workflows. It cannot change.">
          <Input id="sf-key" className="font-mono" value={form.key} disabled={!!existing} onChange={(e) => onChange({ key: e.target.value.toLowerCase() })} aria-invalid={!!errors.key} placeholder="partner-sftp" />
        </Field>
        <Field label="Timeout (seconds)" htmlFor="sf-timeout" error={errors.timeoutSeconds}>
          <Input id="sf-timeout" inputMode="numeric" value={form.timeoutSeconds} onChange={(e) => onChange({ timeoutSeconds: e.target.value.replace(/\D/g, '') })} />
        </Field>
      </div>
      <div className="flex flex-col gap-1.5">
        <Switch
          checked={form.allowUploads}
          onCheckedChange={(on) => {
            if (on) {
              setConfirmingUploads(true) // turning uploads on asks first
            } else {
              setConfirmingUploads(false)
              onChange({ allowUploads: false, uploadsTouched: true })
            }
          }}
          label="Allow workflows to upload"
        />
        <p className="m-0 text-xs text-ink-3">Only switch this on for a login limited to the folders your workflows need.</p>
        {confirmingUploads && (
          <div role="group" aria-label="Confirm uploads" className="flex flex-col gap-2 rounded-md border border-warn/50 bg-warn-soft p-3 text-[13px] text-ink">
            <p className="m-0">Upload to SFTP steps will be able to put files on this server, and to replace a file of the same name when a step says to. A file once in place cannot be taken back by Verso.</p>
            <div className="flex gap-2">
              <Button type="button" size="sm" variant="primary" onClick={() => { setConfirmingUploads(false); onChange({ allowUploads: true, uploadsTouched: true }) }}>
                Allow uploads
              </Button>
              <Button ref={keepOff} type="button" size="sm" onClick={() => setConfirmingUploads(false)}>
                Keep uploads off
              </Button>
            </div>
          </div>
        )}
      </div>
      <div className="flex flex-col gap-1.5">
        <Switch
          checked={form.allowReading}
          onCheckedChange={(on) => {
            if (on) {
              setConfirming('reading') // turning reading on asks first
            } else {
              if (confirming === 'reading') setConfirming(null)
              onChange({ allowReading: false, readingTouched: true })
            }
          }}
          label="Allow workflows to read files"
        />
        {confirming === 'reading' && (
          <div role="group" aria-label="Confirm reading" className="flex flex-col gap-2 rounded-md border border-warn/50 bg-warn-soft p-3 text-[13px] text-ink">
            <p className="m-0">SFTP folder inputs will be able to read the files in their folders on this server and move each one to their processed or failed folder after reading it.</p>
            <div className="flex gap-2">
              <Button type="button" size="sm" variant="primary" onClick={() => { setConfirming(null); onChange({ allowReading: true, readingTouched: true }) }}>
                Allow reading
              </Button>
              <Button ref={keepOff} type="button" size="sm" onClick={() => setConfirming(null)}>
                Keep reading off
              </Button>
            </div>
          </div>
        )}
      </div>
      <p className="m-0 text-xs text-ink-3">The login is the real protection: a dedicated account limited (chrooted) to the delivery folders.</p>
      {errors.form && <p role="alert" className="text-[13px] text-err">{errors.form}</p>}
    </>
  )
}
