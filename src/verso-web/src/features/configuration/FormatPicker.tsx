import { useEffect, useState } from 'react'

import { Select } from '@/components/ui/form'
import { formatSetsApi } from '@/lib/api/formatSets'
import type { FormatSetDto } from '@/lib/api/generated'

/**
 * The format (ADR 0053) a template or workflow writes dates, times, numbers and money in, in the designer's toolbar. Authors choose one, or "Default format"
 * to follow the default; the choice is saved straight away (it belongs to the template or workflow, not to its draft) and applies to the next version
 * published. Others see it as text. Deactivated formats are offered only when they are the current choice.
 */
export function FormatPicker({
  current,
  canEdit,
  save,
}: {
  /** The chosen format's key, or null for the default. */
  current: string | null
  canEdit: boolean
  /** Saves the choice and answers the key now in force. */
  save: (formatKey: string | null) => Promise<string | null>
}) {
  const [key, setKey] = useState(current)
  const [sets, setSets] = useState<FormatSetDto[]>([])
  const [error, setError] = useState<string | null>(null)
  const [busy, setBusy] = useState(false)

  useEffect(() => {
    const controller = new AbortController()
    formatSetsApi
      .list(controller.signal)
      .then(setSets)
      .catch(() => undefined) // the current choice is still shown without the list
    return () => controller.abort()
  }, [])

  const name = (k: string | null) => (k === null ? null : (sets.find((s) => s.key === k)?.name ?? k))
  const defaultName = sets.find((s) => s.isDefault)?.name

  if (!canEdit)
    return (
      <span className="text-[12.5px] text-ink-3" aria-label="Format">
        {name(key) ?? (defaultName ? `Default format (${defaultName})` : 'Default format')}
      </span>
    )

  const options = sets.filter((s) => s.isActive || s.key === key)
  if (key && !options.some((s) => s.key === key)) options.push({ key, name: key, isDefault: false, isActive: false } as FormatSetDto)

  const change = async (value: string) => {
    setBusy(true)
    setError(null)
    try {
      setKey(await save(value || null))
    } catch (e) {
      setError(e instanceof Error ? e.message : 'Could not change the format.')
    } finally {
      setBusy(false)
    }
  }

  return (
    <>
      <Select aria-label="Format" value={key ?? ''} disabled={busy} onChange={(e) => void change(e.target.value)} className="h-7 w-auto max-w-52 py-0 text-[12.5px]">
        <option value="">{defaultName ? `Default format (${defaultName})` : 'Default format'}</option>
        {options.map((s) => (
          <option key={s.key} value={s.key}>
            {s.isActive ? s.name : `${s.name} (inactive)`}
          </option>
        ))}
      </Select>
      {error && (
        <span role="alert" className="text-xs text-err">
          {error}
        </span>
      )}
    </>
  )
}
