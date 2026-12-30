import { Sparkles, Trash2 } from 'lucide-react'
import { useEffect, useId, useMemo, useRef, useState } from 'react'

import { Button } from '@/components/ui/button'
import { Dialog } from '@/components/ui/dialog'
import { Field, Input, Select, Textarea } from '@/components/ui/form'
import { aiProviderName, isCloudProvider } from '@/features/connections/AiFields'
import { ApiError } from '@/lib/api/client'
import type { TemplateTextDto, TemplateTextOptionDto } from '@/lib/api/generated'
import { templateTextsApi } from '@/lib/api/templateTexts'
import { cn } from '@/lib/utils'

import { markText, sizeProblem, usedFields, type Segment, type TextPiece } from '../model/aiText'
import { isValidPath } from '../model/bindings'
import { MAX_EMAIL_LINE_CHARS } from '../model/email'
import type { Layout } from '../model/layout'
import { scalarPaths, type SchemaField } from '../model/schema'

export const WRITE_POLL_MS = 1000
/** The Worker gives the model 90 seconds; poll a little longer than that. */
export const WRITE_POLL_LIMIT = 110
const STORAGE_KEY = 'verso.writeWithAi'
const MAX_FIELDS = 100
const MAX_DESCRIPTION = 1000

export interface AcceptedText {
  pieces: TextPiece[]
  subject?: string
  previewText?: string
}

type State = { kind: 'form'; error?: string; fieldErrors?: Record<string, string[]> } | { kind: 'running' } | { kind: 'done' }

/** An email's own line in the review: used only when ticked. */
interface Line {
  text: string
  use: boolean
}

function remembered(options: TemplateTextOptionDto[]): { connection: string; model: string } {
  try {
    const saved = JSON.parse(localStorage.getItem(STORAGE_KEY) ?? '{}') as { connection?: string; model?: string }
    const option = options.find((o) => o.key === saved.connection)
    if (option) return { connection: option.key, model: option.models.some((m) => m.name === saved.model) ? saved.model! : '' }
  } catch {
    // a broken note in the browser is no reason to stop
  }
  return only(options.length === 1 ? options[0] : undefined)
}

/** A single choice is made for the author. */
const only = (option: TemplateTextOptionDto | undefined) => ({ connection: option?.key ?? '', model: option?.models.length === 1 ? option.models[0]!.name : '' })

const typeOf = (field: SchemaField) => (field.kind === 'date' ? 'date' : field.kind === 'number' || field.kind === 'integer' ? 'number' : field.kind === 'boolean' ? 'boolean' : 'text')

/**
 * Write with AI (ADR 0093): the author describes a text, an AI model writes a first version, and the author corrects it before it goes into the draft. The model
 * gets the description and the names of the ticked fields, never the sample data. Nothing changes until Insert, and saving and publishing stay the author's.
 */
