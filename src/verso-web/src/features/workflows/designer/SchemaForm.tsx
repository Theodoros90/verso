import { Plus, Trash2 } from 'lucide-react'
import { Fragment, useEffect, useId, useState, type ReactNode } from 'react'

import { Button } from '@/components/ui/button'
import { Field, Input, Select, Switch, Textarea } from '@/components/ui/form'
import { emailRelaysApi } from '@/lib/api/emailRelays'
import type { EmailRelayOptionDto } from '@/lib/api/generated'
import { sharedFunctionNames } from '@/lib/api/scriptLibrary'
import { parseRetention, retentionUnits } from '@/lib/retention'
import { cn } from '@/lib/utils'

import { jsonObjectProblem } from '../model/payloadSchema'
import { AiConnectionSelect, AiModelSelect } from './AiConnectionSelect'
import { ApiConnectionSelect } from './ApiConnectionSelect'
import { DatabaseCommandParameters, DatabaseCommandSelect } from './DatabaseCommandFields'
import { ExcelTemplateSelect } from './ExcelTemplateSelect'
import { DatabaseConnectionSelect } from './DatabaseConnectionSelect'
import { MailboxConnectionSelect } from './MailboxConnectionSelect'
import { FtpsConnectionSelect } from './FtpsConnectionSelect'
import { AzureBlobConnectionSelect, AzureBlobContainerSelect } from './AzureBlobSelects'
import { S3ConnectionSelect, S3BucketSelect } from './S3Selects'
import { SharePointConnectionSelect, SharePointSiteSelect } from './SharePointSelects'
import { PrinterConnectionSelect, PrinterTrayInput } from './PrinterConnectionSelect'
import { SftpConnectionSelect } from './SftpConnectionSelect'
import { SignatureConnectionSelect } from './SignatureConnectionSelect'
import { SmsConnectionSelect } from './SmsConnectionSelect'

interface ShowWhen {
  field: string
  equals?: string | boolean
  notEquals?: string
  filled?: boolean
}

/** The JSON Schema subset the node catalog uses (see ConfigSchemaValidator on the server), plus designer hints. */
export interface FieldSchema {
  type: 'object' | 'array' | 'string' | 'boolean' | 'integer'
  title?: string
  description?: string
  properties?: Record<string, FieldSchema>
  required?: string[]
  items?: FieldSchema
  enum?: string[]
  'x-enumLabels'?: string[]
  /** The value a step saved without this setting has (shown in its dropdown and used by `x-showWhen`), such as Lookup / enrich's `source` (ADR 0032). */
  default?: string
  /** On a database connection field: the step changes data, so the connection must allow writes. */
  'x-requires-writes'?: boolean
  /** A Call stored procedure step's connection (ADR 0039): it must allow procedures, and writes too when the step changes data. */
  'x-requires-procedures'?: boolean
  /** On an SMS or API connection field: the step sends messages or posts (ADR 0041), so the connection must allow sending. */
  'x-requires-sending'?: boolean
  /** The AI connection must allow Run AI prompt (ADR 0089). */
  'x-for-prompts'?: boolean
  /** The AI connection must allow Check data with AI (ADR 0091). */
  'x-for-checks'?: boolean
  /** Only AI connections inside the bank can be chosen (Redact data, ADR 0094). */
  'x-local-only'?: boolean
  /** An SFTP connection the step reads files through (SFTP folder input, ADR 0044), or an API connection it reads records through (ERP connector, ADR 0096): its reading switch must be on. */
  'x-requires-reading'?: boolean
  /** The setting that holds the SharePoint connection of a `sharepoint-site` field, when it isn't `connection` (Lookup / enrich, ADR 0097). */
  'x-connection-field'?: string
  /** An FTPS connection the step uploads through (Upload to FTPS, ADR 0080): its uploads switch must be on. Without it, the step reads. */
  'x-requires-uploads'?: boolean
  'x-widget'?: 'multiline' | 'template' | 'template-version' | 'data-path' | 'pattern' | 'json' | 'endpoint-path' | 'mono' | 'folder-path' | 'legacy' | 'conditions' | 'branches' | 'retention' | 'email-relay' | 'database-connection' | 'api-connection' | 'ai-connection' | 'ai-model' | 'sms-connection' | 'mailbox-connection' | 'sftp-connection' | 'ftps-connection' | 'sharepoint-connection' | 'sharepoint-site' | 'azure-blob-connection' | 'azure-blob-container' | 's3-connection' | 's3-bucket' | 'printer-connection' | 'printer-tray' | 'signature-connection' | 'sql' | 'script' | 'database-command' | 'command-parameters' | 'excel-template'
  /** On a template field: it lists email templates (ADR 0079); without it, document templates. */
  'x-templateKind'?: 'email'
  /** On a database connection field: "None" is a choice (the step is then simulated, ADR 0025). */
  'x-allow-none'?: boolean
  /** On a SQL field: the statement may not use @parameters (it runs before any run data exists, ADR 0025). */
  'x-no-parameters'?: boolean
  /** Shown only while another setting of the same step (or of the same list row) has this value (`equals`), any other value (`notEquals`), or is filled in / left empty (`filled`). A list: every rule must hold. */
  'x-showWhen'?: ShowWhen | ShowWhen[]
  maxItems?: number
  maxLength?: number
  minimum?: number
  maximum?: number
}

