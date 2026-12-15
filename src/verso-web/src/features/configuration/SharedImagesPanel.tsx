import { ImageIcon, Plus } from 'lucide-react'
import { useCallback, useEffect, useState } from 'react'

import { usePermissions } from '@/app/AuthGate'
import { StatusPill } from '@/components/StatusPill'
import { Button } from '@/components/ui/button'
import { Dialog } from '@/components/ui/dialog'
import { Field, Input, Textarea } from '@/components/ui/form'
import { ApiError } from '@/lib/api/client'
import type { SharedImageSummaryDto } from '@/lib/api/generated'
import { forgetSharedImage, sharedImagesApi, useSharedImage } from '@/lib/api/sharedImages'

type ListState = { kind: 'loading' } | { kind: 'error'; message: string } | { kind: 'ready'; items: SharedImageSummaryDto[] }

const MAX_BYTES = 500 * 1024

/** Reads a chosen file as a `data:` URI, refusing anything but a PNG or JPEG of at most 500 KB (the server checks again). */
export function readPicture(file: File): Promise<string> {
  if (file.type !== 'image/png' && file.type !== 'image/jpeg') return Promise.reject(new Error('Choose a PNG or JPEG file.'))
  if (file.size > MAX_BYTES) return Promise.reject(new Error('The picture is larger than 500 KB.'))
  return new Promise((resolve, reject) => {
    const reader = new FileReader()
    reader.onload = () => resolve(String(reader.result))
    reader.onerror = () => reject(new Error('Could not read the file.'))
    reader.readAsDataURL(file)
  })
}

/** The layout's limit on a picture's `data:` URI (about 500 KB of image). */
const MAX_DATA_URI_CHARS = 700_000

/**
 * Turns pasted base64 into a PNG or JPEG `data:` URI: either a whole `data:image/png;base64,…` / `data:image/jpeg;base64,…` value, or the
 * bare base64, whose type is read from its first bytes. Spaces and line breaks are ignored. Throws with a message for anything else (the
 * server checks again).
 */
export function pastedPicture(text: string): string {
  const compact = text.replace(/\s+/g, '')
  if (!compact) throw new Error('Paste the base64 of a PNG or JPEG picture.')
  const match = /^data:([^;,]+);base64,(.*)$/.exec(compact)
  if (compact.startsWith('data:') && !match) throw new Error('Use data:image/png;base64,… or data:image/jpeg;base64,…')
  const declared = match?.[1]
  if (declared !== undefined && declared !== 'image/png' && declared !== 'image/jpeg') throw new Error('Only PNG or JPEG pictures can be used.')
  const base64 = match ? match[2]! : compact
  if (!/^[A-Za-z0-9+/]+={0,2}$/.test(base64) || base64.length % 4 !== 0) throw new Error("This isn't valid base64.")
  let head: string
  try {
    head = atob(base64.slice(0, 16))
  } catch {
    throw new Error("This isn't valid base64.")
  }
  const bytes = Array.from(head, (c) => c.charCodeAt(0))
  const type =
    bytes[0] === 0x89 && bytes[1] === 0x50 && bytes[2] === 0x4e && bytes[3] === 0x47
      ? 'image/png'
      : bytes[0] === 0xff && bytes[1] === 0xd8 && bytes[2] === 0xff
        ? 'image/jpeg'
        : null
  if (!type || (declared && declared !== type)) throw new Error('The base64 is not a PNG or JPEG picture.')
  const dataUri = `data:${type};base64,${base64}`
  if (dataUri.length > MAX_DATA_URI_CHARS) throw new Error('The picture is larger than 500 KB.')
  return dataUri
}

