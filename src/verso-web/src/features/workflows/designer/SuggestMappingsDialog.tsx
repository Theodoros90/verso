import { ArrowRight, Sparkles } from 'lucide-react'
import { useEffect, useId, useRef, useState } from 'react'

import { Button } from '@/components/ui/button'
import { Dialog } from '@/components/ui/dialog'
import { Field, Input, Textarea } from '@/components/ui/form'
import { inferSchema, scalarPaths, schemaFields } from '@/features/templates/model/schema'
import { ApiError } from '@/lib/api/client'
import type { MappingSuggestionDto, MappingSuggestionRowDto } from '@/lib/api/generated'
import { mappingSuggestionsApi } from '@/lib/api/mappingSuggestions'

import { ApiConnectionSelect } from './ApiConnectionSelect'

export const SUGGEST_POLL_MS = 1000
/** The Worker gives the model 90 seconds; poll a little longer than that. */
export const SUGGEST_POLL_LIMIT = 110
const STORAGE_KEY = 'verso.suggestMappings'
const PATH = /^[A-Za-z_][A-Za-z0-9_]*(\.[A-Za-z_][A-Za-z0-9_]*)*$/

/**
 * The source field names typed or pasted by the author: one path per line, or a JSON sample record, of which only the field paths are kept.
 * Values are never sent (ADR 0031). Repeats and blank lines are dropped.
 */
export function parseSourceFields(text: string): { fields: string[]; invalid: string[] } {
  const trimmed = text.trim()
  if (trimmed.startsWith('{')) {
    try {
      const sample: unknown = JSON.parse(trimmed)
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
  | { kind: 'done'; result: MappingSuggestionDto; picked: boolean[] }

/**
 * Suggest mappings (ADR 0031): the model on the bank's server proposes which source field fills which template field of this Map fields step. Only field
 * names go to it. The author ticks the suggestions to keep and adds them as rows; nothing is changed until they do, and saving the workflow is still theirs.
 */
export function SuggestMappingsDialog({
  open,
  onOpenChange,
  sourceFields,
  targetFields,
  transformLabels,
  onAccept,
  pollMs = SUGGEST_POLL_MS,
}: {
  open: boolean
  onOpenChange: (open: boolean) => void
  /** What the designer knows the data holds at this step (a starting point the author can edit). */
  sourceFields: string[]
  /** The template fields no row fills yet. */
  targetFields: string[]
  transformLabels: Record<string, string>
  onAccept: (rows: MappingSuggestionRowDto[]) => void
  /** Tests shorten the wait between polls. */
  pollMs?: number
}) {
  const [connection, setConnection] = useState(() => remembered().connection)
  const [model, setModel] = useState(() => remembered().model)
  const [sources, setSources] = useState(sourceFields.join('\n'))
  const [state, setState] = useState<State>({ kind: 'form' })
  const alive = useRef(true)
  const ids = { model: useId(), connection: useId(), sources: useId() }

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

  const parsed = parseSourceFields(sources)
  const canAsk = connection !== '' && model.trim() !== '' && parsed.fields.length > 0 && parsed.invalid.length === 0 && targetFields.length > 0

  const ask = async () => {
    localStorage.setItem(STORAGE_KEY, JSON.stringify({ connection, model: model.trim() }))
    setState({ kind: 'running' })
    try {
      let result = await mappingSuggestionsApi.request({ connection, model: model.trim(), sourceFields: parsed.fields, targetFields })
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
        setState({ kind: 'done', result, picked: result.suggestions.map(() => true) })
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
  const picked = state.kind === 'done' ? state.result.suggestions.filter((_, i) => state.picked[i]) : []

  const footer =
    state.kind === 'done' ? (
      <>
        <Button onClick={() => setState({ kind: 'form' })}>Back</Button>
        <Button
          variant="primary"
          disabled={picked.length === 0}
          onClick={() => {
            onAccept(picked)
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
      description="The model on your bank's server proposes which source field fills each template field. Only field names are sent, never values. You choose what to add."
      footer={footer}
      className="max-w-xl"
    >
      {state.kind === 'done' ? (
        <div className="flex flex-col gap-3">
          {state.result.suggestions.length === 0 ? (
            <p className="text-[13px] text-ink-2">The model found no clear match for these template fields. Map them yourself.</p>
          ) : (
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
              Verso set aside {state.result.dropped} {state.result.dropped === 1 ? 'suggestion' : 'suggestions'} that named an unknown field or a template field twice.
            </p>
          )}
          <p className="text-xs text-ink-3">Check each one: the model judges by names only. Rows are added to the step; nothing is saved until you save the workflow.</p>
        </div>
      ) : (
        <div className="flex flex-col gap-3.5">
          <Field label="Model server connection" htmlFor={ids.connection} error={fieldError('connection')} hint="An API connection to the model server's OpenAI-compatible address.">
            <ApiConnectionSelect id={ids.connection} value={connection} onChange={setConnection} disabled={state.kind === 'running'} />
          </Field>
          <Field label="Model" htmlFor={ids.model} error={fieldError('model')}>
            <Input id={ids.model} value={model} maxLength={100} placeholder="qwen2.5:7b-instruct" disabled={state.kind === 'running'} onChange={(e) => setModel(e.target.value)} />
          </Field>
          <Field
            label="Source fields"
            htmlFor={ids.sources}
            error={fieldError('sourceFields') ?? (parsed.invalid.length > 0 ? `Not a field path: ${parsed.invalid.slice(0, 3).join(', ')}` : undefined)}
            hint={`One per line, or paste a JSON sample record: only its field names are kept. ${parsed.fields.length} ${parsed.fields.length === 1 ? 'field' : 'fields'} will be sent.`}
          >
            <Textarea id={ids.sources} rows={6} className="font-mono text-[12px]" value={sources} disabled={state.kind === 'running'} onChange={(e) => setSources(e.target.value)} />
          </Field>
          <div className="flex flex-col gap-1.5">
            <span className="text-[12.5px] font-medium text-ink-2">Template fields to fill ({targetFields.length})</span>
            <div className="flex flex-wrap gap-1.5">
              {targetFields.map((t) => (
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
