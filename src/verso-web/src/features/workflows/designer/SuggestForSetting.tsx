import { Sparkles } from 'lucide-react'
import { useEffect, useRef, useState } from 'react'

import { Button } from '@/components/ui/button'
import { ApiError } from '@/lib/api/client'
import { databaseCommandsApi } from '@/lib/api/databaseCommands'
import { mappingSuggestionsApi } from '@/lib/api/mappingSuggestions'

import { applyPairs, unfilledNames, type SuggestTarget } from '../model/mappingTargets'
import { SuggestMappingsDialog } from './SuggestMappingsDialog'

const str = (v: unknown) => (typeof v === 'string' ? v : '')

/** The names the step itself knows: the parameters of its SQL (read by the server's own check) or of its shared command. */
async function knownNames(target: SuggestTarget, config: Record<string, unknown>): Promise<string[]> {
  if (target.names === 'sql') return (await mappingSuggestionsApi.sqlNames({ sql: str(config.sql), writes: target.changes })).names
  const command = (await databaseCommandsApi.list()).find((c) => c.key === str(config.command))
  if (!command) throw new Error('The chosen command was not found.')
  return command.parameters
}

/** The Suggest mappings button under a parameters, columns or form fields setting (ADR 0092), and its dialog. */
export function SuggestForSetting({
  target,
  config,
  sourceFields,
  onChange,
}: {
  target: SuggestTarget
  config: Record<string, unknown>
  /** The fields known at this step; for columns, the fields of the list's items. */
  sourceFields: string[]
  /** The setting's new text. */
  onChange: (text: string) => void
}) {
  const [names, setNames] = useState<string[] | 'typed' | null>(null)
  const [message, setMessage] = useState<{ text: string; error: boolean } | null>(null)
  const [loading, setLoading] = useState(false)
  const alive = useRef(true)
  useEffect(() => {
    alive.current = true
    return () => {
      alive.current = false
    }
  }, [])
  const setting = str(config[target.setting])

  const open = async () => {
    setMessage(null)
    if (target.names === 'typed') return setNames('typed')
    setLoading(true)
    try {
      const all = await knownNames(target, config)
      if (!alive.current) return
      const open = unfilledNames(setting, all, target.kind)
      if (all.length === 0) setMessage({ text: 'There are no parameters to fill.', error: false })
      else if (open.length === 0) setMessage({ text: 'Every parameter already has a source.', error: false })
      else setNames(open)
    } catch (e) {
      if (!alive.current) return
      const problem = e instanceof ApiError ? (e.problem.errors?.sql?.[0] ?? e.message) : e instanceof Error ? e.message : ''
      setMessage({ text: problem || 'The parameters could not be read.', error: true })
    } finally {
      if (alive.current) setLoading(false)
    }
  }

  return (
    <div className="-mt-1 flex flex-col items-start gap-1">
      <Button size="sm" variant="ghost" className="text-magenta" disabled={loading || target.blocked !== undefined} title={target.blocked} onClick={() => void open()}>
        <Sparkles className="size-3.5" aria-hidden="true" /> Suggest mappings
      </Button>
      {target.blocked && <p className="text-xs text-ink-3">{target.blocked}</p>}
      {message && (
        <p role={message.error ? 'alert' : 'status'} className={message.error ? 'text-xs text-err' : 'text-xs text-ink-3'}>
          {message.text}
        </p>
      )}
      {names !== null && (
        <SuggestMappingsDialog
          open
          onOpenChange={(o) => !o && setNames(null)}
          kind={target.kind}
          changes={target.changes}
          setting={setting}
          list={target.kind === 'columns' ? str(config.list).trim() : undefined}
          sourceFields={sourceFields}
          targetFields={names === 'typed' ? undefined : names}
          transformLabels={{}}
          onAccept={(pairs, all) => onChange(applyPairs(setting, target.kind, all, pairs))}
        />
      )}
    </div>
  )
}
