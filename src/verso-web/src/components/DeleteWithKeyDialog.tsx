import { useState } from 'react'

import { Button } from '@/components/ui/button'
import { Dialog } from '@/components/ui/dialog'
import { Field, Input } from '@/components/ui/form'

/**
 * Asks before deleting something for good: the person types its key to confirm. `remove` does the delete; when it throws, its message is shown
 * in the dialog and nothing is closed (the API refuses what has been used, ADR 0057 / 0058).
 */
export function DeleteWithKeyDialog({
  kind,
  item,
  description,
  remove,
  open,
  onOpenChange,
  onDone,
}: {
  /** `workflow` or `template`: used in the button and the labels. */
  kind: string
  item: { key: string; name: string }
  description: string
  remove: () => Promise<unknown>
  open: boolean
  onOpenChange: (open: boolean) => void
  onDone: () => void
}) {
  const [typed, setTyped] = useState('')
  const [busy, setBusy] = useState(false)
  const [error, setError] = useState<string | null>(null)
  const confirmed = typed.trim() === item.key

  const run = async () => {
    setBusy(true)
    setError(null)
    try {
      await remove()
      onOpenChange(false)
      onDone()
    } catch (e) {
      setError(e instanceof Error ? e.message : `Could not delete the ${kind}.`)
    } finally {
      setBusy(false)
    }
  }

  return (
    <Dialog
      open={open}
      onOpenChange={onOpenChange}
      title={`Delete "${item.name}"?`}
      description={description}
      footer={
        <>
          <Button onClick={() => onOpenChange(false)}>Cancel</Button>
          <Button variant="primary" disabled={busy || !confirmed} onClick={() => void run()}>
            {busy ? 'Deleting…' : `Delete ${kind}`}
          </Button>
        </>
      }
    >
      <div className="flex flex-col gap-3">
        <Field label={`Type the key ${item.key} to confirm`} htmlFor="delete-confirm-key">
          <Input id="delete-confirm-key" value={typed} onChange={(e) => setTyped(e.target.value)} className="font-mono" autoComplete="off" autoFocus />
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
