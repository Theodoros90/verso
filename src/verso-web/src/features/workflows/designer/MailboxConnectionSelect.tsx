import type { ComponentProps } from 'react'
import { useEffect, useId, useState } from 'react'

import { Select } from '@/components/ui/form'
import type { MailboxConnectionOptionDto } from '@/lib/api/generated'
import { mailboxConnectionsApi } from '@/lib/api/mailboxConnections'

const PROVIDER: Record<string, string> = { 'microsoft-365': 'Microsoft 365', gmail: 'Gmail', imap: 'IMAP', pop3: 'POP3' }

/**
 * The mailbox connection of an Email inbox step (ADR 0024): a dropdown of the active mailbox connections (key, name, type and reading switch only).
 * "None" keeps the step simulated. A saved key that is not in the list (switched off) stays selected and is marked, so an old workflow doesn't silently change.
 */
export function MailboxConnectionSelect({
  value,
  onChange,
  ...rest
}: Omit<ComponentProps<typeof Select>, 'value' | 'onChange'> & { value: string; onChange: (v: string) => void }) {
  const [options, setOptions] = useState<MailboxConnectionOptionDto[] | null>(null)
  const [failed, setFailed] = useState(false)
  const errorId = useId()
  const readingId = useId()
  useEffect(() => {
    const controller = new AbortController()
    mailboxConnectionsApi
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
  const readingOff = selected !== undefined && !selected.allowsReading
  const describedBy = [failed && errorId, readingOff && readingId].filter(Boolean).join(' ') || undefined
  return (
    <div className="flex flex-col gap-1">
      <Select {...rest} aria-describedby={describedBy} value={value} onChange={(e) => onChange(e.target.value)}>
        <option value="">None (simulated: runs are submitted to the API)</option>
        {value && !selected && <option value={value}>{options === null ? value : `Unknown connection (${value})`}</option>}
        {list.map((o) => (
          <option key={o.key} value={o.key}>
            {o.name} ({PROVIDER[o.provider] ?? o.provider}){o.allowsReading ? '' : ', reading off'}
          </option>
        ))}
      </Select>
      {options !== null && list.length === 0 && !failed && (
        <p className="text-xs text-ink-3">No mailbox connections yet. An administrator creates one in Configuration, Connections.</p>
      )}
      {failed && <p id={errorId} role="alert" className="text-xs text-err">The connections could not be loaded.</p>}
      {readingOff && (
        <p id={readingId} role="alert" className="text-xs text-err">
          Reading is switched off for this mailbox. An administrator can switch it on in Configuration, Connections; until then the Worker does not read it.
        </p>
      )}
    </div>
  )
}
