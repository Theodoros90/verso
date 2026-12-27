import { Field, Input, Select } from '@/components/ui/form'
import { ApiError } from '@/lib/api/client'
import type { PrinterCapabilitiesDto, PrinterConnectionDto } from '@/lib/api/generated'

import { ConfirmedSwitch, normaliseThumbprint, THUMBPRINT } from './FtpsFields'

/** Printer connection form shared by "New connection" (Authentication: Printer) and "Configure" on a printer card (ADR 0084). IPP over TLS only. */

export const PRINTER_AUTH = 'Printer (IPP)'

const CONNECTION_KEY = /^[a-z0-9][a-z0-9-]{1,63}$/
const HOST = /^[A-Za-z0-9]([A-Za-z0-9._-]*[A-Za-z0-9])?$/
const PATH = /^\/([A-Za-z0-9._~/-]|%[0-9A-Fa-f]{2})*$/

export const DEFAULT_PRINTER_PORT = 631
export const DEFAULT_PRINTER_PATH = '/ipp/print'

export interface PrinterForm {
  key: string
  host: string
  port: string
  path: string
  authType: 'none' | 'basic'
  userName: string
  certificateThumbprint: string
  timeoutSeconds: string
  password: string
  clearPassword: boolean
  /** Print document steps may print through this connection. */
  allowPrinting: boolean
  /** The switch was changed in this dialog. Only then is allowPrinting sent when saving an existing connection. */
  printingTouched: boolean
}

export const blankPrinter: PrinterForm = {
  key: '', host: '', port: '', path: '', authType: 'none', userName: '', certificateThumbprint: '', timeoutSeconds: '20',
  password: '', clearPassword: false, allowPrinting: false, printingTouched: true,
}

export const toPrinterForm = (c: PrinterConnectionDto): PrinterForm => ({
  key: c.key,
  host: c.host,
  port: c.port === DEFAULT_PRINTER_PORT ? '' : String(c.port),
  path: c.path,
  authType: c.authType === 'basic' ? 'basic' : 'none',
  userName: c.userName,
  certificateThumbprint: c.certificateThumbprint,
  timeoutSeconds: String(c.timeoutSeconds),
  password: '', // never filled in: the saved password is not sent to the browser
  clearPassword: false,
  allowPrinting: c.allowPrinting === true,
  printingTouched: false,
})

export type PrinterErrors = Record<string, string>

export function validatePrinter(form: PrinterForm, name: string, existing: boolean): PrinterErrors {
  const errors: PrinterErrors = {}
  if (!name.trim()) errors.name = 'Give the connection a name.'
  if (!existing && !CONNECTION_KEY.test(form.key)) errors.key = 'Lower-case letters, digits and hyphens, 2–64 characters.'
  if (!HOST.test(form.host.trim())) errors.host = 'Enter a host name such as printer.example.com (no port, path or ipp://).'
  if (form.port !== '' && (Number(form.port) < 1 || Number(form.port) > 65535)) errors.port = 'The port must be 1–65535.'
  const path = form.path.trim()
  if (path !== '' && (!PATH.test(path) || path.split('/').some((s) => /^(\.|%2e){1,2}$/i.test(s)))) errors.path = "Such as /ipp/print: it starts with / and has no spaces, '?', '#' or '..'."
  if (form.authType === 'basic' && !form.userName.trim()) errors.userName = 'Enter the user name.'
  const tp = normaliseThumbprint(form.certificateThumbprint)
  if (tp !== '' && !THUMBPRINT.test(tp)) errors.certificateThumbprint = 'The SHA-256 thumbprint: 64 hex characters (colons and spaces are fine). Leave empty to rely on trusted certificate authorities.'
  const timeout = Number(form.timeoutSeconds)
  if (!Number.isInteger(timeout) || timeout < 1 || timeout > 120) errors.timeoutSeconds = '1–120 seconds.'
  return errors
}

/** The request body. The password is null when left empty (the server keeps the saved one). */
export function printerBody(form: PrinterForm, name: string) {
  return {
    key: form.key,
    name: name.trim(),
    host: form.host.trim(),
    port: form.port === '' ? DEFAULT_PRINTER_PORT : Number(form.port),
    path: form.path.trim() || DEFAULT_PRINTER_PATH,
    certificateThumbprint: normaliseThumbprint(form.certificateThumbprint),
    authType: form.authType,
    userName: form.authType === 'basic' ? form.userName.trim() : '',
    timeoutSeconds: Number(form.timeoutSeconds),
    password: form.authType === 'none' || form.password === '' ? null : form.password,
    clearPassword: form.clearPassword,
    allowPrinting: form.printingTouched ? form.allowPrinting : null, // null: the server keeps the saved value
  }
}

export function printerErrorsOf(error: unknown, fallback: string): PrinterErrors {
  if (error instanceof ApiError) {
    if (error.code === 'printer_connection.key_taken') return { key: 'A connection with this key already exists.' }
    const out: PrinterErrors = {}
    for (const [field, messages] of Object.entries(error.problem.errors ?? {})) {
      if (messages[0]) out[field.charAt(0).toLowerCase() + field.slice(1)] = messages[0]
    }
    return Object.keys(out).length > 0 ? out : { form: error.message }
  }
  return { form: fallback }
}

