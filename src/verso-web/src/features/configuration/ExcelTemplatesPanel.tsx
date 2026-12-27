import { Plus } from 'lucide-react'
import { useCallback, useEffect, useState } from 'react'

import { usePermissions } from '@/app/AuthGate'
import { StatusPill } from '@/components/StatusPill'
import { Button } from '@/components/ui/button'
import { Dialog } from '@/components/ui/dialog'
import { Field, Input } from '@/components/ui/form'
import { ApiError } from '@/lib/api/client'
import { excelTemplatesApi } from '@/lib/api/excelTemplates'
import type { ExcelTemplateDto } from '@/lib/api/generated'

type ListState = { kind: 'loading' } | { kind: 'error'; message: string } | { kind: 'ready'; items: ExcelTemplateDto[] }

const MAX_BYTES = 1024 * 1024
const workflows = (n: number) => (n === 1 ? '1 workflow' : `${n} workflows`)
const messageOf = (error: unknown, fallback: string) => (error instanceof ApiError ? (error.problem.detail ?? error.message) : error instanceof Error ? error.message : fallback)

/** A key suggested from the name: "Monthly statement" → "monthly-statement". */
const keyFrom = (name: string) =>
  name
    .toLowerCase()
    .replace(/[^a-z0-9]+/g, '-')
    .replace(/^[^a-z]+|-+$/g, '')
    .slice(0, 48)

/** Reads a chosen workbook as base64. Only the ending and the size are checked here; the server checks what is inside. */
function readWorkbook(file: File): Promise<string> {
  if (!file.name.toLowerCase().endsWith('.xlsx')) return Promise.reject(new Error('Choose an Excel workbook (.xlsx).'))
  if (file.size > MAX_BYTES) return Promise.reject(new Error('The file is larger than 1 MB. Large pictures are the usual reason: compress them in Excel.'))
  return new Promise((resolve, reject) => {
    const reader = new FileReader()
    reader.onload = () => resolve(String(reader.result).split(',')[1] ?? '')
    reader.onerror = () => reject(new Error('Could not read the file.'))
    reader.readAsDataURL(file)
  })
}

/**
 * Excel templates tab of the Configuration drawer (ADR 0078): workbooks designed in Excel that the Generate Excel step of any workflow fills. A workflow
 * keeps the file it was published with; "Publish" brings the current one to the workflows on an older file. Everyone can read the list; only
 * administrators change it.
 */
