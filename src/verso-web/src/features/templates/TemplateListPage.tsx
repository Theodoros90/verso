import { MoreHorizontal, Plus } from 'lucide-react'
import { DropdownMenu } from 'radix-ui'
import { useEffect, useState } from 'react'
import { Link, useNavigate, useSearchParams } from 'react-router'

import { usePermissions } from '@/app/AuthGate'
import { StatusPill } from '@/components/StatusPill'
import { Button } from '@/components/ui/button'
import { Dialog } from '@/components/ui/dialog'
import { Field, Input, Select, Textarea } from '@/components/ui/form'
import { ApiError } from '@/lib/api/client'
import { documentCategoriesApi } from '@/lib/api/documentCategories'
import type { DocumentCategoryDto, TemplateSummaryDto } from '@/lib/api/generated'
import { templatesApi } from '@/lib/api/templates'

import { DeleteTemplateDialog } from './DeleteTemplateDialog'

type ListState = { kind: 'loading' } | { kind: 'error'; message: string } | { kind: 'ready'; items: TemplateSummaryDto[] }

const dateFormat = new Intl.DateTimeFormat('en-GB', { day: '2-digit', month: 'short', year: 'numeric', hour: '2-digit', minute: '2-digit' })

/** Mini page thumbnail from the design reference (.tpl-thumb / .mini); an email template gets a message with a button. Decorative. */
function Thumb({ email }: { email: boolean }) {
  if (email)
    return (
      <div aria-hidden="true" className="grid h-[120px] place-items-center bg-[var(--stage)]">
        <div className="w-[104px] border-t-[3px] border-[#1A3442] bg-white p-2.5 shadow-[var(--sheet-shadow)]">
          <i className="mb-[7px] block h-[6px] w-[55%] rounded-sm bg-[#1A232C]" />
          <i className="mb-[5px] block h-1 rounded-sm bg-[#DCE2E8]" />
          <i className="mb-[8px] block h-1 w-[80%] rounded-sm bg-[#DCE2E8]" />
          <i className="block h-[11px] w-[45%] rounded-[3px] bg-[#1A3442]" />
        </div>
      </div>
    )
  return (
    <div aria-hidden="true" className="grid h-[120px] place-items-end justify-center bg-[var(--stage)] pt-3.5">
      <div className="h-[106px] w-[120px] bg-white p-2.5 shadow-[var(--sheet-shadow)]">
        <i className="mb-[5px] block h-[7px] w-[45%] rounded-sm bg-[#1A232C]" />
        <i className="mb-[5px] block h-1 w-[30%] rounded-sm bg-cyan" />
        <i className="mb-[5px] block h-1 rounded-sm bg-[#DCE2E8]" />
        <i className="mb-[5px] block h-1 w-[80%] rounded-sm bg-[#DCE2E8]" />
        <i className="mb-[5px] block h-1 rounded-sm bg-[#DCE2E8]" />
        <i className="block h-1 w-[60%] rounded-sm bg-[#DCE2E8]" />
      </div>
    </div>
  )
}

