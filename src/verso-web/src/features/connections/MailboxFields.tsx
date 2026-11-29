import { useEffect, useRef, useState } from 'react'

import { Button } from '@/components/ui/button'
import { Field, Input, Select, Switch, Textarea } from '@/components/ui/form'
import { ApiError } from '@/lib/api/client'
import type { MailboxConnectionDto } from '@/lib/api/generated'

/** Mailbox connection form shared by "New connection" (Authentication: Mailbox (Email inbox)) and "Configure" on a mailbox card (ADR 0024). */

export const MAILBOX_AUTH = 'Mailbox (Email inbox)'

export type MailboxProvider = 'microsoft-365' | 'gmail' | 'imap' | 'pop3'

export const MAILBOX_PROVIDERS: { id: MailboxProvider; name: string }[] = [
  { id: 'microsoft-365', name: 'Microsoft 365 (Graph)' },
  { id: 'gmail', name: 'Gmail / Google Workspace' },
  { id: 'imap', name: 'IMAP' },
  { id: 'pop3', name: 'POP3' },
]

export const mailboxProviderName = (id: string) => MAILBOX_PROVIDERS.find((p) => p.id === id)?.name ?? id

const CONNECTION_KEY = /^[a-z0-9][a-z0-9-]{1,63}$/
const ADDRESS = /^[A-Za-z0-9._%+-]+@[A-Za-z0-9]([A-Za-z0-9.-]*[A-Za-z0-9])?\.[A-Za-z]{2,}$/
const HOST = /^[A-Za-z0-9]([A-Za-z0-9._-]*[A-Za-z0-9])?$/
const GUID = /^[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}$/

const usesServer = (p: MailboxProvider) => p === 'imap' || p === 'pop3'

export interface MailboxForm {
  provider: MailboxProvider
  key: string
  address: string
  server: string
  port: string
  security: 'tls' | 'starttls'
  userName: string
  tenantId: string
  clientId: string
  timeoutSeconds: string
  secret: string
  clearSecret: boolean
  /** Workflows may read this mailbox (Email inbox step). */
  allowReading: boolean
  /** The switch was changed in this dialog. Only then is allowReading sent when saving an existing connection, so an unrelated edit never overwrites a change made by someone else. */
  readingTouched: boolean
}

export const blankMailbox: MailboxForm = {
  provider: 'imap', key: '', address: '', server: '', port: '', security: 'tls', userName: '', tenantId: '', clientId: '', timeoutSeconds: '20',
  secret: '', clearSecret: false, allowReading: false, readingTouched: true,
}

const asProvider = (p: string): MailboxProvider => (MAILBOX_PROVIDERS.some((x) => x.id === p) ? (p as MailboxProvider) : 'imap')

export const toMailboxForm = (c: MailboxConnectionDto): MailboxForm => ({
  provider: asProvider(c.provider),
  key: c.key,
  address: c.address,
  server: c.server,
  port: c.port > 0 ? String(c.port) : '',
  security: c.security === 'starttls' ? 'starttls' : 'tls',
  userName: c.userName,
  tenantId: c.tenantId,
  clientId: c.clientId,
  timeoutSeconds: String(c.timeoutSeconds),
  secret: '', // never filled in: the saved secret is not sent to the browser
  clearSecret: false,
  allowReading: c.allowReading === true,
  readingTouched: false,
})

export type MailboxErrors = Record<string, string>

export function validateMailbox(form: MailboxForm, name: string, existing: boolean): MailboxErrors {
  const errors: MailboxErrors = {}
  if (!name.trim()) errors.name = 'Give the connection a name.'
  if (!existing && !CONNECTION_KEY.test(form.key)) errors.key = 'Lower-case letters, digits and hyphens, 2–64 characters.'
  if (!ADDRESS.test(form.address.trim())) errors.address = 'Enter the mailbox address, such as accounts@example.com.'
  if (usesServer(form.provider)) {
    if (!HOST.test(form.server.trim())) errors.server = 'Enter a host name such as imap.example.com (the port is its own field).'
    if (form.port !== '' && (Number(form.port) < 1 || Number(form.port) > 65535)) errors.port = 'The port must be 1–65535.'
    if (!form.userName.trim()) errors.userName = 'Enter the login.'
  }
  if (form.provider === 'microsoft-365') {
    if (!GUID.test(form.tenantId.trim())) errors.tenantId = 'Enter the directory (tenant) id, a GUID.'
    if (!GUID.test(form.clientId.trim())) errors.clientId = 'Enter the application (client) id, a GUID.'
  }
  return errors
}