export function WriteWithAiDialog({
  open,
  onOpenChange,
  templateId,
  layout,
  fields,
  options,
  onInsert,
  pollMs = WRITE_POLL_MS,
}: {
  open: boolean
  onOpenChange: (open: boolean) => void
  templateId: string
  layout: Layout
  fields: SchemaField[]
  /** The connections that allow Write with AI. */
  options: TemplateTextOptionDto[]
  onInsert: (text: AcceptedText) => void
  /** Tests shorten the wait between polls. */
  pollMs?: number
}) {
  const [{ connection, model }, setTarget] = useState(() => remembered(options))
  const [description, setDescription] = useState('')
  const [language, setLanguage] = useState('en')
  const [tone, setTone] = useState('neutral')
  const [length, setLength] = useState('short')
  const [ticked, setTicked] = useState<string[]>([])
  const [state, setState] = useState<State>({ kind: 'form' })
  const [pieces, setPieces] = useState<TextPiece[]>([])
  const [subject, setSubject] = useState<Line>({ text: '', use: false })
  const [previewText, setPreviewText] = useState<Line>({ text: '', use: false })
  const alive = useRef(true)
  const id = useId()
  const email = layout.email

  useEffect(() => {
    alive.current = true
    return () => {
      alive.current = false
    }
  }, [])

  const choices = useMemo(() => scalarPaths(fields).filter((f) => isValidPath(f.path)), [fields])
  const chosen = choices.filter((f) => ticked.includes(f.path)) // a field removed from the data model since is no longer sent
  const paths = chosen.map((f) => f.path)
  const option = options.find((o) => o.key === connection)
  const running = state.kind === 'running'
  const canAsk = option !== undefined && option.models.some((m) => m.name === model) && description.trim() !== '' && chosen.length <= MAX_FIELDS && !running

  const show = (result: TemplateTextDto) => {
    setPieces(result.parts.map((p) => ({ kind: p.kind === 'heading' ? 'heading' : 'paragraph', text: p.text })))
    // Ticked at first only where nothing would be replaced.
    setSubject({ text: result.subject ?? '', use: !!result.subject && !email?.subject })
    setPreviewText({ text: result.previewText ?? '', use: !!result.previewText && !email?.previewText })
    setState({ kind: 'done' })
  }

  const ask = async () => {
    localStorage.setItem(STORAGE_KEY, JSON.stringify({ connection, model }))
    setState({ kind: 'running' })
    try {
      let result = await templateTextsApi.request({
        templateId, connection, model, language, tone, length, description: description.trim(), fields: chosen.map((f) => ({ path: f.path, type: typeOf(f) })),
      })
      for (let i = 0; i < WRITE_POLL_LIMIT && (result.status === 'Queued' || result.status === 'Running'); i++) {
        await new Promise((resolve) => setTimeout(resolve, pollMs))
        if (!alive.current) return
        result = await templateTextsApi.get(result.id)
      }
      if (!alive.current) return
      if (result.status === 'Succeeded') show(result)
      else setState({ kind: 'form', error: result.status === 'Failed' ? (result.message ?? 'The text could not be written.') : 'The Worker has not answered yet. Is the Worker running?' })
    } catch (e) {
      if (!alive.current) return
      setState({ kind: 'form', error: e instanceof ApiError ? e.message : 'The text could not be requested.', fieldErrors: e instanceof ApiError ? e.problem.errors : undefined })
    }
  }

  const fieldError = (name: string) => (state.kind === 'form' ? state.fieldErrors?.[name]?.join(' ') : undefined)

  // ---------- review ----------

  const kept = pieces.filter((p) => p.text.trim() !== '')
  const lines = email ? [subject, previewText].filter((l) => l.use) : []
  const texts = [...kept.map((p) => p.text), ...lines.map((l) => l.text)]
  const blocked = texts.some((t) => markText(t, paths, description).some((s) => s.tone === 'block'))
  const badLine = lines.some((l) => l.text.trim() === '' || l.text.length > MAX_EMAIL_LINE_CHARS)
  const size = sizeProblem(layout, kept)
  const used = usedFields(texts)
  const unused = paths.filter((p) => !used.has(p))

  const insert = () => {
    onInsert({
      pieces: kept.map((p) => ({ ...p, text: p.text.trim() })),
      ...(email && subject.use ? { subject: subject.text.trim() } : {}),
      ...(email && previewText.use ? { previewText: previewText.text.trim() } : {}),
    })
    setState({ kind: 'form' })
    onOpenChange(false)
  }

  const footer =
    state.kind === 'done' ? (
      <>
        <Button onClick={() => setState({ kind: 'form' })}>Back</Button>
        <Button variant="primary" disabled={texts.length === 0 || blocked || badLine || size !== undefined} onClick={insert}>
          Insert
        </Button>
      </>
    ) : (
      <>
        <Button onClick={() => onOpenChange(false)}>Cancel</Button>
        <Button variant="primary" disabled={!canAsk} onClick={() => void ask()}>
          <Sparkles aria-hidden="true" /> {running ? 'Writing…' : 'Write'}
        </Button>
      </>
    )

  return (
    <Dialog
      open={open}
      onOpenChange={onOpenChange}
      title="Write with AI"
      description={state.kind === 'done' ? 'Correct the text, then insert it. Every customer who gets this template will read it.' : `Describe the ${email ? 'email' : 'text'}. An AI model writes a first version for you to correct.`}
      footer={footer}
      className="max-w-2xl"
    >
      {state.kind === 'done' ? (
        <div className="flex flex-col gap-3.5">
          <p className="rounded-md bg-warn-soft px-2.5 py-1.5 text-[12.5px] text-warn">
            Verso can&apos;t tell whether the text is true, legal or suitable. Read every sentence, also what isn&apos;t marked.
          </p>
          {email && (
            <>
              <LineReview label="Subject" line={subject} replaces={email.subject} onChange={setSubject} fields={paths} description={description} />
              <LineReview label="Preview text" line={previewText} replaces={email.previewText} onChange={setPreviewText} fields={paths} description={description} />
            </>
          )}
          <ol aria-label="Suggested text" className="flex flex-col gap-3">
            {pieces.map((piece, i) => {
              const name = `${piece.kind === 'heading' ? 'Heading' : 'Paragraph'} ${i + 1}`
              return (
                <li key={i} className="flex flex-col gap-1">
                  <div className="flex items-center justify-between">
                    <label htmlFor={`${id}-${i}`} className="text-[12.5px] font-medium text-ink-2">
                      {name}
                    </label>
                    <Button size="icon" variant="ghost" aria-label={`Remove ${name.toLowerCase()}`} onClick={() => setPieces((all) => all.filter((_, j) => j !== i))}>
                      <Trash2 />
                    </Button>
                  </div>
                  <Textarea
                    id={`${id}-${i}`}
                    rows={piece.kind === 'heading' ? 1 : Math.min(10, Math.max(2, Math.ceil(piece.text.length / 80)))}
                    className={cn(piece.kind === 'heading' && 'min-h-9 font-semibold')}
                    value={piece.text}
                    onChange={(e) => setPieces((all) => all.map((p, j) => (j === i ? { ...p, text: e.target.value } : p)))}
                  />
                  <Marks segments={markText(piece.text, paths, description)} />
                </li>
              )
            })}
          </ol>
          {blocked && (
            <p role="status" className="text-[12.5px] text-err">
              Fix or remove what is marked in red before you insert the text.
            </p>
          )}
          {size && (
            <p role="alert" className="text-[12.5px] text-err">
              {size}
            </p>
          )}
          {unused.length > 0 && <p className="text-xs text-ink-3">Ticked but not used: {unused.join(', ')}.</p>}
          {used.size > 0 && (
            <p className="text-xs text-ink-3">If one of these fields is empty for a customer, their document fails. Use only fields that are always filled, or add a Show when rule after inserting.</p>
          )}
        </div>
      ) : (
        <div className="flex flex-col gap-3.5">
          <Field
            label="What should it say?"
            htmlFor={`${id}-description`}
            error={fieldError('description')}
            hint="Give the deadlines, amounts and contact details it should mention. Don't type customer details here: this text is sent to the model."
          >
            <Textarea
              id={`${id}-description`}
              rows={3}
              maxLength={MAX_DESCRIPTION}
              disabled={running}
              value={description}
              placeholder="A polite second reminder that an invoice is overdue. Ask them to call if they have already paid."
              onChange={(e) => setDescription(e.target.value)}
            />
          </Field>
          <div className="grid grid-cols-3 gap-2.5">
            <Choice id={`${id}-language`} label="Language" value={language} onChange={setLanguage} disabled={running} options={[['en', 'English'], ['el', 'Greek']]} />
            <Choice id={`${id}-tone`} label="Tone" value={tone} onChange={setTone} disabled={running} options={[['neutral', 'Neutral'], ['friendly', 'Friendly'], ['firm', 'Firm']]} />
            <Choice id={`${id}-length`} label="Length" value={length} onChange={setLength} disabled={running} options={[['short', 'Short'], ['medium', 'Medium'], ['long', 'Long']]} />
          </div>
          <fieldset className="m-0 flex flex-col gap-1.5 border-0 p-0" disabled={running}>
            <legend className="mb-1 p-0 text-[12.5px] font-medium text-ink-2">Fields the text may use ({chosen.length})</legend>
            {choices.length === 0 ? (
              <p className="text-xs text-ink-3">The data model has no fields yet. The text will have none.</p>
            ) : (
              <div className="grid max-h-40 grid-cols-2 gap-x-3 gap-y-1 overflow-auto rounded-md border border-line p-2">
                {choices.map((f) => (
                  <label key={f.path} className="flex min-w-0 items-center gap-2 text-[12px]">
                    <input type="checkbox" checked={ticked.includes(f.path)} onChange={(e) => setTicked((t) => (e.target.checked ? [...t, f.path] : t.filter((p) => p !== f.path)))} />
                    <span className="truncate font-mono" title={f.path}>
                      {f.path}
                    </span>
                  </label>
                ))}
              </div>
            )}
            <p className="text-xs text-ink-3">Tick only fields that are always filled. Fields inside lists need a table, so they aren&apos;t offered.</p>
            {(chosen.length > MAX_FIELDS || fieldError('fields')) && (
              <p role="alert" className="text-xs text-err">
                {fieldError('fields') ?? `Tick at most ${MAX_FIELDS} fields.`}
              </p>
            )}
          </fieldset>
          <div className="grid grid-cols-2 gap-2.5">
            <Field label="AI connection" htmlFor={`${id}-connection`} error={fieldError('connection')}>
              <Select id={`${id}-connection`} disabled={running} value={connection} onChange={(e) => setTarget({ ...only(options.find((o) => o.key === e.target.value)), connection: e.target.value })}>
                <option value="">Choose a connection…</option>
                {options.map((o) => (
                  <option key={o.key} value={o.key}>
                    {o.name} ({aiProviderName(o.provider)}
                    {isCloudProvider(o.provider) ? ', cloud' : ''})
                  </option>
                ))}
              </Select>
            </Field>
            <Field label="Model" htmlFor={`${id}-model`} error={fieldError('model')}>
              <Select id={`${id}-model`} disabled={running || !option} value={model} onChange={(e) => setTarget({ connection, model: e.target.value })}>
                <option value="">Choose a model…</option>
                {option?.models.map((m) => (
                  <option key={m.name} value={m.name}>
                    {m.label ? `${m.label} (${m.name})` : m.name}
                  </option>
                ))}
              </Select>
            </Field>
          </div>
          <p className={cn('text-xs', option && isCloudProvider(option.provider) ? 'text-warn' : 'text-ink-3')}>
            Sent{option && isCloudProvider(option.provider) ? ` to ${aiProviderName(option.provider)}, outside the bank` : ' to the model'}: your description and choices, and the names and types of the ticked
            fields. Never the sample data or the rest of the template.
          </p>
          {running && (
            <p role="status" className="text-[12.5px] text-ink-2">
              The model is writing. This can take up to a minute and a half.
            </p>
          )}
          {state.kind === 'form' && state.error && (
            <p role="alert" className="text-[12.5px] text-err">
              {state.error}
            </p>
          )}
        </div>
      )}
    </Dialog>
  )
}