export function TemplateListPage() {
  const [state, setState] = useState<ListState>({ kind: 'loading' })
  const [creating, setCreating] = useState(false)
  const [categories, setCategories] = useState<DocumentCategoryDto[]>([])
  const [params, setParams] = useSearchParams()
  const categoryFilter = params.get('category') ?? ''
  const kindParam = params.get('kind')
  const kindFilter = kindParam === 'document' || kindParam === 'email' ? kindParam : ''
  const permissions = usePermissions()
  const canCreate = permissions.templateAuthoring
  const canDelete = permissions.administer
  const [deleting, setDeleting] = useState<TemplateSummaryDto | null>(null)
  const [reloads, setReloads] = useState(0)
  const [notice, setNotice] = useState<string | null>(null)

  // Only active categories are offered; if the request fails the list and the dialog still work without them.
  useEffect(() => {
    const controller = new AbortController()
    documentCategoriesApi
      .list(false, controller.signal)
      .then((items) => setCategories(items.filter((c) => c.isActive)))
      .catch(() => undefined)
    return () => controller.abort()
  }, [])

  useEffect(() => {
    const controller = new AbortController()
    templatesApi
      .list(1, 100, controller.signal, categoryFilter || undefined, kindFilter || undefined)
      .then((page) => setState({ kind: 'ready', items: page.items }))
      .catch((e: unknown) => {
        if (e instanceof DOMException && e.name === 'AbortError') return
        setState({ kind: 'error', message: e instanceof Error ? e.message : 'Could not load templates.' })
      })
    return () => controller.abort()
  }, [categoryFilter, kindFilter, reloads])

  const setFilter = (name: 'category' | 'kind', value: string) => {
    setState({ kind: 'loading' })
    const next = { category: categoryFilter, kind: kindFilter, [name]: value }
    setParams(Object.fromEntries(Object.entries(next).filter(([, v]) => v)), { replace: true })
  }

  return (
    <div className="max-w-[1440px] px-4 pt-6 pb-10 md:px-7">
      <div className="mb-5 flex flex-wrap items-center gap-3">
        <p className="max-w-prose text-ink-2">Document and email templates. Open one to edit its draft, or create a new one.</p>
        <Select aria-label="Filter by kind" value={kindFilter} onChange={(e) => setFilter('kind', e.target.value)} className="ml-auto w-auto">
          <option value="">Documents and emails</option>
          <option value="document">Documents</option>
          <option value="email">Emails</option>
        </Select>
        <Select aria-label="Filter by category" value={categoryFilter} onChange={(e) => setFilter('category', e.target.value)} className="w-auto">
          <option value="">All categories</option>
          <option value="none">Uncategorized</option>
          {categories.map((c) => (
            <option key={c.id} value={c.id}>
              {c.name}
            </option>
          ))}
        </Select>
        {canCreate && (
          <Button variant="primary" onClick={() => setCreating(true)}>
            <Plus /> New template
          </Button>
        )}
      </div>

      {notice && (
        <p role="status" className="mb-4 rounded-lg border border-ok/30 bg-ok-soft px-4 py-2.5 text-[13px] text-ok">
          {notice}
        </p>
      )}
      {state.kind === 'loading' && <p className="text-ink-3">Loading templates…</p>}
      {state.kind === 'error' && (
        <p role="alert" className="rounded-lg border border-err/30 bg-err-soft px-4 py-3 text-err">
          {state.message}
        </p>
      )}
      {state.kind === 'ready' && state.items.length === 0 && (
        <section className="max-w-xl rounded-lg border border-dashed border-line-strong bg-surface p-6">
          <h2 className="mb-1 text-[14.5px] font-semibold">{categoryFilter ? 'No templates in this category' : kindFilter ? 'No templates of this kind' : 'No templates yet'}</h2>
          <p className="text-ink-2">{categoryFilter || kindFilter ? 'Choose another filter or show all templates.' : 'Create the first template to start designing.'}</p>
        </section>
      )}
      {state.kind === 'ready' && state.items.length > 0 && (
        <ul aria-label="Templates" className="grid grid-cols-[repeat(auto-fill,minmax(200px,1fr))] gap-3.5">
          {state.items.map((t) => (
            <li key={t.id} className="relative">
              <Link
                to={`/templates/${t.id}`}
                className="block overflow-hidden rounded-[10px] border border-line bg-surface text-ink no-underline hover:border-line-strong"
              >
                <Thumb email={t.kind === 'email'} />
                <div className="px-3 py-2.5">
                  <div className="truncate text-[13.5px] font-semibold">{t.name}</div>
                  <div className="font-mono text-[11.5px] text-ink-3">{t.key}</div>
                  <div className="mt-1.5 flex flex-wrap items-center gap-1.5">
                    {t.latestPublishedVersion != null && <StatusPill tone="ok">v{t.latestPublishedVersion}</StatusPill>}
                    {t.hasDraft && <StatusPill tone="warn">Draft</StatusPill>}
                    {t.kind === 'email' && <StatusPill tone="neutral">Email</StatusPill>}
                    {t.categoryName && <StatusPill tone="neutral">{t.categoryName}</StatusPill>}
                  </div>
                  <div className="mt-1 text-[12px] text-ink-3">Edited {dateFormat.format(new Date(t.updatedAt))}</div>
                </div>
              </Link>
              {canDelete && <TemplateMenu template={t} onDelete={() => setDeleting(t)} />}
            </li>
          ))}
        </ul>
      )}

      <NewTemplateDialog open={creating} onOpenChange={setCreating} categories={categories} />
      {deleting && (
        <DeleteTemplateDialog
          template={deleting}
          open
          onOpenChange={(open) => !open && setDeleting(null)}
          onDone={() => {
            setNotice(`“${deleting.name}” was deleted.`)
            setReloads((n) => n + 1)
          }}
        />
      )}
    </div>
  )
}