/** Server field errors as one message per field (camelCase), or `form` for anything else. */
function errorsOf(error: unknown, fallback: string): Record<string, string> {
  if (error instanceof ApiError) {
    if (error.code === 'shared_image.key_taken') return { key: 'A shared image with this key already exists.' }
    const out: Record<string, string> = {}
    for (const [key, messages] of Object.entries(error.problem.errors ?? {})) {
      if (messages[0]) out[key.charAt(0).toLowerCase() + key.slice(1)] = messages[0]
    }
    return Object.keys(out).length ? out : { form: error.message }
  }
  return { form: error instanceof Error ? error.message : fallback }
}

const templates = (n: number) => `${n} ${n === 1 ? 'template' : 'templates'}`

/**
 * Shared images tab of the Configuration drawer (ADR 0050): pictures such as the company logo that templates use by key. Publishing a
 * template keeps the picture of that moment; after a new picture, "Publish … with the new picture" publishes the templates still on an
 * older one again, unchanged otherwise. Everyone can see them; only administrators change them.
 */
export function SharedImagesPanel() {
  const canWrite = usePermissions().administer
  const [state, setState] = useState<ListState>({ kind: 'loading' })
  const [renaming, setRenaming] = useState<SharedImageSummaryDto | null>(null)
  const [republishing, setRepublishing] = useState<SharedImageSummaryDto | null>(null)
  const [pasting, setPasting] = useState<SharedImageSummaryDto | null>(null)
  const [message, setMessage] = useState<{ tone: 'ok' | 'err'; text: string } | null>(null)

  const load = useCallback(async (signal?: AbortSignal) => {
    try {
      setState({ kind: 'ready', items: await sharedImagesApi.list(signal) })
    } catch (e) {
      if (e instanceof DOMException && e.name === 'AbortError') return
      setState({ kind: 'error', message: e instanceof Error ? e.message : 'Could not load the shared images.' })
    }
  }, [])

  useEffect(() => {
    const controller = new AbortController()
    void load(controller.signal)
    return () => controller.abort()
  }, [load])

  /** A new picture from a chosen file or from pasted base64. Returns false (with the message shown) when it failed. */
  const replace = async (image: SharedImageSummaryDto, picture: File | string): Promise<boolean> => {
    setMessage(null)
    try {
      const dataUri = typeof picture === 'string' ? pastedPicture(picture) : await readPicture(picture)
      const updated = await sharedImagesApi.update(image.key, { name: image.name, dataUri })
      forgetSharedImage(image.key)
      await load()
      setMessage(
        updated.revision === image.revision
          ? { tone: 'ok', text: `“${image.name}” already has this picture.` }
          : { tone: 'ok', text: `New picture saved for “${image.name}”. Drafts show it now; published templates keep their picture until they are published again.` },
      )
      return true
    } catch (error) {
      setMessage({ tone: 'err', text: Object.values(errorsOf(error, 'Could not replace the picture.'))[0]! })
      return false
    }
  }

  return (
    <div className="px-5 py-4">
      <p className="mb-4 max-w-prose text-[13px] text-ink-2">
        Pictures such as the company logo, kept once and used by any template (Image element, “Use a shared image”). A template keeps the picture it was
        published with; after you upload a new one, publish the templates that use it again to bring it to their documents.
      </p>

      {canWrite && <AddForm onAdded={() => void load()} />}

      {message && (
        <p
          role={message.tone === 'err' ? 'alert' : 'status'}
          className={
            message.tone === 'err'
              ? 'mb-3 rounded-lg border border-err/30 bg-err-soft px-3 py-2 text-[13px] text-err'
              : 'mb-3 rounded-lg border border-line bg-surface px-3 py-2 text-[13px] text-ok'
          }
        >
          {message.text}
        </p>
      )}
      {state.kind === 'loading' && <p className="text-ink-3">Loading shared images…</p>}
      {state.kind === 'error' && (
        <p role="alert" className="rounded-lg border border-err/30 bg-err-soft px-4 py-3 text-err">
          {state.message}
        </p>
      )}
      {state.kind === 'ready' && state.items.length === 0 && (
        <section className="rounded-lg border border-dashed border-line-strong bg-surface p-5">
          <h2 className="mb-1 text-[14.5px] font-semibold">No shared images yet</h2>
          <p className="text-ink-2">{canWrite ? 'Add one above, such as your company logo.' : 'An administrator can add one, such as the company logo.'}</p>
        </section>
      )}
      {state.kind === 'ready' && state.items.length > 0 && (
        <ul aria-label="Shared images" className="divide-y divide-line overflow-hidden rounded-lg border border-line bg-surface">
          {state.items.map((image) => (
            <li key={image.key} className="flex flex-wrap items-center gap-3 px-3.5 py-3">
              <Thumbnail image={image} />
              <div className="min-w-0 flex-1">
                <div className="truncate text-[13.5px] font-medium">{image.name}</div>
                <div className="text-[12.5px] text-ink-3">
                  <code>{image.key}</code> · picture {image.revision} · {Math.max(1, Math.round(image.sizeBytes / 1024))} KB · used by {templates(image.templates)}
                </div>
              </div>
              {image.outdated > 0 && <StatusPill tone="warn">{templates(image.outdated)} on an older picture</StatusPill>}
              {canWrite && (
                <span className="flex flex-wrap gap-1">
                  <Button size="sm" asChild>
                    <label aria-label={`Replace the picture of ${image.name}`} className="cursor-pointer">
                      Replace picture…
                      <input
                        type="file"
                        accept="image/png,image/jpeg"
                        className="sr-only"
                        onChange={(e) => {
                          const file = e.target.files?.[0]
                          e.target.value = ''
                          if (file) void replace(image, file)
                        }}
                      />
                    </label>
                  </Button>
                  <Button size="sm" aria-label={`Paste base64 for ${image.name}`} onClick={() => setPasting(image)}>
                    Paste base64…
                  </Button>
                  <Button size="sm" aria-label={`Rename ${image.name}`} onClick={() => setRenaming(image)}>
                    Rename
                  </Button>
                  {image.outdated > 0 && (
                    <Button size="sm" variant="primary" onClick={() => setRepublishing(image)}>
                      Publish {templates(image.outdated)} with the new picture
                    </Button>
                  )}
                </span>
              )}
            </li>
          ))}
        </ul>
      )}

      <RenameDialog image={renaming} onClose={() => setRenaming(null)} onDone={() => void load()} />
      <PasteDialog image={pasting} onClose={() => setPasting(null)} onPaste={(image, text) => replace(image, text)} />
      <RepublishDialog
        image={republishing}
        onClose={() => setRepublishing(null)}
        onDone={(text) => {
          setMessage({ tone: 'ok', text })
          void load()
        }}
      />
    </div>
  )
}

