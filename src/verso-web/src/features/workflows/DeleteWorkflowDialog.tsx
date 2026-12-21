import { DeleteWithKeyDialog } from '@/components/DeleteWithKeyDialog'
import { workflowsApi } from '@/lib/api/workflows'

/** Asks before deleting a deactivated workflow for good (ADR 0057). The API only deletes one that never ran (test runs included) and received no input. */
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
  return (
    <DeleteWithKeyDialog
      kind="workflow"
      item={workflow}
      description="Its draft and published versions are removed for good, and this can’t be undone. Only a workflow that never ran, not even as a test run, can be deleted; one that has run can only stay deactivated. Its key becomes free for a new workflow."
      remove={() => workflowsApi.delete(workflow.id)}
      open={open}
      onOpenChange={onOpenChange}
      onDone={onDone}
    />
  )
}
