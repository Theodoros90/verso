import type { ComponentProps } from 'react'
import { useEffect, useId, useState } from 'react'

import { Select } from '@/components/ui/form'
import { apiConnectionsApi } from '@/lib/api/apiConnections'
import type { ApiConnectionOptionDto } from '@/lib/api/generated'

/**
 * The API connection of a Fetch from API or Deliver via API step: a dropdown of the active API connections (key, name, host and the sending switch only).
 * A saved key that is not in the list (deleted or switched off) stays selected and is marked, so an old workflow doesn't silently change.
 * `allowNone` adds "None (simulated)" for steps that stay simulated without a connection (Deliver via API, ADR 0041); `requiresSending` warns when the
 * chosen connection does not allow workflows to send, and `requiresModifying` (a PUT, PATCH or DELETE, ADR 0081) when it only allows POST. `requiresReading` (ERP connector, ADR 0096)
 * warns when it does not allow reading records on a schedule.
 */
export function ApiConnectionSelect({
  value,
  onChange,
  allowNone = false,
  requiresSending = false,
  requiresModifying = false,
  requiresReading = false,
  ...rest
}: Omit<ComponentProps<typeof Select>, 'value' | 'onChange'> & {
  value: string
  onChange: (v: string) => void
  allowNone?: boolean
  requiresSending?: boolean
  requiresModifying?: boolean
  requiresReading?: boolean
}) {
  const [options, setOptions] = useState<ApiConnectionOptionDto[] | null>(null)
  const errorId = useId()
  const sendingId = useId()
  const modifyingId = useId()
  const readingId = useId()
  const [failed, setFailed] = useState(false)
  useEffect(() => {
    const controller = new AbortController()
    apiConnectionsApi
      .listOptions(controller.signal)
      .then((items) => setOptions(Array.isArray(items) ? items : []))
      .catch(() => {
        if (controller.signal.aborted) return
        setFailed(true)
        setOptions([])
      })
    return () => controller.abort()
  }, [])

  const list = options ?? []
  const selected = list.find((o) => o.key === value)
  const sendingOff = requiresSending && selected !== undefined && !selected.allowsSending
  const modifyingOff = requiresModifying && selected !== undefined && !selected.allowsModifying
  const readingOff = requiresReading && selected !== undefined && !selected.allowsReading
  const describedBy = [failed && errorId, sendingOff && sendingId, modifyingOff && modifyingId, readingOff && readingId].filter(Boolean).join(' ') || undefined
  return (
    <div className="flex flex-col gap-1">
      <Select {...rest} aria-describedby={describedBy} value={value} onChange={(e) => onChange(e.target.value)}>
        {allowNone && <option value="">{requiresReading ? 'None (simulated: nothing is read)' : 'None (simulated: nothing is sent)'}</option>}
        {!allowNone && options === null && !value && <option value="">Loading…</option>}
        {!allowNone && options !== null && list.length === 0 && !failed && <option value="">No API connections yet. Create one in Configuration, Connections.</option>}
        {!allowNone && (list.length > 0 || failed) && !value && <option value="">Choose a connection…</option>}
        {value && !selected && <option value={value}>{options === null ? value : `Unknown connection (${value})`}</option>}
        {list.map((o) => (
          <option key={o.key} value={o.key}>
            {o.name} ({o.host}){requiresSending && !o.allowsSending ? ', sending off' : ''}{requiresReading && !o.allowsReading ? ', reading off' : ''}
          </option>
        ))}
      </Select>
      {allowNone && options !== null && list.length === 0 && !failed && (
        <p className="text-xs text-ink-3">No API connections yet. An administrator creates one in Configuration, Connections.</p>
      )}
      {failed && <p id={errorId} role="alert" className="text-xs text-err">The connections could not be loaded.</p>}
      {sendingOff && (
        <p id={sendingId} role="alert" className="text-xs text-err">
          Sending is switched off for this connection. An administrator can switch "Allow workflows to send" on in Configuration, Connections; until then runs fail at this step.
        </p>
      )}
      {readingOff && (
        <p id={readingId} role="alert" className="text-xs text-err">
          Reading on a schedule is switched off for this connection. An administrator can switch "Allow workflows to read records on a schedule" on in Configuration, Connections; until then no run starts here.
        </p>
      )}
      {modifyingOff && (
        <p id={modifyingId} role="alert" className="text-xs text-err">
          This connection only allows POST. An administrator can switch "Allow workflows to replace, change and delete" on in Configuration, Connections; until then runs fail at this step.
        </p>
      )}
    </div>
  )
}