function Thumbnail({ image }: { image: SharedImageSummaryDto }) {
  const picture = useSharedImage(image.key, image.revisionId)
  return (
    <div className="grid size-12 shrink-0 place-items-center overflow-hidden rounded-md border border-line bg-white">
      {picture ? <img src={picture} alt={`${image.name}, picture ${image.revision}`} className="max-h-full max-w-full object-contain" /> : <ImageIcon className="size-5 text-ink-3" aria-hidden="true" />}
    </div>
  )
}

function AddForm({ onAdded }: { onAdded: () => void }) {
  const [key, setKey] = useState('')
  const [name, setName] = useState('')
  const [file, setFile] = useState<File | null>(null)
  const [pasted, setPasted] = useState('')
  const [errors, setErrors] = useState<Record<string, string>>({})
  const [busy, setBusy] = useState(false)
  const [inputKey, setInputKey] = useState(0)

  const submit = async (e: React.FormEvent) => {
    e.preventDefault()
    const missing: Record<string, string> = {}
    if (!key.trim()) missing.key = 'Enter a key, such as logo.'
    if (!name.trim()) missing.name = 'Enter a name.'
    if (!file && !pasted.trim()) missing.dataUri = 'Choose a PNG or JPEG file, or paste its base64.'
    if (file && pasted.trim()) missing.dataUri = 'Choose a file or paste base64, not both.'
    if (Object.keys(missing).length) return setErrors(missing)
    setBusy(true)
    try {
      const dataUri = file ? await readPicture(file) : pastedPicture(pasted)
      await sharedImagesApi.create({ key: key.trim(), name: name.trim(), dataUri })
      setKey('')
      setName('')
      setFile(null)
      setPasted('')
      setInputKey((n) => n + 1)
      setErrors({})
      onAdded()
    } catch (error) {
      const errs = errorsOf(error, 'Could not add the shared image.')
      setErrors(error instanceof ApiError ? errs : { dataUri: Object.values(errs)[0]! })
    } finally {
      setBusy(false)
    }
  }

  return (
    <form onSubmit={submit} noValidate aria-label="Add a shared image" className="mb-4 grid grid-cols-1 items-start gap-3 rounded-lg border border-line bg-surface p-3.5 sm:grid-cols-[1fr_1.4fr_1.6fr_auto]">
      <Field label="Key" htmlFor="img-key" error={errors.key} hint="Lower case, digits and -">
        <Input id="img-key" value={key} onChange={(e) => setKey(e.target.value)} aria-invalid={!!errors.key} maxLength={48} placeholder="logo" spellCheck={false} />
      </Field>
      <Field label="Name" htmlFor="img-name" error={errors.name}>
        <Input id="img-name" value={name} onChange={(e) => setName(e.target.value)} aria-invalid={!!errors.name} maxLength={100} placeholder="Company logo" />
      </Field>
      <Field label="Picture (PNG or JPEG, up to 500 KB)" htmlFor="img-file" error={errors.dataUri}>
        <Input key={inputKey} id="img-file" type="file" accept="image/png,image/jpeg" onChange={(e) => setFile(e.target.files?.[0] ?? null)} aria-invalid={!!errors.dataUri} />
      </Field>
      <Button variant="primary" type="submit" disabled={busy} className="sm:mt-[22px]">
        <Plus /> Add image
      </Button>
      <Field label="Or paste base64" htmlFor="img-base64" hint="The bare base64 of a PNG or JPEG, or a whole data:image/png;base64,… value." className="sm:col-span-4">
        <Textarea
          id="img-base64"
          value={pasted}
          onChange={(e) => setPasted(e.target.value)}
          rows={2}
          spellCheck={false}
          placeholder="iVBORw0KGgo… or data:image/png;base64,iVBORw0KGgo…"
          className="font-mono text-[12px]"
        />
      </Field>
      {errors.form && (
        <p role="alert" className="text-[13px] text-err sm:col-span-4">
          {errors.form}
        </p>
      )}
    </form>
  )
}

