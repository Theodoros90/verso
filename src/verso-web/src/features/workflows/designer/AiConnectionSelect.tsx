import type { ComponentProps } from 'react'
import { useEffect, useId, useState } from 'react'

import { Input, Select } from '@/components/ui/form'
import { aiProviderName, isCloudProvider, limitsEmptyValues } from '@/features/connections/AiFields'
import { aiConnectionsApi } from '@/lib/api/aiConnections'
import { apiConnectionsApi } from '@/lib/api/apiConnections'
import type { AiConnectionOptionDto, ApiConnectionOptionDto } from '@/lib/api/generated'

/** At most this many schema properties are taken by Azure OpenAI (AiModelClient.MaxSchemaProperties). */
export const MAX_CLOUD_PROPERTIES = 100
/** At most this many values by a Claude or Bedrock model that isn't marked as accepting large forms (AiModelClient.MaxEmptyValues). */
export const MAX_EMPTY_VALUES = 16

/** The active AI connections and the API connections of the older setup. `null` while loading. */
function useAiOptions() {
  const [ai, setAi] = useState<AiConnectionOptionDto[] | null>(null)
  const [older, setOlder] = useState<ApiConnectionOptionDto[]>([])
  const [failed, setFailed] = useState(false)
  useEffect(() => {
    const controller = new AbortController()
    Promise.all([aiConnectionsApi.listOptions(controller.signal), apiConnectionsApi.listOptions(controller.signal)])
      .then(([connections, apis]) => {
        setOlder(Array.isArray(apis) ? apis : [])
        setAi(Array.isArray(connections) ? connections : [])
      })
      .catch(() => {
        if (controller.signal.aborted) return
        setFailed(true)
        setAi([])
      })
    return () => controller.abort()
  }, [])
  return { ai, older, failed }
}

/** How many schema properties an Extract fields list makes: one per line, plus one per column of a list(…). */
export function countSchemaProperties(fields: string): number {
  return fields.split(/\r?\n/).filter((l) => l.trim() !== '').reduce((sum, line) => {
    const columns = /:\s*list\s*\((.*)\)/i.exec(line)?.[1]
    return sum + 1 + (columns ? columns.split(',').filter((c) => c.trim() !== '').length : 0)
  }, 0)
}

/**
 * The AI connection of an AI step or of Suggest mappings (ADR 0087): AI connections first, then API connections marked "older setup". A saved key that is
 * not in the list stays selected and is marked. Says when text will leave the bank, and warns when the connection doesn't allow this use.
 * `workflowId`: the workflow that will run the step; `forMappings`: Suggest mappings asks, not a step.
 */
