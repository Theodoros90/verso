import type { ComponentProps } from 'react'
import { useEffect, useId, useState } from 'react'

import { Select } from '@/components/ui/form'
import { ftpsConnectionsApi } from '@/lib/api/ftpsConnections'
import type { FtpsConnectionOptionDto } from '@/lib/api/generated'

/**
 * The FTPS connection of an FTPS folder input (ADR 0064) or, with `requiresUploads`, of an Upload to FTPS step (ADR 0080): a dropdown of the active
 * FTPS connections (key, name and the two switches only). There is no
 * simulated choice. A saved key that is not in the list (switched off) stays selected and is marked, so an old workflow doesn't silently change.
 */
export function FtpsConnectionSelect({
  value,
  onChange,
  requiresUploads = false,
  ...rest
}: Omit<ComponentProps<typeof Select>, 'value' | 'onChange'> & { value: string; onChange: (v: string) => void; requiresUploads?: boolean }) {
  const [options, setOptions] = useState<FtpsConnectionOptionDto[] | null>(null)
  const [failed, setFailed] = useState(false)
  const errorId = useId()
  const switchId = useId()
  useEffect(() => {
    const controller = new AbortController()
    ftpsConnectionsApi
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
  const allowed = (o: FtpsConnectionOptionDto) => (requiresUploads ? o.allowsUploads : o.allowsReading)
  const selected = list.find((o) => o.key === value)
  const switchOff = selected !== undefined && !allowed(selected)
  const describedBy = [failed && errorId, switchOff && switchId].filter(Boolean).join(' ') || undefined
  return (
    <div className="flex flex-col gap-1">
      <Select {...rest} aria-describedby={describedBy} value={value} onChange={(e) => onChange(e.target.value)}>
        <option value="">Choose a connection…</option>
        {value && !selected && <option value={value}>{options === null ? value : `Unknown connection (${value})`}</option>}
        {list.map((o) => (
          <option key={o.key} value={o.key}>
            {o.name}{allowed(o) ? '' : requiresUploads ? ', uploads off' : ', reading off'}
          </option>
        ))}
      </Select>
      {options !== null && list.length === 0 && !failed && (
        <p className="text-xs text-ink-3">No FTPS connections yet. An administrator creates one in Configuration, Connections.</p>
      )}
      {failed && <p id={errorId} role="alert" className="text-xs text-err">The connections could not be loaded.</p>}
      {switchOff && (
        <p id={switchId} role="alert" className="text-xs text-err">
          {requiresUploads
            ? 'Uploads are switched off for this connection. An administrator can switch them on in Configuration, Connections; until then runs fail at this step.'
            : 'Reading files is switched off for this connection. An administrator can switch it on in Configuration, Connections; until then the folder is not read.'}
        </p>
      )}
    </div>
  )
}