export interface TemplateOption {
  id: string
  name: string
  key: string
  /** `document` (also when absent) or `email` (ADR 0079). */
  kind?: string
  /** Published version numbers, newest first; undefined while loading. */
  publishedVersions?: number[]
}

export interface FormContext {
  templates: TemplateOption[]
  /** Suggestions for data-path fields (from the selected template's data model). */
  dataPaths: string[]
  /** Server issues for a settings path, e.g. `fileName` or `metadata[0].key`. */
  errorsFor: (field: string) => string[]
  readOnly: boolean
  /** Something shown right under a setting, by its name, while the setting itself is shown (such as Suggest mappings, ADR 0092). */
  below?: Record<string, ReactNode>
  /** The workflow being edited, to warn when an AI connection doesn't allow it (ADR 0087). */
  workflowId?: string
}

type Value = Record<string, unknown>

/** Settings panel generated from a node's config schema. `onChange(next, key)`: key groups typing into one undo step. */
export function SchemaForm({
  schema,
  value,
  onChange,
  ctx,
}: {
  schema: FieldSchema
  value: Value
  onChange: (next: Value, key: string) => void
  ctx: FormContext
}) {
  const listId = useId()
  const props = Object.entries(schema.properties ?? {})
    .filter(([, f]) => f['x-widget'] !== 'legacy') // legacy settings stay in the saved workflow but aren't shown
    .filter(([, f]) => shown(f['x-showWhen'], value, schema.properties ?? {}))
  if (props.length === 0) return <p className="text-[12.5px] text-ink-3">This step has no settings.</p>

  const set = (name: string, v: unknown, key = name) => {
    const next = { ...value, [name]: v }
    if (v === undefined) delete next[name] // an emptied optional number is left out, so the server default applies
    onChange(next, key)
  }

  return (
    <div className="flex flex-col gap-3">
      <datalist id={listId}>
        {ctx.dataPaths.map((p) => (
          <option key={p} value={p} />
        ))}
      </datalist>
      {props.map(([name, field]) => (
        <Fragment key={name}>
          <PropertyField
            name={name}
            path={name}
            field={field}
            value={value[name]}
            parent={value}
            required={schema.required?.includes(name) ?? false}
            writes={props.some(([, f]) => f['x-requires-writes'] === true)}
            sends={props.some(([, f]) => f['x-widget'] === 'sms-connection' && f['x-requires-sending'] === true)}
            onChange={(v, key) => set(name, v, key)}
            ctx={ctx}
            listId={listId}
          />
          {ctx.below?.[name]}
        </Fragment>
      ))}
    </div>
  )
}

function shown(rule: FieldSchema['x-showWhen'], value: Value, properties: Record<string, FieldSchema>): boolean {
  if (!rule) return true
  if (Array.isArray(rule)) return rule.every((r) => shown(r, value, properties))
  if (!shown(properties[rule.field]?.['x-showWhen'], value, properties)) return false // a setting of a hidden choice is hidden with it
  const other = value[rule.field] ?? properties[rule.field]?.default // a step saved before the setting existed has its default
  if (rule.filled !== undefined)
    return (typeof other === 'string' ? other.trim().length > 0 : Array.isArray(other) ? other.length > 0 : other !== undefined && other !== null) === rule.filled
  if (rule.notEquals !== undefined) return other !== rule.notEquals
  return other === rule.equals
}