/** The request body. The secret is null when left empty (the server keeps the saved one). Port 0 means the type's default. */
export function mailboxBody(form: MailboxForm, name: string) {
  return {
    key: form.key,
    provider: form.provider,
    name: name.trim(),
    address: form.address.trim(),
    server: usesServer(form.provider) ? form.server.trim() : '',
    port: usesServer(form.provider) && form.port !== '' ? Number(form.port) : 0,
    security: form.security,
    userName: usesServer(form.provider) ? form.userName.trim() : '',
    tenantId: form.provider === 'microsoft-365' ? form.tenantId.trim() : '',
    clientId: form.provider === 'microsoft-365' ? form.clientId.trim() : '',
    timeoutSeconds: Number(form.timeoutSeconds),
    secret: form.secret === '' ? null : form.secret,
    clearSecret: form.clearSecret,
    allowReading: form.readingTouched ? form.allowReading : null, // null: the server keeps the saved value
  }
}

export function mailboxErrorsOf(error: unknown, fallback: string): MailboxErrors {
  if (error instanceof ApiError) {
    if (error.code === 'mailbox_connection.key_taken') return { key: 'A connection with this key already exists.' }
    const out: MailboxErrors = {}
    for (const [field, messages] of Object.entries(error.problem.errors ?? {})) {
      if (messages[0]) out[field.charAt(0).toLowerCase() + field.slice(1)] = messages[0]
    }
    return Object.keys(out).length > 0 ? out : { form: error.message }
  }
  return { form: fallback }
}

const SECRET_LABEL: Record<MailboxProvider, string> = {
  'microsoft-365': 'Client secret',
  gmail: 'Service-account key (JSON)',
  imap: 'Password',
  pop3: 'Password',
}