function Choice({ id, label, value, onChange, disabled, options }: { id: string; label: string; value: string; onChange: (v: string) => void; disabled: boolean; options: [string, string][] }) {
  return (
    <Field label={label} htmlFor={id}>
      <Select id={id} value={value} disabled={disabled} onChange={(e) => onChange(e.target.value)}>
        {options.map(([key, text]) => (
          <option key={key} value={key}>
            {text}
          </option>
        ))}
      </Select>
    </Field>
  )
}

/** The email's subject or preview text: used only when the author ticks it. */
function LineReview({ label, line, replaces, onChange, fields, description }: { label: string; line: Line; replaces?: string; onChange: (line: Line) => void; fields: string[]; description: string }) {
  const id = useId()
  const problem = !line.use ? undefined : line.text.trim() === '' ? 'Write it, or untick it.' : line.text.length > MAX_EMAIL_LINE_CHARS ? `At most ${MAX_EMAIL_LINE_CHARS} characters.` : undefined
  return (
    <div className="flex flex-col gap-1">
      <label className="flex items-center gap-2 text-[12.5px] font-medium text-ink-2">
        <input type="checkbox" checked={line.use} onChange={(e) => onChange({ ...line, use: e.target.checked })} />
        Use this {label.toLowerCase()}
      </label>
      <Input id={id} aria-label={label} value={line.text} onChange={(e) => onChange({ ...line, text: e.target.value })} />
      {line.use && <Marks segments={markText(line.text, fields, description)} />}
      {problem && (
        <p role="alert" className="text-xs text-err">
          {problem}
        </p>
      )}
      {replaces && <p className="text-xs text-ink-3">Now: {replaces}</p>}
    </div>
  )
}

/** The text again with its fields and problems marked, and each problem in words (colour alone isn't enough). */
function Marks({ segments }: { segments: Segment[] }) {
  if (segments.every((s) => s.tone === 'plain')) return null
  const problems = segments.filter((s) => s.tone === 'block' || s.tone === 'check')
  return (
    <div className="flex flex-col gap-1 rounded-md bg-surface-2 px-2.5 py-1.5">
      <p aria-hidden="true" className="text-[12.5px] whitespace-pre-wrap text-ink-2">
        {segments.map((s, i) => (
          <span key={i} className={cn(s.tone === 'field' && 'text-cyan', s.tone === 'block' && 'rounded bg-err-soft px-0.5 text-err', s.tone === 'check' && 'rounded bg-warn-soft px-0.5 text-warn')}>
            {s.text}
          </span>
        ))}
      </p>
      {problems.length > 0 && (
        <ul className="flex flex-col gap-0.5">
          {problems.map((s, i) => (
            <li key={i} className={cn('text-xs', s.tone === 'block' ? 'text-err' : 'text-warn')}>
              <strong>{s.text.trim()}</strong>: {s.message}
            </li>
          ))}
        </ul>
      )}
    </div>
  )
}
