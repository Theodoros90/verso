import { ArrowRight, Sparkles } from 'lucide-react'
import { useEffect, useId, useRef, useState } from 'react'

import { Button } from '@/components/ui/button'
import { Dialog } from '@/components/ui/dialog'
import { Field, Select, Textarea } from '@/components/ui/form'
import { inferSchema, rowFields, scalarPaths, schemaFields } from '@/features/templates/model/schema'
import { ApiError } from '@/lib/api/client'
import type { MappingSuggestionDto, MappingSuggestionRowDto } from '@/lib/api/generated'
import { mappingSuggestionsApi } from '@/lib/api/mappingSuggestions'

import { otherColumns, parseTargetNames, unfilledNames, type TargetKind } from '../model/mappingTargets'
import { AiConnectionSelect, AiModelSelect } from './AiConnectionSelect'

export const SUGGEST_POLL_MS = 1000
/** The Worker gives the model 90 seconds; poll a little longer than that. */
export const SUGGEST_POLL_LIMIT = 110
const STORAGE_KEY = 'verso.suggestMappings'
const PATH = /^[A-Za-z_][A-Za-z0-9_]*(\.[A-Za-z_][A-Za-z0-9_]*)*$/

/**
 * The source field names typed or pasted by the author: one path per line, or a JSON sample record, of which only the field paths are kept.
 * Values are never sent (ADR 0031). Repeats and blank lines are dropped. With `list`, the fields wanted are those of that list's items (ADR 0092): the
 * sample may be the whole record, the list itself or one item.
 */
export function parseSourceFields(text: string, list?: string): { fields: string[]; invalid: string[] } {
  const trimmed = text.trim()
  if (trimmed.startsWith('{') || (list !== undefined && trimmed.startsWith('['))) {
    try {
      const sample: unknown = JSON.parse(trimmed)
      if (list !== undefined) {
        const record = Array.isArray(sample) ? { rows: sample } : sample
        const items = rowFields(schemaFields(inferSchema(record)), Array.isArray(sample) ? 'rows' : list)
        if (items.length > 0 || Array.isArray(sample)) return { fields: [...new Set(items.map((f) => f.path))], invalid: [] }
      }
      if (sample && typeof sample === 'object' && !Array.isArray(sample)) {
        return { fields: [...new Set(scalarPaths(schemaFields(inferSchema(sample))).map((f) => f.path))], invalid: [] }
      }
    } catch {
      // not JSON after all: read it as lines
    }
  }
  const lines = [...new Set(trimmed.split(/\r?\n/).map((l) => l.trim()).filter(Boolean))]
  return { fields: lines.filter((l) => PATH.test(l)), invalid: lines.filter((l) => !PATH.test(l)) }
}

function remembered(): { connection: string; model: string } {
  try {
    const v = JSON.parse(localStorage.getItem(STORAGE_KEY) ?? '{}') as { connection?: unknown; model?: unknown }
    return { connection: typeof v.connection === 'string' ? v.connection : '', model: typeof v.model === 'string' ? v.model : '' }
  } catch {
    return { connection: '', model: '' }
  }
}

type State =
  | { kind: 'form'; error?: string; fieldErrors?: Record<string, string[]> }
  | { kind: 'running' }
  | { kind: 'done'; result: MappingSuggestionDto; picked: boolean[]; names: string[]; sources: string[] }

/** What the names to fill are called, and how the author gives them when the step doesn't know them. */
const NAMES: Record<TargetKind | 'map-fields', { label: string; one: string; hint: string }> = {
  'map-fields': { label: 'Template fields to fill', one: 'template field', hint: '' },
  parameters: { label: 'Parameters to fill', one: 'parameter', hint: "One per line, as the procedure names them. Verso doesn't ask the database." },
  columns: { label: 'Columns to fill', one: 'column', hint: "Paste the header line of the receiver's file, or type one header per line. Don't paste rows of data." },
  'form-fields': { label: 'Form fields to fill', one: 'form field', hint: 'One name per line, as the receiver calls them.' },
}

/** A column the author decided not to write. */
const LEAVE_OUT = '-' // never a data path

/**
 * Suggest mappings (ADR 0031): an AI model proposes which source field fills which template field of this Map fields step. Only field
 * names go to it. The author ticks the suggestions to keep and adds them as rows; nothing is changed until they do, and saving the workflow is still theirs.
 * It also fills parameters, columns and form fields of other steps (`kind`, ADR 0092). Columns are read by position, so there every header needs a decision.
 */
