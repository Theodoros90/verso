import type { ComponentProps } from 'react'
import { useEffect, useId, useState } from 'react'

import { Select } from '@/components/ui/form'
import { providerName } from '@/features/connections/DbFields'
import { databaseConnectionsApi } from '@/lib/api/databaseConnections'
import type { DatabaseConnectionOptionDto } from '@/lib/api/generated'

/**
 * The database connection of a Query database, Write to database, Call stored procedure or Database query input step: a dropdown of the active database connections (key, name
 * and provider only). A saved key that is not in the list (deleted or switched off) stays selected and is marked, so an old workflow doesn't silently change.
 * With `allowNone` (the Database query input, ADR 0025), "None" keeps the step simulated.
 */
export function DatabaseConnectionSelect({
  value,
  onChange,
  requiresWrites = false,
  requiresProcedures = false,
  allowNone = false,
  ...rest
}: Omit<ComponentProps<typeof Select>, 'value' | 'onChange'> & {
  value: string
  onChange: (v: string) => void
  /** The step changes data (Write to database): connections that do not allow writes are marked and warned about. */
  requiresWrites?: boolean
  /** The step calls a stored procedure (ADR 0039): connections that do not allow procedures are marked and warned about. */
  requiresProcedures?: boolean
  /** "None" is a choice: the step is then simulated. */
  allowNone?: boolean
}) {
  const [options, setOptions] = useState<DatabaseConnectionOptionDto[] | null>(null)
  const errorId = useId()
  const writesId = useId()
  const [failed, setFailed] = useState(false)
  useEffect(() => {
    const controller = new AbortController()
    databaseConnectionsApi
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
  const known = list.some((o) => o.key === value)
  const writesOff = requiresWrites && list.some((o) => o.key === value && !o.allowsWrites)
  // PostgreSQL and Oracle procedures are not supported yet (ADR 0039): no switch can turn them on.
  const unsupported = (o: DatabaseConnectionOptionDto) => requiresProcedures && (o.provider === 'PostgreSql' || o.provider === 'Oracle')
  const chosenUnsupported = list.some((o) => o.key === value && unsupported(o))
  const proceduresOff = !chosenUnsupported && requiresProcedures && list.some((o) => o.key === value && !o.allowsProcedures)
  const off = (o: DatabaseConnectionOptionDto) =>
    unsupported(o)
      ? 'procedures not supported'
      : [requiresProcedures && !o.allowsProcedures ? 'procedures off' : '', requiresWrites && !o.allowsWrites ? 'writes off' : ''].filter(Boolean).join(', ')
  return (
    <div className="flex flex-col gap-1">
      <Select {...rest} aria-describedby={failed ? errorId : writesOff || proceduresOff || chosenUnsupported ? writesId : undefined} value={value} onChange={(e) => onChange(e.target.value)}>
        {allowNone && <option value="">None (simulated: runs are submitted to the API)</option>}
        {!allowNone && options === null && !value && <option value="">Loading…</option>}
        {!allowNone && options !== null && list.length === 0 && !failed && <option value="">No connections yet. Create one in Configuration, Connections.</option>}
        {!allowNone && (list.length > 0 || failed) && !value && <option value="">Choose a connection…</option>}
        {value && !known && <option value={value}>{options === null ? value : `Unknown connection (${value})`}</option>}
        {list.map((o) => (
          <option key={o.key} value={o.key}>
            {o.name} ({providerName(o.provider)}){off(o) ? `, ${off(o)}` : ''}
          </option>
        ))}
      </Select>
      {failed && <p id={errorId} role="alert" className="text-xs text-err">The connections could not be loaded.</p>}
      {(writesOff || proceduresOff || chosenUnsupported) && (
        <p id={writesId} role="alert" className="text-xs text-err">
          {chosenUnsupported
            ? 'Verso does not call stored procedures on PostgreSQL or Oracle yet. Choose a SQL Server or MySQL / MariaDB connection.'
            : proceduresOff && writesOff
            ? 'Stored procedures and writes are switched off for this connection. An administrator can switch them on in Configuration, Connections.'
            : proceduresOff
              ? 'Stored procedures are switched off for this connection. An administrator can switch them on in Configuration, Connections.'
              : 'Writes are switched off for this connection. An administrator can switch them on in Configuration, Connections.'}
        </p>
      )}
    </div>
  )
}