export function ExcelTemplatesPanel() {
  const canWrite = usePermissions().administer
  const [state, setState] = useState<ListState>({ kind: 'loading' })
  const [editing, setEditing] = useState<ExcelTemplateDto | 'new' | null>(null)
  const [republishing, setRepublishing] = useState<ExcelTemplateDto | null>(null)
  const [status, setStatus] = useState<string | null>(null)
  const [error, setError] = useState<string | null>(null)
  const [busy, setBusy] = useState(false)

  const load = useCallback(async (signal?: AbortSignal) => {
    try {
      setState({ kind: 'ready', items: await excelTemplatesApi.list(signal) })
    } catch (e) {
      if (e instanceof DOMException && e.name === 'AbortError') return
      setState({ kind: 'error', message: messageOf(e, 'Could not load the Excel templates.') })
    }
  }, [])

  useEffect(() => {
    const controller = new AbortController()
    void load(controller.signal)
    return () => controller.abort()
  }, [load])

  /** Runs one change, says what happened (if anything) and reads the list again. */
  const run = async (action: () => Promise<string | null>, fallback: string) => {
    setBusy(true)
    setError(null)
    setStatus(null)
    try {
      setStatus(await action())
      await load()
    } catch (e) {
      setError(messageOf(e, fallback))
    } finally {
      setBusy(false)
    }
  }

  const setActive = (t: ExcelTemplateDto) =>
    run(async () => {
      await (t.isActive ? excelTemplatesApi.deactivate(t.key) : excelTemplatesApi.activate(t.key))
      return t.isActive ? `${t.name} is deactivated: it can't be published in a workflow. Workflows already published with it keep running.` : `${t.name} is active.`
    }, 'Could not change the template.')

  const download = (t: ExcelTemplateDto) =>
    run(async () => {
      await excelTemplatesApi.download(t)
      return null
    }, 'Could not download the file.')

  const republish = (t: ExcelTemplateDto) => {
    setRepublishing(null)
    return run(async () => {
      const done = await excelTemplatesApi.republish(t.key)
      return done.workflows.length > 0 ? `Published again: ${done.workflows.map((w) => `${w.name} (version ${w.versionNumber})`).join(', ')}.` : 'No workflow was published again.'
    }, 'Could not publish the workflows again.')
  }

  return (
    <div className="px-5 py-4">
      <div className="mb-4 flex items-start justify-between gap-3">
        <div className="max-w-prose min-w-0 flex-1 text-[13px] text-ink-2">
          <p>
            Workbooks designed in Excel, for the Generate Excel step of any workflow. Type fields of the data into cells, such as{' '}
            <code>{'{{customer.name}}'}</code>. A row with <code>{'{{lines[].amount}}'}</code> repeats once per item of the list; make it the last row of its
            sheet and put totals above it.
          </p>
          <p className="mt-1.5">
            Excel shows formula totals of an emailed file only after the reader chooses Enable Editing. A workflow keeps the file it was published with.
          </p>
        </div>
        {canWrite && (
          <Button variant="primary" onClick={() => setEditing('new')}>
            <Plus /> New Excel template
          </Button>
        )}
      </div>

      {error && (
        <p role="alert" className="mb-3 rounded-lg border border-err/30 bg-err-soft px-3 py-2 text-[13px] text-err">
          {error}
        </p>
      )}
      {status && (
        <p role="status" className="mb-3 text-[13px] text-ok">
          {status}
        </p>
      )}

      {state.kind === 'loading' && <p className="text-ink-3">Loading Excel templates…</p>}
      {state.kind === 'error' && (
        <p role="alert" className="rounded-lg border border-err/30 bg-err-soft px-4 py-3 text-err">
          {state.message}
        </p>
      )}
      {state.kind === 'ready' && state.items.length === 0 && (
        <section className="rounded-lg border border-dashed border-line-strong bg-surface p-5">
          <h2 className="mb-1 text-[14.5px] font-semibold">No Excel templates yet</h2>
          <p className="text-ink-2">{canWrite ? 'Add one to make workbooks with your own layout, formats and charts.' : 'An administrator can add them here.'}</p>
        </section>
      )}
      {state.kind === 'ready' && state.items.length > 0 && (
        <ul aria-label="Excel templates" className="divide-y divide-line overflow-hidden rounded-lg border border-line bg-surface">
          {state.items.map((t) => (
            <li key={t.key} className="px-3.5 py-3">
              <div className="flex flex-wrap items-center gap-2">
                <span className="text-[13.5px] font-medium">{t.name}</span>
                <span className="font-mono text-[12px] text-ink-3">{t.key}</span>
                {!t.isActive && <StatusPill tone="neutral">Inactive</StatusPill>}
                {canWrite && (
                  <span className="ml-auto flex gap-1">
                    <Button size="sm" aria-label={`Download ${t.name}`} onClick={() => void download(t)} disabled={busy}>
                      Download
                    </Button>
                    <Button size="sm" aria-label={`Edit ${t.name}`} onClick={() => setEditing(t)} disabled={busy}>
                      Edit
                    </Button>
                    <Button size="sm" aria-label={`${t.isActive ? 'Deactivate' : 'Activate'} ${t.name}`} onClick={() => void setActive(t)} disabled={busy}>
                      {t.isActive ? 'Deactivate' : 'Activate'}
                    </Button>
                  </span>
                )}
              </div>
              <Sheets template={t} />
              <p className="mt-1 text-xs text-ink-3">
                File {t.revision} · {Math.max(1, Math.round(t.sizeBytes / 1024))} KB
                {' · '}
                {t.workflows === 0 ? 'not used yet' : `used by ${workflows(t.workflows)}`}
                {t.outdated > 0 && `, ${t.outdated} with an older file`}
              </p>
              {canWrite && t.outdated > 0 && t.isActive && (
                <Button size="sm" className="mt-2" onClick={() => setRepublishing(t)} disabled={busy}>
                  Publish {workflows(t.outdated)} with the current {t.name}
                </Button>
              )}
            </li>
          ))}
        </ul>
      )}

      {editing && (
        <TemplateDialog
          template={editing === 'new' ? null : editing}
          onClose={() => setEditing(null)}
          onSaved={(saved) => {
            setEditing(null)
            setError(null)
            setStatus(
              saved.outdated > 0
                ? `${saved.name} is saved. Workflows published from now on use it; ${workflows(saved.outdated)} still ${saved.outdated === 1 ? 'has' : 'have'} an older file.`
                : `${saved.name} is saved.`,
            )
            void load()
          }}
        />
      )}

      <Dialog
        open={republishing !== null}
        onOpenChange={(open) => !open && setRepublishing(null)}
        title="Publish with the current file"
        description={republishing && <>Publish the {workflows(republishing.outdated)} that {republishing.outdated === 1 ? 'has' : 'have'} an older file of “{republishing.name}” again?</>}
        footer={
          <>
            <Button onClick={() => setRepublishing(null)}>Cancel</Button>
            <Button variant="primary" onClick={() => republishing && void republish(republishing)}>
              Publish
            </Button>
          </>
        }
      >
        <p className="text-[13px] text-ink-2">
          Each becomes a new version with the same steps; drafts are left as they are. New runs use the new version. If the file asks for a field the data
          doesn't have, those runs are rejected, so try it with a test run first.
        </p>
      </Dialog>
    </div>
  )
}

