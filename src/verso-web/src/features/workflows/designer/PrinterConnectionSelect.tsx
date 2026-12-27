import type { ComponentProps } from 'react'
import { useEffect, useId, useState } from 'react'

import { Input, Select } from '@/components/ui/form'
import type { PrinterConnectionOptionDto } from '@/lib/api/generated'
import { printerConnectionsApi } from '@/lib/api/printerConnections'

/** The active printers (key, name, switch and what each offers). `null` while loading. */
function usePrinters() {
  const [options, setOptions] = useState<PrinterConnectionOptionDto[] | null>(null)
  const [failed, setFailed] = useState(false)
  useEffect(() => {
    const controller = new AbortController()
    printerConnectionsApi
      .listOptions(controller.signal)
      .then((items) => setOptions(Array.isArray(items) ? items : []))
      .catch(() => {
        if (controller.signal.aborted) return
        setFailed(true)
        setOptions([])
      })
    return () => controller.abort()
  }, [])
  return { options, failed }
}

/**
 * The printer of a Print document step (ADR 0084). There is no simulated choice. A saved key that is not in the list (switched off) stays selected and is
 * marked, so an old workflow doesn't silently change.
 */
export function PrinterConnectionSelect({ value, onChange, ...rest }: Omit<ComponentProps<typeof Select>, 'value' | 'onChange'> & { value: string; onChange: (v: string) => void }) {
  const { options, failed } = usePrinters()
  const noteId = useId()
  const list = options ?? []
  const selected = list.find((o) => o.key === value)
  const switchOff = selected !== undefined && !selected.allowsPrinting
  return (
    <div className="flex flex-col gap-1">
      <Select {...rest} aria-describedby={failed || switchOff ? noteId : undefined} value={value} onChange={(e) => onChange(e.target.value)}>
        <option value="">Choose a printer…</option>
        {value && !selected && <option value={value}>{options === null ? value : `Unknown printer (${value})`}</option>}
        {list.map((o) => (
          <option key={o.key} value={o.key}>
            {o.name}{o.allowsPrinting ? '' : ', printing off'}
          </option>
        ))}
      </Select>
      {options !== null && list.length === 0 && !failed && (
        <p className="text-xs text-ink-3">No printers yet. An administrator adds one in Configuration, Connections.</p>
      )}
      {failed && <p id={noteId} role="alert" className="text-xs text-err">The printers could not be loaded.</p>}
      {switchOff && (
        <p id={noteId} role="alert" className="text-xs text-err">
          Printing is switched off for this printer. An administrator can switch it on in Configuration, Connections; until then runs fail at this step.
        </p>
      )}
    </div>
  )
}

/** The tray, typed or picked from what the chosen printer said it has at its last connection test. */
export function PrinterTrayInput({ connection, value, onChange, ...rest }: Omit<ComponentProps<typeof Input>, 'value' | 'onChange'> & { connection: string; value: string; onChange: (v: string) => void }) {
  const { options } = usePrinters()
  const listId = useId()
  const trays = options?.find((o) => o.key === connection)?.capabilities?.trays ?? []
  return (
    <div className="flex flex-col gap-1">
      <Input {...rest} className="font-mono" list={listId} value={value} onChange={(e) => onChange(e.target.value)} placeholder="Chosen by the printer" autoComplete="off" spellCheck={false} />
      <datalist id={listId}>
        {trays.map((t) => (
          <option key={t} value={t} />
        ))}
      </datalist>
      {trays.length > 0 && value !== '' && !trays.includes(value) && (
        <p className="text-xs text-warn">The printer did not list this tray at its last connection test: {trays.join(', ')}.</p>
      )}
      {connection !== '' && options !== null && trays.length === 0 && <p className="text-xs text-ink-3">Test connection fills in this printer's trays.</p>}
    </div>
  )
}
