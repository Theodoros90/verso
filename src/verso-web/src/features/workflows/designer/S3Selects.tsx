import type { ComponentProps } from 'react'
import { useEffect, useId, useState } from 'react'

import { Select } from '@/components/ui/form'
import type { S3ConnectionOptionDto } from '@/lib/api/generated'
import { s3ConnectionsApi } from '@/lib/api/s3Connections'

type SelectProps = Omit<ComponentProps<typeof Select>, 'value' | 'onChange'> & { value: string; onChange: (v: string) => void }

/** The active Amazon S3 connections; null while they load. */
function useOptions() {
  const [options, setOptions] = useState<S3ConnectionOptionDto[] | null>(null)
  const [failed, setFailed] = useState(false)
  useEffect(() => {
    const controller = new AbortController()
    s3ConnectionsApi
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
 * The Amazon S3 connection of a step that reads Amazon S3 (ADR 0099). There is no simulated choice. A saved key that is not in the list (switched off) stays
 * selected and is marked, so an old workflow doesn't silently change.
 */
export function S3ConnectionSelect({ value, onChange, ...rest }: SelectProps) {
  const { options, failed } = useOptions()
  const messageId = useId()
  const list = options ?? []
  const selected = list.find((o) => o.key === value)
  const readingOff = selected !== undefined && !selected.allowsReading
  return (
    <div className="flex flex-col gap-1">
      <Select {...rest} aria-describedby={failed || readingOff ? messageId : undefined} value={value} onChange={(e) => onChange(e.target.value)}>
        <option value="">Choose a connection…</option>
        {value && !selected && <option value={value}>{options === null ? value : `Unknown connection (${value})`}</option>}
        {list.map((o) => (
          <option key={o.key} value={o.key}>
            {o.name}{o.allowsReading ? '' : ', reading off'}
          </option>
        ))}
      </Select>
      {options !== null && list.length === 0 && !failed && (
        <p className="text-xs text-ink-3">No Amazon S3 connections yet. An administrator creates one in Configuration, Connections.</p>
      )}
      {failed && <p id={messageId} role="alert" className="text-xs text-err">The connections could not be loaded.</p>}
      {readingOff && (
        <p id={messageId} role="alert" className="text-xs text-err">
          Reading is switched off for this connection. An administrator can switch it on in Configuration, Connections; until then nothing is read.
        </p>
      )}
    </div>
  )
}

/** One of the buckets the administrator listed on the chosen connection. A saved bucket that is no longer listed stays selected and is marked. */
export function S3BucketSelect({ connection, value, onChange, ...rest }: SelectProps & { connection: string }) {
  const { options, failed } = useOptions()
  const messageId = useId()
  const chosen = options?.find((o) => o.key === connection)
  const buckets = chosen?.buckets ?? []
  const listed = buckets.includes(value)
  const removed = value !== '' && chosen !== undefined && !listed
  return (
    <div className="flex flex-col gap-1">
      <Select {...rest} aria-describedby={failed || removed ? messageId : undefined} value={value} onChange={(e) => onChange(e.target.value)}>
        <option value="">{connection ? 'Choose a bucket…' : 'Choose a connection first'}</option>
        {value && !listed && <option value={value}>{value}{removed ? ' (not allowed)' : ''}</option>}
        {buckets.map((s) => (
          <option key={s} value={s}>{s}</option>
        ))}
      </Select>
      {failed && <p id={messageId} role="alert" className="text-xs text-err">The buckets could not be loaded.</p>}
      {removed && <p id={messageId} role="alert" className="text-xs text-err">This bucket is not in the connection's list, so it is not read. Choose another bucket or ask an administrator to add it.</p>}
    </div>
  )
}
