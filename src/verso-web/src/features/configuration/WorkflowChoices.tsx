import { useEffect, useState } from 'react'

import { Input } from '@/components/ui/form'
import type { WorkflowSummaryDto } from '@/lib/api/generated'
import { workflowsApi } from '@/lib/api/workflows'

/** The active workflows, plus those already chosen (one may have been deactivated since). Read page by page: the API gives at most 100 at once. */
export function WorkflowChoices({
  chosen,
  known,
  onToggle,
  error,
}: {
  chosen: string[]
  known: { id: string; name: string }[]
  onToggle: (id: string, on: boolean) => void
  error?: string
}) {
  const [active, setActive] = useState<Pick<WorkflowSummaryDto, 'id' | 'name'>[] | null>(null)
  const [failed, setFailed] = useState(false)
  const [filter, setFilter] = useState('')
  useEffect(() => {
    const controller = new AbortController()
    const read = async () => {
      const all: WorkflowSummaryDto[] = []
      for (let page = 1; ; page++) {
        const result = await workflowsApi.list(page, 100, controller.signal)
        all.push(...result.items)
        if (result.items.length === 0 || all.length >= result.total) return all
      }
    }
    read()
      .then(setActive)
      .catch(() => {
        if (!controller.signal.aborted) setFailed(true)
      })
    return () => controller.abort()
  }, [])

  const list = [...(active ?? []), ...known.filter((k) => active !== null && !active.some((a) => a.id === k.id))]
  const shown = list.filter((w) => w.name.toLowerCase().includes(filter.trim().toLowerCase()))
  return (
    <div role="group" aria-label="Workflows" className="rounded-lg border border-line p-2.5">
      {active === null && !failed && <p className="text-[13px] text-ink-3">Loading workflows…</p>}
      {failed && (
        <p role="alert" className="text-[13px] text-err">
          The workflows could not be loaded.
        </p>
      )}
      {list.length > 8 && <Input aria-label="Find a workflow" placeholder="Find a workflow" value={filter} onChange={(e) => setFilter(e.target.value)} className="mb-2" />}
      <div className="flex max-h-52 flex-col gap-1.5 overflow-auto">
        {shown.map((w) => (
          <label key={w.id} className="flex items-center gap-2 text-[13px]">
            <input type="checkbox" className="size-4 accent-cyan" checked={chosen.includes(w.id)} onChange={(e) => onToggle(w.id, e.target.checked)} />
            {w.name}
          </label>
        ))}
      </div>
      {active !== null && list.length === 0 && <p className="text-[13px] text-ink-3">There are no workflows yet.</p>}
      {error && <p className="mt-1 text-xs text-err">{error}</p>}
    </div>
  )
}
