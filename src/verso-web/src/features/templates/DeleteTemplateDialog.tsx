import { DeleteWithKeyDialog } from '@/components/DeleteWithKeyDialog'
import { templatesApi } from '@/lib/api/templates'

/** Asks before deleting a template for good (ADR 0058). The API only deletes one that no workflow names and no run or document used. */
export function DeleteTemplateDialog({
  template,
  open,
  onOpenChange,
  onDone,
}: {
  template: { id: string; key: string; name: string }
  open: boolean
  onOpenChange: (open: boolean) => void
  onDone: () => void
}) {
  return (
    <DeleteWithKeyDialog
      kind="template"
      item={template}
      description="Its draft and published versions are removed for good, and this can’t be undone. Only a template that no workflow names, in a draft or a published version, and that no run or document used can be deleted. Its key becomes free for a new template."
      remove={() => templatesApi.delete(template.id)}
      open={open}
      onOpenChange={onOpenChange}
      onDone={onDone}
    />
  )
}
