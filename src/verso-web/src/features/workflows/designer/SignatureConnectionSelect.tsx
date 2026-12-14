import type { ComponentProps } from 'react'
import { useEffect, useId, useState } from 'react'

import { Select } from '@/components/ui/form'
import type { SignatureConnectionOptionDto } from '@/lib/api/generated'
import { signatureConnectionsApi } from '@/lib/api/signatureConnections'

/**
 * The DocuSign connection of a Request e-signature step (ADR 0042): a dropdown of the active e-signature connections (key, name and sending switch only).
 * "None" keeps the step simulated. A saved key that is not in the list (switched off) stays selected and is marked, so an old workflow doesn't silently change.
 */
export function SignatureConnectionSelect({
  value,
  onChange,
  ...rest
}: Omit<ComponentProps<typeof Select>, 'value' | 'onChange'> & { value: string; onChange: (v: string) => void }) {
  const [options, setOptions] = useState<SignatureConnectionOptionDto[] | null>(null)
  const [failed, setFailed] = useState(false)
  const errorId = useId()
  const sendingId = useId()
  useEffect(() => {
    const controller = new AbortController()
    signatureConnectionsApi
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
  const sendingOff = selected !== undefined && !selected.allowsSending
  const describedBy = [failed && errorId, sendingOff && sendingId].filter(Boolean).join(' ') || undefined
  return (
    <div className="flex flex-col gap-1">
      <Select {...rest} aria-describedby={describedBy} value={value} onChange={(e) => onChange(e.target.value)}>
        <option value="">None (simulated: nothing is sent)</option>
        {value && !selected && <option value={value}>{options === null ? value : `Unknown connection (${value})`}</option>}
        {list.map((o) => (
          <option key={o.key} value={o.key}>
            {o.name}{o.allowsSending ? '' : ', sending off'}
          </option>
        ))}
      </Select>
      {options !== null && list.length === 0 && !failed && (
        <p className="text-xs text-ink-3">No e-signature connections yet. An administrator creates one in Configuration, Connections.</p>
      )}
      {failed && <p id={errorId} role="alert" className="text-xs text-err">The connections could not be loaded.</p>}
      {sendingOff && (
        <p id={sendingId} role="alert" className="text-xs text-err">
          Sending is switched off for this connection. An administrator can switch it on in Configuration, Connections; until then runs fail at this step.
        </p>
      )}
    </div>
  )
}