function PropertyField({
  name,
  path,
  field,
  value,
  parent,
  required,
  writes,
  sends,
  onChange,
  ctx,
  listId,
}: {
  name: string
  path: string
  field: FieldSchema
  value: unknown
  parent: Value
  required: boolean
  /** The step changes data (one of its fields has x-requires-writes). */
  writes: boolean
  /** The step sends SMS messages (its SMS connection field has x-requires-sending): its text box counts characters. */
  sends: boolean
  onChange: (v: unknown, key: string) => void
  ctx: FormContext
  listId: string
}) {
  const id = useId()
  const errors = ctx.errorsFor(path)
  const label = required && field.type === 'string' ? `${field.title ?? name} *` : (field.title ?? name)

  if (field.type === 'array') {
    return <ArrayField path={path} field={field} value={Array.isArray(value) ? value : []} onChange={onChange} ctx={ctx} listId={listId} label={label} />
  }

  if (field.type === 'boolean') {
    return (
      <div className="flex flex-col gap-1">
        <Switch checked={value === true} onCheckedChange={(v) => onChange(v, path)} label={field.title ?? name} disabled={ctx.readOnly} />
        {errors[0] && <p className="text-xs text-err">{errors[0]}</p>}
      </div>
    )
  }

  if (field.type === 'integer') {
    return (
      <Field label={label} htmlFor={id} hint={field.description} error={errors[0]}>
        <Input
          id={id}
          type="number"
          step={1}
          min={field.minimum}
          max={field.maximum}
          disabled={ctx.readOnly}
          aria-invalid={errors.length > 0}
          value={typeof value === 'number' ? String(value) : ''}
          // Whole numbers only (the server rejects decimals): 1.5 becomes 1. Empty removes the setting.
          onChange={(e) => onChange(e.target.value === '' || Number.isNaN(Number(e.target.value)) ? undefined : Math.trunc(Number(e.target.value)), path)}
        />
      </Field>
    )
  }

  return (
    <Field label={label} htmlFor={id} hint={field.description} error={errors[0]}>
      <StringInput id={id} path={path} field={field} value={typeof value === 'string' ? value : ''} parent={parent} writes={writes} sends={sends} onChange={onChange} ctx={ctx} listId={listId} invalid={errors.length > 0} />
    </Field>
  )
}

/** Under a Run JavaScript rule: the shared functions it can call (Configuration, JavaScript functions; ADR 0051). Nothing when there are none. */
function SharedFunctionsHint() {
  const [names, setNames] = useState<string[]>([])
  useEffect(() => {
    let live = true
    void sharedFunctionNames().then((n) => live && setNames(n))
    return () => {
      live = false
    }
  }, [])
  if (names.length === 0) return null
  return (
    <p className="text-xs text-ink-3">
      Shared functions you can call: <span className="font-mono">{names.join(', ')}</span>
    </p>
  )
}

/**
 * The email connection of a Send email step: a dropdown of the global email connections (key and name only), or "Default" (empty) for the
 * Worker's default relay. A key that is no longer in the list stays selectable and is marked, so an old workflow doesn't silently change.
 */
function EmailRelaySelect({ common, value, onChange }: { common: Record<string, unknown>; value: string; onChange: (v: string) => void }) {
  const [options, setOptions] = useState<EmailRelayOptionDto[] | null>(null)
  useEffect(() => {
    const controller = new AbortController()
    emailRelaysApi
      .listOptions(controller.signal)
      .then((items) => setOptions(Array.isArray(items) ? items : []))
      .catch(() => setOptions([]))
    return () => controller.abort()
  }, [])

  const list = options ?? []
  const known = list.find((o) => o.key === value)
  return (
    <Select {...common} value={value} onChange={(e) => onChange(e.target.value)}>
      <option value="">Default email connection</option>
      {value && !known && options !== null && <option value={value}>{value} (not found)</option>}
      {value && !known && options === null && <option value={value}>{value}</option>}
      {list.map((o) => (
        <option key={o.key} value={o.key}>
          {o.name} ({o.key}){o.isActive ? '' : ', switched off'}
        </option>
      ))}
    </Select>
  )
}