/** What the upload check found: per sheet its list and fields, with a warning for what a reader may not expect to be sent. */
function Sheets({ template }: { template: ExcelTemplateDto }) {
  return (
    <ul aria-label={`Sheets of ${template.name}`} className="mt-1 flex flex-col gap-0.5 text-[12.5px] text-ink-2">
      {template.sheets.map((s) => (
        <li key={s.name} className="break-words">
          <span className="font-medium">{s.name}</span>
          {s.list && <> · one row per item of <code>{s.list}</code></>}
          {s.placeholders.length > 0 && <> · <code>{s.placeholders.join(', ')}</code></>}
          {s.hidden && <span className="text-warn"> · hidden sheet: people who get the file can show it</span>}
          {s.hasNotes && <span className="text-warn"> · has notes: people who get the file can read them</span>}
        </li>
      ))}
    </ul>
  )
}

function TemplateDialog({ template, onClose, onSaved }: { template: ExcelTemplateDto | null; onClose: () => void; onSaved: (saved: ExcelTemplateDto) => void }) {
  const [name, setName] = useState(template?.name ?? '')
  const [key, setKey] = useState(template?.key ?? '')
  const [keyTyped, setKeyTyped] = useState(false)
  const [file, setFile] = useState<File | null>(null)
  const [errors, setErrors] = useState<Record<string, string[]>>({})
  const [busy, setBusy] = useState(false)

  const submit = async (e: React.FormEvent) => {
    e.preventDefault()
    setBusy(true)
    setErrors({})
    let content: string | null = null
    try {
      if (file) content = await readWorkbook(file)
    } catch (problem) {
      setErrors({ file: [messageOf(problem, 'Could not read the file.')] })
      setBusy(false)
      return
    }
    try {
      onSaved(await (template ? excelTemplatesApi.update(template.key, { name, file: content, revision: template.revision }) : excelTemplatesApi.create({ key, name, file: content })))
    } catch (error) {
      const fields = error instanceof ApiError ? error.problem.errors : undefined
      if (error instanceof ApiError && error.code === 'excel_template.key_taken') setErrors({ key: ['Another Excel template already has this key.'] })
      else setErrors(fields ?? { form: [messageOf(error, 'Could not save the template.')] })
      setBusy(false)
    }
  }

  const form = errors.form ?? errors.revision
  return (
    <Dialog
      open
      onOpenChange={(open) => !open && onClose()}
      title={template ? `Edit ${template.name}` : 'New Excel template'}
      className="max-w-2xl"
      footer={
        <>
          <Button onClick={onClose}>Cancel</Button>
          <Button variant="primary" type="submit" form="excel-template" disabled={busy}>
            Save template
          </Button>
        </>
      }
    >
      <form id="excel-template" onSubmit={submit} className="flex flex-col gap-3.5" noValidate>
        <div className="grid gap-3.5 sm:grid-cols-2">
          <Field label="Name" htmlFor="xt-name" error={errors.name?.[0]}>
            <Input
              id="xt-name"
              value={name}
              maxLength={100}
              autoFocus
              placeholder="Monthly statement"
              aria-invalid={!!errors.name}
              onChange={(e) => {
                setName(e.target.value)
                if (!template && !keyTyped) setKey(keyFrom(e.target.value))
              }}
            />
          </Field>
          <Field label="Key" htmlFor="xt-key" error={errors.key?.[0]} hint={template ? "A key can't be changed." : 'Workflows refer to the template by this key. It can’t be changed later.'}>
            <Input
              id="xt-key"
              value={key}
              maxLength={48}
              disabled={!!template}
              spellCheck={false}
              className="font-mono text-[12.5px]"
              aria-invalid={!!errors.key}
              onChange={(e) => {
                setKey(e.target.value)
                setKeyTyped(true)
              }}
            />
          </Field>
        </div>
        <Field
          label={template ? 'New workbook (optional)' : 'Workbook'}
          htmlFor="xt-file"
          hint={template ? 'An .xlsx file of up to 1 MB. Leave empty to keep the current file.' : 'An .xlsx file of up to 1 MB, without macros.'}
        >
          <Input
            id="xt-file"
            type="file"
            accept=".xlsx"
            aria-invalid={!!errors.file}
            onChange={(e) => {
              setFile(e.target.files?.[0] ?? null)
              setErrors({})
            }}
          />
        </Field>
        {errors.file && (
          <div role="alert" className="rounded-lg border border-err/30 bg-err-soft px-3 py-2 text-[13px] text-err">
            <p className="font-medium">The workbook can't be used yet:</p>
            <ul className="mt-1 list-disc pl-4">
              {errors.file.map((message) => (
                <li key={message}>{message}</li>
              ))}
            </ul>
          </div>
        )}
        {form && (
          <p role="alert" className="text-[13px] text-err">
            {form[0]}
          </p>
        )}
      </form>
    </Dialog>
  )
}
