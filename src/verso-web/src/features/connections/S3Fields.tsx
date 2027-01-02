import { Field, Input, Textarea } from '@/components/ui/form'
import { ApiError } from '@/lib/api/client'
import type { S3ConnectionDto } from '@/lib/api/generated'

import { ConfirmedSwitch } from './FtpsFields'

/** Amazon S3 connection form shared by "New connection" (Authentication: Amazon S3) and "Configure" on an Amazon S3 card (ADR 0099). */

export const S3_AUTH = 'Amazon S3'

const CONNECTION_KEY = /^[a-z0-9][a-z0-9-]{1,63}$/
const ACCESS_KEY_ID = /^AKIA[A-Z0-9]{12,124}$/
const REGION = /^[a-z]{2}(-[a-z]+)+-\d$/
const BUCKET = /^[a-z0-9][a-z0-9-]{1,61}[a-z0-9]$/
const MAX_BUCKETS = 20

export interface S3Form {
  key: string
  accessKeyId: string
  secretAccessKey: string
  clearSecretAccessKey: boolean
  /** The AWS region all the buckets are in. */
  region: string
  /** One name per line. */
  buckets: string
  timeoutSeconds: string
  allowReading: boolean
  /** The switch was changed in this dialog. Only then is allowReading sent when saving an existing connection. */
  readingTouched: boolean
}

export const blankS3: S3Form = {
  key: '', accessKeyId: '', secretAccessKey: '', clearSecretAccessKey: false, region: '', buckets: '', timeoutSeconds: '30', allowReading: false, readingTouched: true,
}

export const toS3Form = (c: S3ConnectionDto): S3Form => ({
  key: c.key,
  accessKeyId: c.accessKeyId,
  secretAccessKey: '', // never filled in: the saved secret is not sent to the browser
  clearSecretAccessKey: false,
  region: c.region,
  buckets: c.buckets.join('\n'),
  timeoutSeconds: String(c.timeoutSeconds),
  allowReading: c.allowReading,
  readingTouched: false,
})

const bucketsOf = (text: string) => text.split('\n').map((s) => s.trim()).filter(Boolean)

export type S3Errors = Record<string, string>

export function validateS3(form: S3Form, name: string, existing: boolean): S3Errors {
  const errors: S3Errors = {}
  if (!name.trim()) errors.name = 'Give the connection a name.'
  if (!existing && !CONNECTION_KEY.test(form.key)) errors.key = 'Lower-case letters, digits and hyphens, 2–64 characters.'
  if (!ACCESS_KEY_ID.test(form.accessKeyId.trim())) errors.accessKeyId = 'Enter the id of a long-term access key: it starts with AKIA.'
  if (!REGION.test(form.region.trim())) errors.region = 'Enter the region of the buckets, such as eu-central-1.'
  const buckets = bucketsOf(form.buckets)
  const wrong = buckets.findIndex((s) => !BUCKET.test(s))
  if (buckets.length === 0) errors.buckets = 'Enter at least one bucket. Workflows can read only the buckets listed here.'
  else if (buckets.length > MAX_BUCKETS) errors.buckets = `At most ${MAX_BUCKETS} buckets.`
  else if (wrong >= 0) errors.buckets = `Line ${wrong + 1} must be a bucket's name such as bank-loan-documents: 3–63 lower-case letters, digits and hyphens, no dots.`
  const timeout = Number(form.timeoutSeconds)
  if (!Number.isInteger(timeout) || timeout < 1 || timeout > 120) errors.timeoutSeconds = '1–120 seconds.'
  return errors
}

/** The request body. The secret access key is null when left empty (the server keeps the saved one). */
export function s3Body(form: S3Form, name: string) {
  return {
    key: form.key,
    name: name.trim(),
    accessKeyId: form.accessKeyId.trim(),
    region: form.region.trim(),
    buckets: bucketsOf(form.buckets),
    timeoutSeconds: Number(form.timeoutSeconds),
    secretAccessKey: form.secretAccessKey === '' ? null : form.secretAccessKey,
    clearSecretAccessKey: form.clearSecretAccessKey,
    allowReading: form.readingTouched ? form.allowReading : null, // null: the server keeps the saved value
  }
}