function StringInput({
  id,
  path,
  field,
  value,
  parent,
  writes,
  sends,
  onChange,
  ctx,
  listId,
  invalid,
  ariaLabel,
}: {
  id?: string
  path: string
  field: FieldSchema
  value: string
  parent: Value
  writes?: boolean
  sends?: boolean
  onChange: (v: unknown, key: string) => void
  ctx: FormContext
  listId: string
  invalid: boolean
  ariaLabel?: string
}) {
  const common = { id, 'aria-label': ariaLabel, 'aria-invalid': invalid, disabled: ctx.readOnly }
  const smsHintId = useId()
  const smsCountId = useId()
  const smsTooLongId = useId()

  if (field.enum) {
    const labels = field['x-enumLabels'] ?? field.enum
    const selected = value || field.default || '' // a step saved before the setting existed shows its default
    return (
      <Select {...common} value={selected} onChange={(e) => onChange(e.target.value, path)}>
        {!field.enum.includes(selected) && <option value={selected}>{selected || 'Choose…'}</option>}
        {field.enum.map((v, i) => (
          <option key={v} value={v}>
            {labels[i] ?? v}
          </option>
        ))}
      </Select>
    )
  }

  if (field['x-widget'] === 'retention') {
    const parsed = parseRetention(value)
    const permanent = value === 'permanent'
    const unit = parsed?.unit ?? 'y'
    return (
      <div className="flex gap-2">
        <Input
          aria-label="Keep for amount"
          type="number"
          min={1}
          max={9999}
          className="w-24 flex-none"
          disabled={ctx.readOnly || permanent}
          aria-invalid={invalid}
          value={parsed ? String(parsed.amount) : ''}
          onChange={(e) => {
            const n = Math.floor(Number(e.target.value))
            onChange(n >= 1 ? `${Math.min(n, 9999)}${unit}` : '', path)
          }}
        />
        <Select
          id={id}
          aria-label="Keep for unit"
          aria-invalid={invalid}
          disabled={ctx.readOnly}
          value={permanent ? 'permanent' : unit}
          onChange={(e) => {
            const u = e.target.value
            onChange(u === 'permanent' ? 'permanent' : `${parsed?.amount ?? 1}${u}`, path)
          }}
        >
          {retentionUnits.map((u) => (
            <option key={u.value} value={u.value}>
              {parsed?.amount === 1 ? u.one : u.many}
            </option>
          ))}
          <option value="permanent">Permanently</option>
        </Select>
      </div>
    )
  }

  if (field['x-widget'] === 'email-relay') {
    return <EmailRelaySelect common={common} value={value} onChange={(v) => onChange(v, path)} />
  }

  if (field['x-widget'] === 'database-connection') {
    return (
      <DatabaseConnectionSelect
        {...common}
        requiresWrites={field['x-requires-writes'] === true || (field['x-requires-procedures'] === true && parent.effect === 'changes')}
        requiresProcedures={field['x-requires-procedures'] === true}
        allowNone={field['x-allow-none'] === true}
        value={value}
        onChange={(v) => onChange(v, path)}
      />
    )
  }

  if (field['x-widget'] === 'database-command') {
    return <DatabaseCommandSelect {...common} value={value} onChange={(v) => onChange(v, path)} />
  }

  if (field['x-widget'] === 'excel-template') {
    return <ExcelTemplateSelect {...common} value={value} onChange={(v) => onChange(v, path)} />
  }

  if (field['x-widget'] === 'command-parameters') {
    return (
      <DatabaseCommandParameters
        id={id}
        command={typeof parent.command === 'string' ? parent.command : ''}
        value={value}
        onChange={(v) => onChange(v, path)}
        listId={listId}
        disabled={ctx.readOnly}
        invalid={invalid}
      />
    )
  }

  if (field['x-widget'] === 'api-connection') {
    return (
      <ApiConnectionSelect
        {...common}
        allowNone={field['x-allow-none'] === true}
        requiresSending={field['x-requires-sending'] === true}
        requiresModifying={field['x-requires-sending'] === true && typeof parent.method === 'string' && parent.method !== 'POST'}
        requiresReading={field['x-requires-reading'] === true}
        value={value}
        onChange={(v) => onChange(v, path)}
      />
    )
  }

  if (field['x-widget'] === 'ai-connection') {
    return <AiConnectionSelect {...common} workflowId={ctx.workflowId} forPrompts={field['x-for-prompts'] === true} forChecks={field['x-for-checks'] === true} localOnly={field['x-local-only'] === true} withPictures={parent.reading === 'pictures'} fields={typeof parent.fields === 'string' ? parent.fields : typeof parent.answer === 'string' ? parent.answer : ''} model={typeof parent.model === 'string' ? parent.model : ''} value={value} onChange={(v) => onChange(v, path)} />
  }
  if (field['x-widget'] === 'ai-model') {
    return <AiModelSelect {...common} connection={typeof parent.connection === 'string' ? parent.connection : ''} value={value} onChange={(v) => onChange(v, path)} />
  }

  if (field['x-widget'] === 'sms-connection') {
    return <SmsConnectionSelect {...common} requiresSending={field['x-requires-sending'] === true} value={value} onChange={(v) => onChange(v, path)} />
  }

  if (field['x-widget'] === 'mailbox-connection') {
    return <MailboxConnectionSelect {...common} value={value} onChange={(v) => onChange(v, path)} />
  }

  if (field['x-widget'] === 'signature-connection') {
    return <SignatureConnectionSelect {...common} value={value} onChange={(v) => onChange(v, path)} />
  }
  if (field['x-widget'] === 'sftp-connection') {
    return <SftpConnectionSelect {...common} requiresReading={field['x-requires-reading'] === true} value={value} onChange={(v) => onChange(v, path)} />
  }
  if (field['x-widget'] === 'ftps-connection') {
    return <FtpsConnectionSelect {...common} requiresUploads={field['x-requires-uploads'] === true} value={value} onChange={(v) => onChange(v, path)} />
  }

  if (field['x-widget'] === 'azure-blob-connection') {
    return <AzureBlobConnectionSelect {...common} value={value} onChange={(v) => onChange(v, path)} />
  }
  if (field['x-widget'] === 's3-connection') {
    return <S3ConnectionSelect {...common} value={value} onChange={(v) => onChange(v, path)} />
  }
  if (field['x-widget'] === 'azure-blob-container') {
    return <AzureBlobContainerSelect {...common} connection={typeof parent.connection === 'string' ? parent.connection : ''} value={value} onChange={(v) => onChange(v, path)} />
  }
  if (field['x-widget'] === 's3-bucket') {
    return <S3BucketSelect {...common} connection={typeof parent.connection === 'string' ? parent.connection : ''} value={value} onChange={(v) => onChange(v, path)} />
  }

  if (field['x-widget'] === 'sharepoint-connection') {
    return <SharePointConnectionSelect {...common} value={value} onChange={(v) => onChange(v, path)} />
  }
  if (field['x-widget'] === 'sharepoint-site') {
    const connection = parent[field['x-connection-field'] ?? 'connection']
    return <SharePointSiteSelect {...common} connection={typeof connection === 'string' ? connection : ''} value={value} onChange={(v) => onChange(v, path)} />
  }

  if (field['x-widget'] === 'printer-connection') {
    return <PrinterConnectionSelect {...common} value={value} onChange={(v) => onChange(v, path)} />
  }
  if (field['x-widget'] === 'printer-tray') {
    return <PrinterTrayInput {...common} maxLength={field.maxLength} connection={typeof parent.connection === 'string' ? parent.connection : ''} value={value} onChange={(v) => onChange(v, path)} />
  }

  if (field['x-widget'] === 'sql') {
    const max = field.maxLength ?? 4000
    return (
      <div className="flex flex-col gap-1">
        <Textarea {...common} value={value} rows={8} maxLength={max} spellCheck={false} className="font-mono text-[12px]" onChange={(e) => onChange(e.target.value, path)} />
        <div className="flex items-start justify-between gap-2 text-xs text-ink-3">
          <span>
            {writes
              ? 'One INSERT, UPDATE or DELETE. Write values as @name and map them below. Use a login that can write only what this step needs.'
              : field['x-no-parameters'] === true
                ? 'One SELECT only, without @parameters: it runs on the schedule, before any run data exists. Use a read-only database login.'
                : 'One SELECT only. Write values as @name and map them below. Use a read-only database login.'}
          </span>
          <span className="flex-none tabular-nums">
            {value.length} / {max}
          </span>
        </div>
      </div>
    )
  }

  if (field['x-widget'] === 'script') {
    // A Transform data Run JavaScript rule (ADR 0048): the body of a function of `data`; it runs in the Worker only.
    const max = field.maxLength ?? 10000
    return (
      <div className="flex flex-col gap-1">
        <Textarea
          {...common}
          value={value}
          rows={8}
          maxLength={max}
          spellCheck={false}
          placeholder={"return data.amount > 1000 ? 'High' : 'Low';"}
          className="font-mono text-[12px]"
          onChange={(e) => onChange(e.target.value, path)}
        />
        <div className="flex items-start justify-between gap-2 text-xs text-ink-3">
          <span>JavaScript: read the run data as data and return the value to write. No files, network or timers; at most 2 seconds. Use Test run to try it.</span>
          <span className="flex-none tabular-nums">
            {value.length} / {max}
          </span>
        </div>
        <SharedFunctionsHint />
      </div>
    )
  }

  if (field['x-widget'] === 'template') {
    const email = field['x-templateKind'] === 'email'
    const templates = ctx.templates.filter((t) => (t.kind === 'email') === email)
    const chosen = ctx.templates.find((t) => t.id === value) // of the other kind in an imported workflow: still named, and reported by the server
    const listed = templates.some((t) => t.id === value)
    return (
      <Select {...common} value={value} onChange={(e) => onChange(e.target.value, path)}>
        <option value="">{templates.length === 0 ? (email ? 'No email templates yet' : 'No templates yet') : 'Choose a template…'}</option>
        {!listed && value && <option value={value}>{chosen ? `${chosen.name} (${email ? 'not an email template' : 'an email template'})` : `Unknown template (${value.slice(0, 8)}…)`}</option>}
        {templates.map((t) => (
          <option key={t.id} value={t.id}>
            {t.name} ({t.key}){t.publishedVersions && t.publishedVersions.length === 0 ? ', not published' : ''}
          </option>
        ))}
      </Select>
    )
  }

  if (field['x-widget'] === 'template-version') {
    const template = ctx.templates.find((t) => t.id === parent.templateId)
    const versions = template?.publishedVersions ?? []
    return (
      <Select {...common} value={value} onChange={(e) => onChange(e.target.value, path)}>
        <option value="latest-published">Latest published{versions[0] ? ` (currently v${versions[0]})` : ''}</option>
        {value !== 'latest-published' && !versions.map(String).includes(value) && <option value={value}>v{value} (not published)</option>}
        {versions.map((v) => (
          <option key={v} value={String(v)}>
            Version {v}
          </option>
        ))}
      </Select>
    )
  }

  if (field['x-widget'] === 'multiline') {
    if (sends) {
      // The message of a Send SMS step: a live count against the limit (the count is of the template as typed; the server checks the filled-in text again).
      // No maxLength attribute: a longer paste is kept and flagged instead of silently cut; the server's limit decides.
      const max = field.maxLength ?? 480
      const tooLong = value.length > max
      return (
        <div className="flex flex-col gap-1">
          <Textarea
            {...common}
            aria-invalid={invalid || tooLong}
            aria-describedby={[smsHintId, smsCountId, tooLong && smsTooLongId].filter(Boolean).join(' ')}
            value={value}
            rows={4}
            onChange={(e) => onChange(e.target.value, path)}
          />
          <div className="flex items-start justify-between gap-2 text-xs text-ink-3">
            <span id={smsHintId}>Up to 160 characters is one SMS; longer messages are sent in parts.</span>
            <span id={smsCountId} className={cn('flex-none tabular-nums', tooLong && 'font-semibold text-err')}>
              {value.length} / {max}
            </span>
          </div>
          {tooLong && (
            <p id={smsTooLongId} role="alert" className="m-0 text-xs text-err">
              Too long: at most {max} characters. Shorten the message before publishing.
            </p>
          )}
        </div>
      )
    }
    return <Textarea {...common} value={value} rows={6} onChange={(e) => onChange(e.target.value, path)} />
  }

  if (field['x-widget'] === 'json') {
    return (
      <div className="flex flex-col gap-1">
        <Textarea
          {...common}
          value={value}
          rows={10}
          spellCheck={false}
          className="font-mono text-[12px]"
          onChange={(e) => onChange(e.target.value, path)}
        />
        {jsonObjectProblem(value) && <p className="text-[12px] text-err">{jsonObjectProblem(value)}</p>}
      </div>
    )
  }

  const mono = field['x-widget'] === 'data-path' || field['x-widget'] === 'pattern' || field['x-widget'] === 'endpoint-path' || field['x-widget'] === 'mono' || field['x-widget'] === 'folder-path'
  return (
    <Input
      {...common}
      value={value}
      list={field['x-widget'] === 'data-path' ? listId : undefined}
      placeholder={field['x-widget'] === 'data-path' ? 'invoice.number' : field['x-widget'] === 'folder-path' ? 'D:\\Invoices\\in   or   \\\\fileserver\\share\\in' : undefined}
      className={cn(mono && 'font-mono text-[12.5px]')}
      spellCheck={!mono}
      onChange={(e) => onChange(e.target.value, path)}
    />
  )
}