/** The fields (no name: the dialog above owns it). `existing` is the connection being edited, or null for a new one. */
export function MailboxFields({
  form,
  errors,
  existing,
  onChange,
}: {
  form: MailboxForm
  errors: MailboxErrors
  existing: MailboxConnectionDto | null
  onChange: (patch: Partial<MailboxForm>) => void
}) {
  const [confirmingReading, setConfirmingReading] = useState(false)
  const keepOff = useRef<HTMLButtonElement>(null)
  useEffect(() => {
    if (!confirmingReading) return
    keepOff.current?.focus() // the safe choice has focus
    // Escape cancels the question only; the window listener runs before the dialog's own Escape handling.
    const onKey = (e: KeyboardEvent) => {
      if (e.key !== 'Escape') return
      e.stopPropagation()
      setConfirmingReading(false)
    }
    window.addEventListener('keydown', onKey, true)
    return () => window.removeEventListener('keydown', onKey, true)
  }, [confirmingReading])

  const server = usesServer(form.provider)
  const defaultPort = form.provider === 'pop3' ? (form.security === 'starttls' ? 110 : 995) : form.security === 'starttls' ? 143 : 993
  const secretLabel = SECRET_LABEL[form.provider]
  return (
    <>
      <Field label="Mailbox type" htmlFor="mb-provider" hint={existing ? 'The type cannot change after creation.' : 'Choose how Verso reaches the mailbox. Use a dedicated login limited to this mailbox.'}>
        <Select id="mb-provider" value={form.provider} disabled={!!existing} onChange={(e) => onChange({ provider: e.target.value as MailboxProvider })}>
          {MAILBOX_PROVIDERS.map((p) => (
            <option key={p.id} value={p.id}>
              {p.name}
            </option>
          ))}
        </Select>
      </Field>
      <Field label="Mailbox address" htmlFor="mb-address" error={errors.address} hint="The mailbox that is read, such as accounts@example.com.">
        <Input id="mb-address" className="font-mono" value={form.address} onChange={(e) => onChange({ address: e.target.value })} aria-invalid={!!errors.address} placeholder="accounts@example.com" autoComplete="off" />
      </Field>
      {form.provider === 'microsoft-365' && (
        <div className="grid grid-cols-2 gap-3">
          <Field label="Directory (tenant) id" htmlFor="mb-tenant" error={errors.tenantId}>
            <Input id="mb-tenant" className="font-mono" value={form.tenantId} onChange={(e) => onChange({ tenantId: e.target.value })} aria-invalid={!!errors.tenantId} autoComplete="off" />
          </Field>
          <Field label="Application (client) id" htmlFor="mb-client" error={errors.clientId}>
            <Input id="mb-client" className="font-mono" value={form.clientId} onChange={(e) => onChange({ clientId: e.target.value })} aria-invalid={!!errors.clientId} autoComplete="off" />
          </Field>
        </div>
      )}
      {server && (
        <>
          <div className="grid grid-cols-[1fr_6.5rem] gap-3">
            <Field label="Server name" htmlFor="mb-server" error={errors.server} hint="Host name or address.">
              <Input id="mb-server" className="font-mono" value={form.server} onChange={(e) => onChange({ server: e.target.value })} aria-invalid={!!errors.server} placeholder="imap.example.com" autoComplete="off" />
            </Field>
            <Field label="Port" htmlFor="mb-port" error={errors.port}>
              <Input id="mb-port" inputMode="numeric" className="font-mono" value={form.port} onChange={(e) => onChange({ port: e.target.value.replace(/\D/g, '') })} placeholder={String(defaultPort)} aria-invalid={!!errors.port} />
            </Field>
          </div>
          <div className="grid grid-cols-2 gap-3">
            <Field label="Encryption" htmlFor="mb-security" hint="Plain text is never allowed.">
              <Select id="mb-security" value={form.security} onChange={(e) => onChange({ security: e.target.value as 'tls' | 'starttls' })}>
                <option value="tls">TLS (encrypted from the start)</option>
                <option value="starttls">STARTTLS (upgrade, required)</option>
              </Select>
            </Field>
            <Field label="Login" htmlFor="mb-user" error={errors.userName}>
              <Input id="mb-user" value={form.userName} onChange={(e) => onChange({ userName: e.target.value })} aria-invalid={!!errors.userName} autoComplete="off" />
            </Field>
          </div>
        </>
      )}
      <Field
        label={secretLabel}
        htmlFor="mb-secret"
        error={errors.secret}
        hint={existing?.hasSecret ? 'A secret is saved. Leave empty to keep it; typing replaces it.' : 'Stored encrypted on the server. Never shown again.'}
      >
        {form.provider === 'gmail' ? (
          <Textarea id="mb-secret" rows={4} className="font-mono" value={form.secret} onChange={(e) => onChange({ secret: e.target.value, clearSecret: false })} placeholder={existing?.hasSecret ? '••••••••' : '{ "client_email": "…", "private_key": "…" }'} autoComplete="off" />
        ) : (
          <Input id="mb-secret" type="password" autoComplete="new-password" value={form.secret} onChange={(e) => onChange({ secret: e.target.value, clearSecret: false })} placeholder={existing?.hasSecret ? '••••••••' : ''} />
        )}
      </Field>
      {existing?.hasSecret && (
        <label className="inline-flex items-center gap-2 text-[13px] text-ink-2">
          <input type="checkbox" className="size-4 accent-cyan" checked={form.clearSecret} onChange={(e) => onChange({ clearSecret: e.target.checked, secret: '' })} />
          Remove the saved secret
        </label>
      )}
      <div className="grid grid-cols-[1fr_8rem] gap-3">
        <Field label="Connection key" htmlFor="mb-key" error={errors.key} hint="A short name for this connection in workflows. It cannot change.">
          <Input id="mb-key" className="font-mono" value={form.key} disabled={!!existing} onChange={(e) => onChange({ key: e.target.value.toLowerCase() })} aria-invalid={!!errors.key} placeholder="accounts-inbox" />
        </Field>
        <Field label="Timeout (seconds)" htmlFor="mb-timeout" error={errors.timeoutSeconds}>
          <Input id="mb-timeout" inputMode="numeric" value={form.timeoutSeconds} onChange={(e) => onChange({ timeoutSeconds: e.target.value.replace(/\D/g, '') })} />
        </Field>
      </div>
      <div className="flex flex-col gap-1.5">
        <Switch
          checked={form.allowReading}
          onCheckedChange={(on) => {
            if (on) {
              setConfirmingReading(true) // turning reading on asks first
            } else {
              setConfirmingReading(false)
              onChange({ allowReading: false, readingTouched: true })
            }
          }}
          label="Allow workflows to read this mailbox"
        />
        <p className="m-0 text-xs text-ink-3">Only switch this on for a login that can reach just the mailbox your workflows need.</p>
        {confirmingReading && (
          <div role="group" aria-label="Confirm reading" className="flex flex-col gap-2 rounded-md border border-warn/50 bg-warn-soft p-3 text-[13px] text-ink">
            <p className="m-0">Email inbox steps will be able to read messages and attachments from this mailbox and mark them as processed. Verso sends and deletes nothing.</p>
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
      </div>
      <p className="m-0 text-xs text-ink-3">The login is the real protection: limit it to this mailbox (a Graph application access policy, a Gmail delegation for one user, or a dedicated IMAP account).</p>
      {errors.form && <p role="alert" className="text-[13px] text-err">{errors.form}</p>}
    </>
  )
}