/** A new picture for a shared image from pasted base64. Closes only when the picture was saved. */
function PasteDialog({
  image,
  onClose,
  onPaste,
}: {
  image: SharedImageSummaryDto | null
  onClose: () => void
  onPaste: (image: SharedImageSummaryDto, text: string) => Promise<boolean>
}) {
  const [text, setText] = useState('')
  const [error, setError] = useState<string | null>(null)
  const [busy, setBusy] = useState(false)

  useEffect(() => {
    setText('')
    setError(null)
  }, [image])

  const submit = async (e: React.FormEvent) => {
    e.preventDefault()
    if (!image) return
    try {
      pastedPicture(text) // checked here first, so a mistake shows in the dialog
    } catch (err) {
      return setError(err instanceof Error ? err.message : 'This isn’t a PNG or JPEG picture.')
    }
    setBusy(true)
    const saved = await onPaste(image, text)
    setBusy(false)
    if (saved) onClose()
    else setError('The picture was not saved; see the message on the page.')
  }

  return (
    <Dialog
      open={image !== null}
      onOpenChange={(open) => !open && onClose()}
      title="Paste base64"
      description={image && <>A new picture for “{image.name}”, from the base64 of a PNG or JPEG (up to 500 KB).</>}
      footer={
        <>
          <Button onClick={onClose}>Cancel</Button>
          <Button variant="primary" type="submit" form="paste-shared-image" disabled={busy}>
            Save picture
          </Button>
        </>
      }
    >
      <form id="paste-shared-image" onSubmit={submit} noValidate>
        <Field label="Base64" htmlFor="img-paste" error={error ?? undefined} hint="The bare base64, or a whole data:image/png;base64,… value.">
          <Textarea id="img-paste" value={text} onChange={(e) => setText(e.target.value)} rows={6} spellCheck={false} aria-invalid={!!error} className="font-mono text-[12px]" autoFocus />
        </Field>
      </form>
    </Dialog>
  )
}

