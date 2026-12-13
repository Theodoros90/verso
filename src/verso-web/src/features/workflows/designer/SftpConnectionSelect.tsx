import type { ComponentProps } from 'react'
import { useEffect, useId, useState } from 'react'

import { Select } from '@/components/ui/form'
import type { SftpConnectionOptionDto } from '@/lib/api/generated'
import { sftpConnectionsApi } from '@/lib/api/sftpConnections'

/**
 * The SFTP connection of an Upload to SFTP step (ADR 0040): a dropdown of the active SFTP connections (key, name and uploads switch only).
 * "None" keeps the step simulated. A saved key that is not in the list (switched off) stays selected and is marked, so an old workflow doesn't silently change.
 */
export function SftpConnectionSelect({
  value,
  onChange,
  ...rest
}: Omit<ComponentProps<typeof Select>, 'value' | 'onChange'> & { value: string; onChange: (v: string) => void }) {
  const [options, setOptions] = useState<SftpConnectionOptionDto[] | null>(null)
  const [failed, setFailed] = useState(false)
  const errorId = useId()
  const uploadsId = useId()
  useEffect(() => {
    const controller = new AbortController()
    sftpConnectionsApi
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
  const uploadsOff = selected !== undefined && !selected.allowsUploads
  const describedBy = [failed && errorId, uploadsOff && uploadsId].filter(Boolean).join(' ') || undefined
  return (
    <div className="flex flex-col gap-1">
      <Select {...rest} aria-describedby={describedBy} value={value} onChange={(e) => onChange(e.target.value)}>
        <option value="">None (simulated: nothing is uploaded)</option>
        {value && !selected && <option value={value}>{options === null ? value : `Unknown connection (${value})`}</option>}
        {list.map((o) => (
          <option key={o.key} value={o.key}>
            {o.name}{o.allowsUploads ? '' : ', uploads off'}
          </option>
        ))}
      </Select>
      {options !== null && list.length === 0 && !failed && (
        <p className="text-xs text-ink-3">No SFTP connections yet. An administrator creates one in Configuration, Connections.</p>
      )}
      {failed && <p id={errorId} role="alert" className="text-xs text-err">The connections could not be loaded.</p>}
      {uploadsOff && (
        <p id={uploadsId} role="alert" className="text-xs text-err">
          Uploads are switched off for this connection. An administrator can switch them on in Configuration, Connections; until then runs fail at this step.
        </p>
      )}
    </div>
  )
}
