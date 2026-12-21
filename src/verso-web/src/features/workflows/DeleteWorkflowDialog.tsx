import { useState } from 'react'

import { Button } from '@/components/ui/button'
import { Dialog } from '@/components/ui/dialog'
import { Field, Input } from '@/components/ui/form'
import { workflowsApi } from '@/lib/api/workflows'

/**
 * Asks before deleting a deactivated workflow for good (ADR 0057). The person types the key to confirm. The API only deletes one that never ran
 * (test runs included) and received no input; otherwise its message is shown and the workflow stays.
 */
export function DeleteWorkflowDialog({
  workflow,
  open,
  onOpenChange,
  onDone,
}: {
  workflow: { id: string; key: string; name: string }
  open: boolean
  onOpenChange: (open: boolean) => void
  onDone: () => void
}) {
  const [typed, setTyped] = useState('')
  const [busy, setBusy] = useState(false)
  const [error, setError] = useState<string | null>(null)
  const confirmed = typed.trim() === workflow.key

  const remove = async () => {
    setBusy(true)
    setError(null)
    try {
      await workflowsApi.delete(workflow.id)
      onOpenChange(false)
      onDone()
    } catch (e) {
      setError(e instanceof Error ? e.message : 'Could not delete the workflow.')
    } finally {
      setBusy(false)
    }
  }

  return (
    <Dialog
      open={open}
      onOpenChange={onOpenChange}
      title={`Delete "${workflow.name}"?`}
      description="Its draft and published versions are removed for good, and this can’t be undone. Only a workflow that never ran, not even as a test run, can be deleted; one that has run can only stay deactivated. Its key becomes free for a new workflow."
      footer={
        <>
          <Button onClick={() => onOpenChange(false)}>Cancel</Button>
          <Button variant="primary" disabled={busy || !confirmed} onClick={() => void remove()}>
            {busy ? 'Deleting…' : 'Delete workflow'}
          </Button>
        </>
      }
    >
      <div className="flex flex-col gap-3">
        <Field label={`Type the key ${workflow.key} to confirm`} htmlFor="delete-workflow-key">
          <Input id="delete-workflow-key" value={typed} onChange={(e) => setTyped(e.target.value)} className="font-mono" autoComplete="off" autoFocus />
        </Field>
        {error && (
          <p role="alert" className="text-[13px] text-err">
            {error}
          </p>
        )}
      </div>
    </Dialog>
  )
}