function RenameDialog({ image, onClose, onDone }: { image: SharedImageSummaryDto | null; onClose: () => void; onDone: () => void }) {
  const [name, setName] = useState('')
  const [errors, setErrors] = useState<Record<string, string>>({})
  const [busy, setBusy] = useState(false)

  useEffect(() => {
    setName(image?.name ?? '')
    setErrors({})
  }, [image])

  const submit = async (e: React.FormEvent) => {
    e.preventDefault()
    if (!image) return
    if (!name.trim()) return setErrors({ name: 'Enter a name.' })
    setBusy(true)
    try {
      await sharedImagesApi.update(image.key, { name: name.trim(), dataUri: null })
      onDone()
      onClose()
    } catch (error) {
      setErrors(errorsOf(error, 'Could not rename the shared image.'))
    } finally {
      setBusy(false)
    }
  }

  return (
    <Dialog
      open={image !== null}
      onOpenChange={(open) => !open && onClose()}
      title="Rename shared image"
      description="The key templates use stays the same."
      footer={
        <>
          <Button onClick={onClose}>Cancel</Button>
          <Button variant="primary" type="submit" form="rename-shared-image" disabled={busy}>
            Save
          </Button>
        </>
      }
    >
      <form id="rename-shared-image" onSubmit={submit} className="flex flex-col gap-3.5" noValidate>
        <Field label="Name" htmlFor="img-rename" error={errors.name}>
          <Input id="img-rename" value={name} onChange={(e) => setName(e.target.value)} aria-invalid={!!errors.name} maxLength={100} autoFocus />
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

function RepublishDialog({ image, onClose, onDone }: { image: SharedImageSummaryDto | null; onClose: () => void; onDone: (message: string) => void }) {
  const [error, setError] = useState<string | null>(null)
  const [busy, setBusy] = useState(false)

  useEffect(() => setError(null), [image])

  const confirm = async () => {
    if (!image) return
    setBusy(true)
    try {
      const result = await sharedImagesApi.republish(image.key)
      onDone(
        result.templates.length === 0
          ? 'Every template already has the new picture.'
          : `Published with the new picture: ${result.templates.map((t) => `${t.name} (version ${t.versionNumber})`).join(', ')}.`,
      )
      onClose()
    } catch (e) {
      setError(errorsOf(e, 'Could not publish the templates.').form ?? 'Could not publish the templates.')
    } finally {
      setBusy(false)
    }
  }

  return (
    <Dialog
      open={image !== null}
      onOpenChange={(open) => !open && onClose()}
      title="Publish with the new picture"
      description={image && <>Publish the {templates(image.outdated)} that use “{image.name}” with an older picture again, with the new picture?</>}
      footer={
        <>
          <Button onClick={onClose}>Cancel</Button>
          <Button variant="primary" onClick={() => void confirm()} disabled={busy}>
            Publish
          </Button>
        </>
      }
    >
      {error ? (
        <p role="alert" className="text-[13px] text-err">
          {error}
        </p>
      ) : (
        <p className="text-[13px] text-ink-2">
          Each becomes a new version with the same content and formats; nothing else changes and drafts are left as they are. Workflows using the latest published
          version get the new picture from their next run; a workflow pinned to a version number keeps that version's picture.
        </p>
      )}
    </Dialog>
  )
}