export function s3ErrorsOf(error: unknown, fallback: string): S3Errors {
  if (error instanceof ApiError) {
    if (error.code === 's3_connection.key_taken') return { key: 'A connection with this key already exists.' }
    const out: S3Errors = {}
    for (const [field, messages] of Object.entries(error.problem.errors ?? {})) {
      if (messages[0]) out[field.charAt(0).toLowerCase() + field.slice(1)] = messages[0]
    }
    return Object.keys(out).length > 0 ? out : { form: error.message }
  }
  return { form: fallback }
}

/** The fields (no name: the dialog above owns it). `existing` is the connection being edited, or null for a new one. */
export function S3Fields({ form, errors, existing, onChange }: {
  form: S3Form
  errors: S3Errors
  existing: S3ConnectionDto | null
  onChange: (patch: Partial<S3Form>) => void
}) {
  return (
    <>
      <Field label="Access key id" htmlFor="s3-access-key" error={errors.accessKeyId} hint="A long-term key of an IAM user made for Verso, which can only read. It starts with AKIA.">
        <Input id="s3-access-key" className="font-mono" value={form.accessKeyId} onChange={(e) => onChange({ accessKeyId: e.target.value.toUpperCase() })} aria-invalid={!!errors.accessKeyId} autoComplete="off" spellCheck={false} />
      </Field>
      <Field label="Secret access key" htmlFor="s3-secret" error={errors.secretAccessKey} hint={existing?.hasSecretAccessKey ? 'Saved. Leave empty to keep it; typing replaces it.' : 'Stored encrypted on the server. Never shown again.'}>
        <Input id="s3-secret" type="password" autoComplete="new-password" value={form.secretAccessKey} onChange={(e) => onChange({ secretAccessKey: e.target.value, clearSecretAccessKey: false })} placeholder={existing?.hasSecretAccessKey ? '••••••••' : ''} />
      </Field>
      {existing?.hasSecretAccessKey && (
        <label className="inline-flex items-center gap-2 text-[13px] text-ink-2">
          <input type="checkbox" className="size-4 accent-cyan" checked={form.clearSecretAccessKey} onChange={(e) => onChange({ clearSecretAccessKey: e.target.checked, secretAccessKey: '' })} />
          Remove the saved secret access key
        </label>
      )}
      <Field label="Region" htmlFor="s3-region" error={errors.region} hint="Every bucket below must be in this region.">
        <Input id="s3-region" className="font-mono" value={form.region} onChange={(e) => onChange({ region: e.target.value.toLowerCase() })} aria-invalid={!!errors.region} placeholder="eu-central-1" autoComplete="off" spellCheck={false} />
      </Field>
      <Field label="Buckets" htmlFor="s3-buckets" error={errors.buckets} hint="One name per line, at most 20. Workflows can read only these buckets.">
        <Textarea id="s3-buckets" rows={3} className="font-mono" value={form.buckets} onChange={(e) => onChange({ buckets: e.target.value })} aria-invalid={!!errors.buckets} placeholder="bank-loan-documents" spellCheck={false} />
      </Field>
      <div className="grid grid-cols-[1fr_8rem] gap-3">
        <Field label="Connection key" htmlFor="s3-key" error={errors.key} hint="A short name for this connection in workflows. It cannot change.">
          <Input id="s3-key" className="font-mono" value={form.key} disabled={!!existing} onChange={(e) => onChange({ key: e.target.value.toLowerCase() })} aria-invalid={!!errors.key} placeholder="bank-s3" />
        </Field>
        <Field label="Timeout (seconds)" htmlFor="s3-timeout" error={errors.timeoutSeconds}>
          <Input id="s3-timeout" inputMode="numeric" value={form.timeoutSeconds} onChange={(e) => onChange({ timeoutSeconds: e.target.value.replace(/\D/g, '') })} aria-invalid={!!errors.timeoutSeconds} />
        </Field>
      </div>
      <ConfirmedSwitch
        checked={form.allowReading}
        label="Allow workflows to read"
        groupLabel="Confirm reading"
        question="Workflows will be able to copy files from the listed buckets into Verso. Verso never changes, moves or deletes anything in Amazon S3."
        allow="Allow reading"
        keep="Keep reading off"
        onChange={(allowReading) => onChange({ allowReading, readingTouched: true })}
      />
      <p className="m-0 text-xs text-ink-3">The IAM user's policy in AWS is the real protection: allow it s3:ListBucket and s3:GetObject on these buckets only. Replace its access key regularly.</p>
      {errors.form && <p role="alert" className="text-[13px] text-err">{errors.form}</p>}
    </>
  )
}