/** The “⋯” menu of a card, for administrators: Delete… (asks first; the API refuses a template a workflow names or a run or document used, ADR 0058). */
function TemplateMenu({ template, onDelete }: { template: TemplateSummaryDto; onDelete: () => void }) {
  return (
    <DropdownMenu.Root>
      <DropdownMenu.Trigger asChild>
        <Button variant="ghost" size="icon" aria-label={`Actions for ${template.name}`} className="absolute top-2 right-2 size-7 bg-surface/80">
          <MoreHorizontal />
        </Button>
      </DropdownMenu.Trigger>
      <DropdownMenu.Portal>
        <DropdownMenu.Content align="end" sideOffset={4} className="z-50 min-w-40 rounded-lg border border-line bg-surface p-1 shadow-lg">
          <DropdownMenu.Item className="cursor-pointer rounded px-2.5 py-1.5 text-[13px] text-err outline-none data-[highlighted]:bg-surface-2" onSelect={onDelete}>
            Delete…
          </DropdownMenu.Item>
        </DropdownMenu.Content>
      </DropdownMenu.Portal>
    </DropdownMenu.Root>
  )
}

const KEY_PATTERN = /^[A-Z][A-Z0-9-]{1,31}$/

function NewTemplateDialog({ open, onOpenChange, categories }: { open: boolean; onOpenChange: (open: boolean) => void; categories: DocumentCategoryDto[] }) {
  const navigate = useNavigate()
  const [kind, setKind] = useState<'document' | 'email'>('document')
  const [key, setKey] = useState('')
  const [name, setName] = useState('')
  const [description, setDescription] = useState('')
  const [categoryId, setCategoryId] = useState('')
  const [errors, setErrors] = useState<Record<string, string>>({})
  const [busy, setBusy] = useState(false)

  const submit = async (e: React.FormEvent) => {
    e.preventDefault()
    const local: Record<string, string> = {}
    if (!KEY_PATTERN.test(key)) local.key = '2–32 characters: A–Z, 0–9 and -, starting with a letter.'
    if (!name.trim()) local.name = 'Enter a name.'
    setErrors(local)
    if (Object.keys(local).length) return

    setBusy(true)
    try {
      const created = await templatesApi.create({ key, name: name.trim(), description: description.trim() || null, documentType: 'Invoice', categoryId: categoryId || undefined, kind: kind === 'email' ? kind : undefined })
      navigate(`/templates/${created.id}`)
    } catch (error) {
      if (error instanceof ApiError) {
        if (error.code === 'template.key_taken') setErrors({ key: 'A template with this key already exists.' })
        else if (error.problem.errors) {
          const mapped: Record<string, string> = {}
          for (const [k, v] of Object.entries(error.problem.errors)) mapped[k.toLowerCase()] = v[0] ?? 'Invalid.'
          setErrors(mapped)
        } else setErrors({ form: error.message })
      } else setErrors({ form: 'Could not create the template.' })
    } finally {
      setBusy(false)
    }
  }

  return (
    <Dialog
      open={open}
      onOpenChange={onOpenChange}
      title="New template"
      description="It starts as a draft. The kind and the key can't be changed later."
      footer={
        <>
          <Button onClick={() => onOpenChange(false)}>Cancel</Button>
          <Button variant="primary" type="submit" form="new-template" disabled={busy}>
            Create
          </Button>
        </>
      }
    >
      <form id="new-template" onSubmit={submit} className="flex flex-col gap-3.5" noValidate>
        <Field label="Kind" htmlFor="tpl-kind" error={errors.kind} hint={kind === 'email' ? 'A designed message for Generate HTML email. It starts with a short example.' : 'Pages for PDF and Word documents.'}>
          <Select id="tpl-kind" value={kind} onChange={(e) => setKind(e.target.value as 'document' | 'email')}>
            <option value="document">Document</option>
            <option value="email">Email</option>
          </Select>
        </Field>
        <Field label="Key" htmlFor="tpl-key" hint={kind === 'email' ? 'For example EML-INVOICE' : 'For example INV-STD'} error={errors.key}>
          <Input id="tpl-key" value={key} onChange={(e) => setKey(e.target.value.toUpperCase())} aria-invalid={!!errors.key} className="font-mono" autoFocus />
        </Field>
        <Field label="Name" htmlFor="tpl-name" error={errors.name}>
          <Input id="tpl-name" value={name} onChange={(e) => setName(e.target.value)} aria-invalid={!!errors.name} />
        </Field>
        <Field label="Description (optional)" htmlFor="tpl-desc" error={errors.description}>
          <Textarea id="tpl-desc" value={description} onChange={(e) => setDescription(e.target.value)} />
        </Field>
        <Field label="Category (optional)" htmlFor="tpl-category" error={errors.categoryid}>
          <Select id="tpl-category" value={categoryId} onChange={(e) => setCategoryId(e.target.value)}>
            <option value="">None</option>
            {categories.map((c) => (
              <option key={c.id} value={c.id}>
                {c.name}
              </option>
            ))}
          </Select>
        </Field>
        {errors.form && (
          <p role="alert" className="text-[13px] text-err">
            {errors.form}
          </p>
        )}
      </form>
    </Dialog>
  )
}