function emptyItem(items: FieldSchema): unknown {
  if (items.type === 'string') return ''
  const obj: Value = {}
  for (const [k, f] of Object.entries(items.properties ?? {})) obj[k] = f.type === 'boolean' ? false : f.enum ? f.enum[0] : ''
  return obj
}

function ArrayField({
  path,
  field,
  value,
  onChange,
  ctx,
  listId,
  label,
}: {
  path: string
  field: FieldSchema
  value: unknown[]
  onChange: (v: unknown, key: string) => void
  ctx: FormContext
  listId: string
  label: string
}) {
  const items = field.items ?? { type: 'string' }
  const errors = ctx.errorsFor(path)
  const setItem = (i: number, v: unknown, key: string) => onChange(value.map((x, n) => (n === i ? v : x)), key)
  const full = field.maxItems !== undefined && value.length >= field.maxItems

  return (
    <fieldset className="flex flex-col gap-1.5">
      <legend className="mb-1 text-[12.5px] font-medium text-ink-2">{label}</legend>
      {value.length === 0 && <p className="text-xs text-ink-3">None yet.</p>}
      <ol className="flex flex-col gap-1.5">
        {value.map((item, i) => {
          const itemPath = `${path}[${i}]`
          const itemErrors = ctx.errorsFor(itemPath)
          return (
            <li key={i} className="flex items-start gap-1.5">
              <div className={cn('grid min-w-0 flex-1 gap-1.5', items.type === 'object' && 'grid-cols-2')}>
                {items.type === 'object' ? (
                  Object.entries(items.properties ?? {})
                    .filter(([, f]) => shown(f['x-showWhen'], item as Value, items.properties ?? {})) // e.g. a rule's script only for Run JavaScript
                    .map(([k, f]) => {
                    const sub = `${itemPath}.${k}`
                    const subErrors = ctx.errorsFor(sub)
                    if (f.type === 'boolean') {
                      return (
                        <div key={k} className="col-span-2 min-w-0" title={f.description}>
                          <Switch
                            checked={(item as Value)[k] === true}
                            onCheckedChange={(v) => setItem(i, { ...(item as Value), [k]: v }, sub)}
                            label={f.title ?? k}
                            disabled={ctx.readOnly}
                          />
                          {subErrors[0] && <p className="mt-0.5 text-xs text-err">{subErrors[0]}</p>}
                        </div>
                      )
                    }
                    return (
                      <div key={k} className={cn('min-w-0', f['x-widget'] === 'script' && 'col-span-2')}>
                        <StringInput
                          path={sub}
                          field={f}
                          value={String((item as Value)[k] ?? '')}
                          parent={item as Value}
                          onChange={(v, key) => setItem(i, { ...(item as Value), [k]: v }, key)}
                          ctx={ctx}
                          listId={listId}
                          invalid={subErrors.length > 0}
                          ariaLabel={`${label} ${i + 1}: ${f.title ?? k}`}
                        />
                        {subErrors[0] && <p className="mt-0.5 text-xs text-err">{subErrors[0]}</p>}
                      </div>
                    )
                  })
                ) : (
                  <div>
                    <StringInput
                      path={itemPath}
                      field={items}
                      value={String(item ?? '')}
                      parent={{}}
                      onChange={(v, key) => setItem(i, v, key)}
                      ctx={ctx}
                      listId={listId}
                      invalid={itemErrors.length > 0}
                      ariaLabel={`${label} ${i + 1}`}
                    />
                    {itemErrors[0] && <p className="mt-0.5 text-xs text-err">{itemErrors[0]}</p>}
                  </div>
                )}
              </div>
              {!ctx.readOnly && (
                <Button variant="ghost" size="icon" className="size-[34px] flex-none text-err" aria-label={`Remove ${label} ${i + 1}`} onClick={() => onChange(value.filter((_, n) => n !== i), path)}>
                  <Trash2 />
                </Button>
              )}
            </li>
          )
        })}
      </ol>
      {errors[0] && <p className="text-xs text-err">{errors[0]}</p>}
      {!ctx.readOnly && (
        <Button size="sm" className="self-start" disabled={full} onClick={() => onChange([...value, emptyItem(items)], path)}>
          <Plus /> Add
        </Button>
      )}
    </fieldset>
  )
}