export function AiConnectionSelect({ value, onChange, workflowId, forMappings = false, forPrompts = false, forChecks = false, localOnly = false, withPictures = false, fields = '', model = '', ...rest }: Omit<ComponentProps<typeof Select>, 'value' | 'onChange'> & {
  value: string
  onChange: (v: string) => void
  workflowId?: string
  forMappings?: boolean
  /** A Run AI prompt step: the connection must also allow prompts (ADR 0089). */
  forPrompts?: boolean
  /** A Check data with AI step: the connection must also allow data checks (ADR 0091). */
  forChecks?: boolean
  /** A Redact data step: cloud connections are not offered, and one that is already chosen is refused (ADR 0094). */
  localOnly?: boolean
  /** An Extract fields step that also reads handwriting: the connection must allow pictures and the model must read them (ADR 0090). */
  withPictures?: boolean
  /** The field list of an Extract fields or Run AI prompt step, to warn about one the provider won't take. */
  fields?: string
  /** The step's model, whose own limit counts. */
  model?: string
}) {
  const { ai, older, failed } = useAiOptions()
  const noteId = useId()
  const list = ai ?? []
  const selected = list.find((o) => o.key === value)
  const known = selected !== undefined || older.some((o) => o.key === value)
  const cloud = selected !== undefined && isCloudProvider(selected.provider)
  const notAllowed = selected !== undefined && (forMappings ? !selected.allowsMappings : workflowId !== undefined && !selected.allWorkflows && !selected.workflowIds.includes(workflowId))
  const stepOff = selected === undefined ? null : forPrompts && !selected.allowsPrompts ? 'Run AI prompt' : forChecks && !selected.allowsChecks ? 'Check data with AI' : null
  const chosen = selected?.models.find((m) => m.name === model)
  const pictures = !withPictures || !known ? null
    : !selected ? 'An API connection of the older setup can’t send pictures. Choose an AI connection'
    : !selected.allowsPictures ? 'This connection does not allow page pictures. An administrator can allow them in Configuration, Connections'
    : chosen && !chosen.pictures ? 'This model is not marked as reading pictures. Choose another one, or ask an administrator'
    : null
  const limit = !selected ? null
    : selected.provider === 'azure-openai' ? MAX_CLOUD_PROPERTIES
    : limitsEmptyValues(selected.provider) && !chosen?.largeForms ? MAX_EMPTY_VALUES
    : null
  const tooMany = limit !== null && countSchemaProperties(fields) > limit
  return (
    <div className="flex flex-col gap-1">
      <Select {...rest} aria-describedby={failed || cloud || notAllowed || stepOff || pictures ? noteId : undefined} value={value} onChange={(e) => onChange(e.target.value)}>
        <option value="">{ai === null ? 'Loading…' : 'Choose a connection…'}</option>
        {value && !known && <option value={value}>{ai === null ? value : `Unknown connection (${value})`}</option>}
        {list.filter((o) => !localOnly || o.key === value || !isCloudProvider(o.provider)).map((o) => (
          <option key={o.key} value={o.key}>
            {o.name} ({aiProviderName(o.provider)}{isCloudProvider(o.provider) ? ', cloud' : ''})
          </option>
        ))}
        {older.map((o) => (
          <option key={o.key} value={o.key}>
            {o.name} ({o.host}), older setup
          </option>
        ))}
      </Select>
      <div id={noteId} className="flex flex-col gap-1 empty:hidden">
        {failed && <p role="alert" className="text-xs text-err">The connections could not be loaded.</p>}
        {cloud && localOnly && (
          <p role="alert" className="text-xs text-err">
            Redact data never uses a cloud AI provider, because the text is not masked yet. Choose a model on the bank&rsquo;s own servers; until then runs fail at this step.
          </p>
        )}
        {cloud && !localOnly && (
          <p className="text-xs text-warn">
            {forMappings ? 'The field names go' : withPictures ? 'The text this step reads and pictures of scanned pages go' : forChecks ? 'The data this step checks goes' : 'The text this step reads goes'} to {aiProviderName(selected.provider)}, outside the bank{forMappings ? '' : ', without masking'}.
          </p>
        )}
        {notAllowed && !(cloud && localOnly) && (
          <p role="alert" className="text-xs text-err">
            This connection does not allow {forMappings ? 'Suggest mappings' : 'this workflow'}. An administrator can allow it in Configuration, Connections; until then {forMappings ? 'requests fail' : 'runs fail at this step'}.
          </p>
        )}
        {stepOff && !notAllowed && (
          <p role="alert" className="text-xs text-err">
            This connection does not allow {stepOff}. An administrator can allow it in Configuration, Connections; until then runs fail at this step.
          </p>
        )}
        {pictures && !notAllowed && <p role="alert" className="text-xs text-err">{pictures}; until then runs fail at this step.</p>}
        {tooMany && (
          <p role="alert" className="text-xs text-err">
            This step asks for more than {limit} fields and columns together, more than {limit === MAX_EMPTY_VALUES ? 'this model' : 'the provider'} takes. Ask for fewer{limit === MAX_EMPTY_VALUES ? ', or choose a model that accepts large forms' : ''}.
          </p>
        )}
      </div>
      {ai !== null && list.length === 0 && older.length === 0 && !failed && (
        <p className="text-xs text-ink-3">No AI connections yet. An administrator creates one in Configuration, Connections.</p>
      )}
    </div>
  )
}

/** The model: one of the AI connection's approved models, or typed for an API connection of the older setup. */
export function AiModelSelect({ connection, value, onChange, id, disabled, 'aria-label': ariaLabel, 'aria-invalid': invalid }: {
  connection: string
  value: string
  onChange: (v: string) => void
  id?: string
  disabled?: boolean
  'aria-label'?: string
  'aria-invalid'?: boolean
}) {
  const { ai } = useAiOptions()
  const common = { id, disabled, 'aria-label': ariaLabel, 'aria-invalid': invalid }
  const selected = ai?.find((o) => o.key === connection)
  if (!selected) {
    return <Input {...common} className="font-mono" maxLength={100} value={value} onChange={(e) => onChange(e.target.value)} placeholder="qwen2.5:7b-instruct" autoComplete="off" spellCheck={false} />
  }
  return (
    <Select {...common} value={value} onChange={(e) => onChange(e.target.value)}>
      <option value="">Choose a model…</option>
      {value && !selected.models.some((m) => m.name === value) && <option value={value}>{value} (not approved)</option>}
      {selected.models.map((m) => (
        <option key={m.name} value={m.name}>
          {m.label ? `${m.label} (${m.name})` : m.name}
        </option>
      ))}
    </Select>
  )
}
