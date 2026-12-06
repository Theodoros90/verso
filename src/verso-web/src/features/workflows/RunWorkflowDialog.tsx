import { useEffect, useRef, useState } from 'react'
import { Link } from 'react-router'

import { Button } from '@/components/ui/button'
import { Dialog } from '@/components/ui/dialog'
import { Field, Input } from '@/components/ui/form'
import { ApiError } from '@/lib/api/client'
import { executionsApi } from '@/lib/api/executions'
import type { ManualRunDto, SubmissionDto } from '@/lib/api/generated'

/** The run data with `value` under the dotted `path` (the Manual trigger's Value field), e.g. `invoice.number` → `{ invoice: { number } }`. */
export function dataAt(path: string, value: string): Record<string, unknown> {
  const parts = path.split('.')
  const data: Record<string, unknown> = {}
  let at = data
  parts.forEach((part, i) => {
    if (i === parts.length - 1) at[part] = value
    else at = (at[part] = {}) as Record<string, unknown>
  })
  return data
}

/**
 * Starts a run of a workflow that begins with a Manual trigger: asks for the step's one value (as text under its Value field),
 * or only confirms when the step asks for nothing. Submitted through the ordinary submit endpoint, so all its checks apply.
 */
export function RunWorkflowDialog({
  workflowKey,
  workflowName,
  manualRun,
  open,
  onOpenChange,
}: {
  workflowKey: string
  workflowName: string
  manualRun: ManualRunDto
  open: boolean
  onOpenChange: (open: boolean) => void
}) {
  const [value, setValue] = useState('')
  const [busy, setBusy] = useState(false)
  const [problem, setProblem] = useState<string | null>(null)
  const [result, setResult] = useState<SubmissionDto | null>(null)
  // One key per value: trying again after a failure never starts a second run; a changed value is a new submission.
  const key = useRef(crypto.randomUUID())

  useEffect(() => {
    if (!open) return
    setValue('')
    setProblem(null)
    setResult(null)
    key.current = crypto.randomUUID()
  }, [open])

  const typed = value.trim()
  const asks = manualRun.ask !== null
  const ready = !asks || typed.length > 0

  const start = async () => {
    if (!ready || busy) return
    setBusy(true)
    setProblem(null)
    try {
      setResult(await executionsApi.submit(workflowKey, asks ? dataAt(manualRun.field, typed) : {}, key.current))
    } catch (e) {
      setProblem(e instanceof ApiError ? (e.problem.detail ?? e.problem.title ?? e.message) : 'The run could not be started. Try again.')
    } finally {
      setBusy(false)
    }
  }

  return (
    <Dialog
      open={open}
      onOpenChange={onOpenChange}
      title={`Run “${workflowName}”`}
      description={asks ? 'The value you type starts a new run of this workflow.' : undefined}
      footer={
        <>
          <Button onClick={() => onOpenChange(false)}>{result ? 'Done' : 'Cancel'}</Button>
          {!result && (
            <Button variant="primary" disabled={!ready || busy} onClick={() => void start()}>
              {busy ? 'Starting…' : 'Start run'}
            </Button>
          )}
        </>
      }
    >
      <div className="flex flex-col gap-3.5">
        {asks ? (
          <Field label={manualRun.ask} htmlFor="manual-run-value">
            <Input
              id="manual-run-value"
              type="text"
              value={value}
              maxLength={1000}
              autoFocus
              disabled={busy || result !== null}
              onChange={(e) => {
                setValue(e.target.value)
                key.current = crypto.randomUUID()
              }}
              onKeyDown={(e) => {
                if (e.key === 'Enter') void start()
              }}
            />
          </Field>
        ) : (
          <p className="text-[13px] text-ink-2">This starts a new run of this workflow with no data.</p>
        )}
        {problem && (
          <p role="alert" className="rounded-lg border border-err/30 bg-err-soft px-4 py-2.5 text-[13px] text-err">
            {problem}
          </p>
        )}
        {result && (
          <div role="status" className="rounded-lg border border-ok/30 bg-ok-soft px-4 py-2.5 text-[13px] text-ok">
            <p>A new run has started.</p>
            <Link to={`/executions/${result.executionId}`} className="font-medium underline">
              Open the run
            </Link>
          </div>
        )}
      </div>
    </Dialog>
  )
}