export function SuggestMappingsDialog({
  open,
  onOpenChange,
  sourceFields,
  targetFields,
  transformLabels,
  onAccept,
  kind = 'map-fields',
  changes = false,
  setting = '',
  list,
  pollMs = SUGGEST_POLL_MS,
}: {
  open: boolean
  onOpenChange: (open: boolean) => void
  /** What the designer knows the data holds at this step (a starting point the author can edit). */
  sourceFields: string[]
  /** The names nothing fills yet, such as the template fields without a row. Undefined: the author types or pastes them. */
  targetFields?: string[]
  transformLabels: Record<string, string>
  /** The accepted pairs, and all the names the author gave, in their order. */
  onAccept: (rows: MappingSuggestionRowDto[], names: string[]) => void
  kind?: TargetKind | 'map-fields'
  /** The step writes or sends: suggestions start unticked. */
  changes?: boolean
  /** The setting's text now: names it already gives a source are not asked for again. */
  setting?: string
  /** For columns: the list whose items have the source fields. */
  list?: string
  /** Tests shorten the wait between polls. */
  pollMs?: number
}) {
  const [connection, setConnection] = useState(() => remembered().connection)
  const [model, setModel] = useState(() => remembered().model)
  const [sources, setSources] = useState(sourceFields.join('\n'))
  const [typed, setTyped] = useState('')
  const [choices, setChoices] = useState<Record<string, string>>({})
  const [state, setState] = useState<State>({ kind: 'form' })
  const alive = useRef(true)
  const ids = { model: useId(), connection: useId(), sources: useId(), names: useId() }

  useEffect(() => {
    alive.current = true
    return () => {
      alive.current = false
    }
  }, [])

  // A fresh start each time the dialog opens, with what the designer knows now.
  useEffect(() => {
    if (open) {
      setSources(sourceFields.join('\n'))
      setState({ kind: 'form' })
    }
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [open])

  const words = NAMES[kind]
  const parsed = parseSourceFields(sources, list)
  const typedNames = targetFields === undefined && kind !== 'map-fields' ? parseTargetNames(typed, kind) : undefined
  const names = typedNames?.names ?? targetFields ?? []
  const targets = typedNames && kind !== 'map-fields' ? unfilledNames(setting, names, kind) : names
  const canAsk =
    connection !== '' && model.trim() !== '' && parsed.fields.length > 0 && parsed.invalid.length === 0 && targets.length > 0 && typedNames?.problem === undefined
  const others = kind === 'columns' ? otherColumns(setting, names) : []

  const ask = async () => {
    localStorage.setItem(STORAGE_KEY, JSON.stringify({ connection, model: model.trim() }))
    setState({ kind: 'running' })
    try {
      let result = await mappingSuggestionsApi.request({ connection, model: model.trim(), sourceFields: parsed.fields, targetFields: targets, target: kind })
      for (let i = 0; i < SUGGEST_POLL_LIMIT && (result.status === 'Queued' || result.status === 'Running'); i++) {
        await new Promise((resolve) => setTimeout(resolve, pollMs))
        if (!alive.current) return
        result = await mappingSuggestionsApi.get(result.id)
      }
      if (!alive.current) return
      if (result.status === 'Queued' || result.status === 'Running') {
        setState({ kind: 'form', error: 'The Worker has not answered yet. Is the Worker running?' })
      } else if (result.status === 'Failed') {
        setState({ kind: 'form', error: result.message ?? 'Suggestions could not be made.' })
      } else {
        setChoices(kind === 'columns' && !changes ? Object.fromEntries(result.suggestions.map((s) => [s.to, s.from])) : {})
        setState({ kind: 'done', result, picked: result.suggestions.map(() => !changes), names: targets, sources: parsed.fields })
      }
    } catch (e) {
      if (!alive.current) return
      setState({
        kind: 'form',
        error: e instanceof ApiError ? e.message : 'Suggestions could not be requested.',
        fieldErrors: e instanceof ApiError ? e.problem.errors : undefined,
      })
    }
  }

  const fieldError = (name: string) => (state.kind === 'form' ? state.fieldErrors?.[name]?.join(' ') : undefined)
  const picked =
    state.kind !== 'done'
      ? []
      : kind === 'columns'
        ? state.names.filter((n) => choices[n] && choices[n] !== LEAVE_OUT).map((n) => ({ from: choices[n]!, to: n, transform: 'as-is' }))
        : state.result.suggestions.filter((_, i) => state.picked[i])
  const undecided = state.kind === 'done' && kind === 'columns' ? state.names.filter((n) => !choices[n]).length : 0

  const footer =
    state.kind === 'done' ? (
      <>
        <Button onClick={() => setState({ kind: 'form' })}>Back</Button>
        <Button
          variant="primary"
          disabled={picked.length === 0 || undecided > 0}
          onClick={() => {
            onAccept(picked, names)
            onOpenChange(false)
          }}
        >
          Add {picked.length} {picked.length === 1 ? 'mapping' : 'mappings'}
        </Button>
      </>
    ) : (
      <>
        <Button onClick={() => onOpenChange(false)}>Cancel</Button>
        <Button variant="primary" disabled={!canAsk || state.kind === 'running'} onClick={() => void ask()}>
          <Sparkles aria-hidden="true" /> {state.kind === 'running' ? 'Asking the model…' : 'Suggest'}
        </Button>
      </>
    )

  return (
    <Dialog
      open={open}
      onOpenChange={onOpenChange}
      title="Suggest mappings"
      description={`An AI model proposes which source field fills each ${words.one}. Only field names are sent, never values. You choose what to add.`}
      footer={footer}
      className="max-w-xl"
    >
      {state.kind === 'done' ? (
        <div className="flex flex-col gap-3">
          {changes && (
            <p className="rounded-md bg-warn-soft px-2.5 py-1.5 text-[12.5px] text-warn">
              This step writes or sends data. A test run only simulates it, so it won&apos;t show a wrong pair: check each one before you tick it.
            </p>
          )}
          {state.result.suggestions.length === 0 && (
            <p className="text-[13px] text-ink-2">The model found no clear match for these {words.one}s. {kind === 'columns' ? 'Choose the fields yourself.' : 'Map them yourself.'}</p>
          )}
          {kind === 'columns' ? (
            <ColumnChoices
              names={state.names}
              sources={state.sources}
              suggestions={state.result.suggestions}
              choices={choices}
              onChoose={(name, value) => setChoices((c) => ({ ...c, [name]: value }))}
            />
          ) : state.result.suggestions.length === 0 ? null : (
            <ul aria-label="Suggested mappings" className="flex flex-col gap-1.5">
              {state.result.suggestions.map((s, i) => (
                <li key={`${s.from}->${s.to}`}>
                  <label className="flex items-center gap-2 rounded-md border border-line px-2.5 py-1.5 text-[12.5px]">
                    <input
                      type="checkbox"
                      checked={state.picked[i]}
                      onChange={(e) => setState({ ...state, picked: state.picked.map((p, j) => (j === i ? e.target.checked : p)) })}
                    />
                    <span className="font-mono">{s.from}</span>
                    <ArrowRight className="size-3.5 text-ink-3" aria-label="to" />
                    <span className="font-mono">{s.to}</span>
                    {s.transform !== 'as-is' && <span className="ml-auto text-ink-3">{transformLabels[s.transform] ?? s.transform}</span>}
                  </label>
                </li>
              ))}
            </ul>
          )}
          {(state.result.dropped ?? 0) > 0 && (
            <p className="text-xs text-ink-3">
              Verso set aside {state.result.dropped} {state.result.dropped === 1 ? 'suggestion' : 'suggestions'} that named an unknown field or a {words.one} twice.
            </p>
          )}
          <p className="text-xs text-ink-3">Check each one: the model judges by names only. {kind === 'map-fields' ? 'Rows' : 'Lines'} are added to the step; nothing is saved until you save the workflow.</p>
          {undecided > 0 && (
            <p role="status" className="text-xs text-warn">
              {undecided} {undecided === 1 ? 'column needs' : 'columns need'} a field, or to be left out: columns are written by position.
            </p>
          )}
          {others.length > 0 && <p className="text-xs text-ink-3">Already in the setting, kept after these columns: {others.join(', ')}.</p>}
        </div>
      ) : (
        <div className="flex flex-col gap-3.5">
          <Field label="AI connection" htmlFor={ids.connection} error={fieldError('connection')}>
            <AiConnectionSelect id={ids.connection} forMappings value={connection} onChange={setConnection} disabled={state.kind === 'running'} />
          </Field>
          <Field label="Model" htmlFor={ids.model} error={fieldError('model')}>
            <AiModelSelect id={ids.model} connection={connection} value={model} disabled={state.kind === 'running'} onChange={setModel} />
          </Field>
          <Field
            label={list ? `Fields of each item in ${list}` : 'Source fields'}
            htmlFor={ids.sources}
            error={fieldError('sourceFields') ?? (parsed.invalid.length > 0 ? `Not a field path: ${parsed.invalid.slice(0, 3).join(', ')}` : undefined)}
            hint={`One per line, or paste a JSON sample record: only its field names are kept. ${parsed.fields.length} ${parsed.fields.length === 1 ? 'field' : 'fields'} will be sent.`}
          >
            <Textarea id={ids.sources} rows={6} className="font-mono text-[12px]" value={sources} disabled={state.kind === 'running'} onChange={(e) => setSources(e.target.value)} />
          </Field>
          {typedNames && (
            <Field label={words.label} htmlFor={ids.names} error={fieldError('targetFields') ?? typedNames.problem} hint={words.hint}>
              <Textarea id={ids.names} rows={4} className="font-mono text-[12px]" value={typed} disabled={state.kind === 'running'} onChange={(e) => setTyped(e.target.value)} />
            </Field>
          )}
          {typedNames?.firstLineOnly && <p className="text-xs text-ink-3">Only the first line is used. The other lines are not sent.</p>}
          {typedNames && names.length > 0 && targets.length === 0 && <p className="text-xs text-ink-3">All of these already have a source in the setting.</p>}
          <div className="flex flex-col gap-1.5">
            <span className="text-[12.5px] font-medium text-ink-2">
              {typedNames ? 'Names that will be sent' : words.label} ({targets.length})
            </span>
            <div className="flex flex-wrap gap-1.5">
              {targets.map((t) => (
                <span key={t} className="rounded-full border border-line px-2 py-0.5 font-mono text-[11.5px] text-ink-2">
                  {t}
                </span>
              ))}
            </div>
          </div>
          {state.kind === 'running' && <p role="status" className="text-[12.5px] text-ink-2">Asking the model. This can take up to a minute and a half.</p>}
          {state.kind === 'form' && state.error && <p role="alert" className="text-[12.5px] text-err">{state.error}</p>}
        </div>
      )}
    </Dialog>
  )
}

/** Every pasted header in its order, each with the suggested field to tick, a field to pick, or left out on purpose. */
function ColumnChoices({
  names,
  sources,
  suggestions,
  choices,
  onChoose,
}: {
  names: string[]
  sources: string[]
  suggestions: MappingSuggestionRowDto[]
  choices: Record<string, string>
  onChoose: (name: string, value: string) => void
}) {
  return (
    <ol aria-label="Columns" className="flex flex-col gap-1.5">
      {names.map((name) => {
        const suggested = suggestions.find((s) => s.to === name)?.from
        const value = choices[name] ?? ''
        return (
          <li key={name} className="grid grid-cols-2 items-center gap-2 rounded-md border border-line px-2.5 py-1.5 text-[12.5px]">
            <span className="min-w-0 break-words">{name}</span>
            <div className="flex min-w-0 flex-col gap-1">
              {suggested && (
                <label className="flex items-center gap-2">
                  <input type="checkbox" aria-label={`${name}: use ${suggested}`} checked={value === suggested} onChange={(e) => onChoose(name, e.target.checked ? suggested : '')} />
                  <span className="truncate font-mono">{suggested}</span>
                </label>
              )}
              {(!suggested || value !== suggested) && (
                <Select aria-label={`Field for ${name}`} value={value} onChange={(e) => onChoose(name, e.target.value)}>
                  <option value="">{suggested ? 'Or choose another field…' : 'Choose a field…'}</option>
                  <option value={LEAVE_OUT}>Leave out (later columns move left)</option>
                  {sources.map((s) => (
                    <option key={s} value={s}>
                      {s}
                    </option>
                  ))}
                </Select>
              )}
            </div>
          </li>
        )
      })}
    </ol>
  )
}