/** What a printer said it offers, in one line. */
export function describeCapabilities(c: PrinterCapabilitiesDto): string {
  const paper = c.papers.map((p) => (p === 'letter' ? 'Letter' : p.toUpperCase())).join(', ')
  return [
    c.acceptsPdf ? 'accepts PDF' : 'does not accept PDF',
    paper && `paper ${paper}`,
    c.trays.length > 0 && `trays ${c.trays.join(', ')}`,
    c.sides.some((s) => s !== 'one-sided') ? 'prints on both sides' : 'one side only',
    c.colors.includes('color') ? 'colour' : c.colors.includes('monochrome') && 'black and white only',
    `up to ${c.maxCopies} ${c.maxCopies === 1 ? 'copy' : 'copies'}`,
    !c.acceptingJobs && 'not taking jobs right now',
  ].filter(Boolean).join(' · ')
}

/** The fields (no name: the dialog above owns it). `existing` is the connection being edited, or null for a new one. */
export function PrinterFields({ form, errors, existing, onChange }: {
  form: PrinterForm
  errors: PrinterErrors
  existing: PrinterConnectionDto | null
  onChange: (patch: Partial<PrinterForm>) => void
}) {
  return (
    <>
      <div className="grid grid-cols-[1fr_6.5rem] gap-3">
        <Field label="Printer or print server" htmlFor="pr-host" error={errors.host} hint="Host name or address.">
          <Input id="pr-host" className="font-mono" value={form.host} onChange={(e) => onChange({ host: e.target.value })} aria-invalid={!!errors.host} placeholder="printer.example.com" autoComplete="off" />
        </Field>
        <Field label="Port" htmlFor="pr-port" error={errors.port}>
          <Input id="pr-port" inputMode="numeric" className="font-mono" value={form.port} onChange={(e) => onChange({ port: e.target.value.replace(/\D/g, '') })} placeholder={String(DEFAULT_PRINTER_PORT)} aria-invalid={!!errors.port} />
        </Field>
      </div>
      <Field label="Path" htmlFor="pr-path" error={errors.path} hint="Most printers use /ipp/print. A print server has one path per printer. Printing always goes over TLS.">
        <Input id="pr-path" className="font-mono" value={form.path} onChange={(e) => onChange({ path: e.target.value })} aria-invalid={!!errors.path} placeholder={DEFAULT_PRINTER_PATH} autoComplete="off" spellCheck={false} />
      </Field>
      <Field label="Sign-in" htmlFor="pr-auth" error={errors.authType}>
        <Select id="pr-auth" value={form.authType} onChange={(e) => onChange({ authType: e.target.value as PrinterForm['authType'] })}>
          <option value="none">None</option>
          <option value="basic">User name and password</option>
        </Select>
      </Field>
      {form.authType === 'basic' && (
        <>
          <div className="grid grid-cols-2 gap-3">
            <Field label="User name" htmlFor="pr-user" error={errors.userName}>
              <Input id="pr-user" value={form.userName} onChange={(e) => onChange({ userName: e.target.value })} aria-invalid={!!errors.userName} autoComplete="off" />
            </Field>
            <Field label="Password" htmlFor="pr-password" error={errors.password} hint={existing?.hasPassword ? 'Saved. Leave empty to keep it; typing replaces it.' : 'Stored encrypted on the server. Never shown again.'}>
              <Input id="pr-password" type="password" autoComplete="new-password" value={form.password} onChange={(e) => onChange({ password: e.target.value, clearPassword: false })} placeholder={existing?.hasPassword ? '••••••••' : ''} />
            </Field>
          </div>
          {existing?.hasPassword && (
            <label className="inline-flex items-center gap-2 text-[13px] text-ink-2">
              <input type="checkbox" className="size-4 accent-cyan" checked={form.clearPassword} onChange={(e) => onChange({ clearPassword: e.target.checked, password: '' })} />
              Remove the saved password
            </label>
          )}
        </>
      )}
      <Field
        label="Certificate thumbprint (optional)"
        htmlFor="pr-thumbprint"
        error={errors.certificateThumbprint}
        hint="The SHA-256 of the printer's certificate, as its owner gives it. Most printers have a self-signed certificate and need this. Empty, the certificate must be trusted by the Worker's Windows and name the printer."
      >
        <Input id="pr-thumbprint" className="font-mono" value={form.certificateThumbprint} onChange={(e) => onChange({ certificateThumbprint: e.target.value })} aria-invalid={!!errors.certificateThumbprint} placeholder="AB:CD:…" autoComplete="off" spellCheck={false} />
      </Field>
      <div className="grid grid-cols-[1fr_8rem] gap-3">
        <Field label="Connection key" htmlFor="pr-key" error={errors.key} hint="A short name for this printer in workflows. It cannot change.">
          <Input id="pr-key" className="font-mono" value={form.key} disabled={!!existing} onChange={(e) => onChange({ key: e.target.value.toLowerCase() })} aria-invalid={!!errors.key} placeholder="office-printer" />
        </Field>
        <Field label="Timeout (seconds)" htmlFor="pr-timeout" error={errors.timeoutSeconds}>
          <Input id="pr-timeout" inputMode="numeric" value={form.timeoutSeconds} onChange={(e) => onChange({ timeoutSeconds: e.target.value.replace(/\D/g, '') })} />
        </Field>
      </div>
      <ConfirmedSwitch
        checked={form.allowPrinting}
        label="Allow workflows to print"
        groupLabel="Confirm printing"
        question="Print document steps will be able to print the documents of their runs on this printer. Paper in the output tray can be read by anyone who passes, so choose a printer in a place that suits the documents."
        allow="Allow printing"
        keep="Keep printing off"
        onChange={(allowPrinting) => onChange({ allowPrinting, printingTouched: true })}
      />
      {errors.form && <p role="alert" className="text-[13px] text-err">{errors.form}</p>}
    </>
  )
}
