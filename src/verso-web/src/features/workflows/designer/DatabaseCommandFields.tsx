import type { ComponentProps } from 'react'
import { useEffect, useState } from 'react'

import { Button } from '@/components/ui/button'
import { Input, Select } from '@/components/ui/form'
import { databaseCommandsApi } from '@/lib/api/databaseCommands'
import type { DatabaseCommandDto } from '@/lib/api/generated'

/** The shared database commands (ADR 0052): null while loading; empty with `failed` when they can't be read. */
function useDatabaseCommands() {
  const [commands, setCommands] = useState<DatabaseCommandDto[] | null>(null)
  const [failed, setFailed] = useState(false)
  useEffect(() => {
    const controller = new AbortController()
    databaseCommandsApi
      .list(controller.signal)
      .then((items) => setCommands(Array.isArray(items) ? items : []))
      .catch(() => {
        if (controller.signal.aborted) return
        setFailed(true)
        setCommands([])
      })
    return () => controller.abort()
  }, [])
  return { commands, failed }
}

/**
 * The command of a Run command step: a dropdown of the active commands. A saved key that is missing or deactivated stays selected and is marked, so a
 * workflow doesn't silently change.
 */
export function DatabaseCommandSelect({
  value,
  onChange,
  ...rest
}: Omit<ComponentProps<typeof Select>, 'value' | 'onChange'> & { value: string; onChange: (v: string) => void }) {
  const { commands, failed } = useDatabaseCommands()
  const chosen = commands?.find((c) => c.key === value)
  const choices = (commands ?? []).filter((c) => c.isActive || c.key === value)
  return (
    <div className="flex flex-col gap-1">
      <Select {...rest} value={value} onChange={(e) => onChange(e.target.value)}>
        {!value && <option value="">{commands === null ? 'Loading…' : choices.length > 0 || failed ? 'Choose a command…' : 'No commands yet. An administrator can add one in Configuration, Database commands.'}</option>}
        {value && !chosen && <option value={value}>{commands === null || failed ? value : `Unknown command (${value})`}</option>}
        {choices.map((c) => (
          <option key={c.key} value={c.key}>
            {c.name}
            {c.isActive ? '' : ', deactivated'}
          </option>
        ))}
      </Select>
      {failed && (
        <p role="alert" className="text-xs text-err">
          The commands could not be loaded.
        </p>
      )}
      {chosen && (
        <p className="text-xs text-ink-3">
          {chosen.description && <span className="block">{chosen.description}</span>}
          <span className="line-clamp-3 font-mono break-words" title={chosen.text}>
            {chosen.text}
          </span>
        </p>
      )}
    </div>
  )
}

/** Reads the setting's `name = data.path` lines. */
function parse(text: string): { name: string; path: string }[] {
  return text
    .split('\n')
    .map((line) => line.trim())
    .filter(Boolean)
    .map((line) => {
      const at = line.indexOf('=')
      return at < 0 ? { name: line, path: '' } : { name: line.slice(0, at).trim(), path: line.slice(at + 1).trim() }
    })
}

const write = (items: { name: string; path: string }[]) =>
  items
    .filter((i) => i.path)
    .map((i) => `${i.name} = ${i.path}`)
    .join('\n')

/**
 * Where each value the chosen command needs comes from: one field per parameter, saved as `name = data.path` lines. Lines the command doesn't need (left
 * from another command, or a parameter it no longer has) are listed with a button to remove them.
 */
export function DatabaseCommandParameters({
  id,
  command,
  value,
  onChange,
  listId,
  disabled,
  invalid,
}: {
  id?: string
  command: string
  value: string
  onChange: (v: string) => void
  listId: string
  disabled: boolean
  invalid: boolean
}) {
  const { commands } = useDatabaseCommands()
  const chosen = commands?.find((c) => c.key === command)
  const given = parse(value)

  if (!command) return <p className="text-xs text-ink-3">Choose a command first.</p>
  if (commands === null) return <p className="text-xs text-ink-3">Loading…</p>
  if (!chosen) return value ? <pre className="overflow-auto font-mono text-[12px] text-ink-3">{value}</pre> : null

  const extra = given.filter((g) => !chosen.parameters.includes(g.name))
  const set = (name: string, path: string) => onChange(write(given.some((g) => g.name === name) ? given.map((g) => (g.name === name ? { name, path } : g)) : [...given, { name, path }]))
  return (
    <div id={id} className="flex flex-col gap-1.5">
      {chosen.parameters.length === 0 && <p className="text-xs text-ink-3">This command needs no values.</p>}
      {chosen.parameters.map((name) => {
        const path = given.find((g) => g.name === name)?.path ?? ''
        return (
          <label key={name} className="grid grid-cols-[minmax(0,2fr)_minmax(0,3fr)] items-center gap-2">
            <span className="truncate font-mono text-[12px] text-ink-2" title={name}>
              {name}
            </span>
            <Input
              value={path}
              list={listId}
              disabled={disabled}
              aria-invalid={invalid && !path}
              placeholder="customer.id"
              spellCheck={false}
              className="font-mono text-[12.5px]"
              onChange={(e) => set(name, e.target.value.trim())}
            />
          </label>
        )
      })}
      {extra.length > 0 && (
        <div className="flex items-center gap-2 text-xs text-err">
          <span className="min-w-0 flex-1">Not used by this command: {extra.map((e) => e.name).join(', ')}</span>
          <Button size="sm" disabled={disabled} onClick={() => onChange(write(given.filter((g) => !extra.includes(g))))}>
            Remove
          </Button>
        </div>
      )}
    </div>
  )
}
