import { useEffect, useRef, useState } from 'react'
import { Link } from 'react-router'

import { Button } from '@/components/ui/button'
import { Dialog } from '@/components/ui/dialog'
import { ApiError } from '@/lib/api/client'
import { executionsApi } from '@/lib/api/executions'
import type { FormRunDto, SubmissionDto } from '@/lib/api/generated'
import { uploadFormFile } from '@/lib/api/uploads'

import { FormFields, type UploadFile } from './form/FormFields'
import { type Answers, blankAnswers, formData, formProblems } from './form/formModel'

export { formData } from './form/formModel'

/**
 * Starts a run of a workflow that begins with a Form submission step (ADR 0043): shows the step's form and submits the answers through the
 * ordinary submit endpoint, so all its checks apply, and the step checks the data against the form again. ADR 0070: fields shown by an earlier answer,
 * repeating sections, and file fields whose files are uploaded as soon as they are chosen.
 */
export function FillFormDialog({
  workflowKey,
  workflowName,
  form,
  open,
  onOpenChange,
}: {
  workflowKey: string
  workflowName: string
  form: FormRunDto
  open: boolean
  onOpenChange: (open: boolean) => void
}) {
  const [answers, setAnswers] = useState<Answers>({})
  const [touched, setTouched] = useState(false)
  const [busy, setBusy] = useState(false)
  const [problem, setProblem] = useState<string | null>(null)
  const [result, setResult] = useState<SubmissionDto | null>(null)
  // One key per submitted set of answers: sending the same answers again never starts a second run; changed answers are a new submission.
  const last = useRef<{ data: string; key: string } | null>(null)
  const keyFor = (data: Record<string, unknown>) => {
    const text = JSON.stringify(data)
    if (last.current?.data !== text) last.current = { data: text, key: crypto.randomUUID() }
    return last.current.key
  }

  useEffect(() => {
    if (!open) return
    setAnswers(blankAnswers(form.fields))
    setTouched(false)
    setProblem(null)
    setResult(null)
  }, [open, form])

  const problems = formProblems(form.fields, answers)
  const ready = Object.keys(problems).length === 0

  const start = async () => {
    setTouched(true)
    if (!ready || busy) return
    setBusy(true)
    setProblem(null)
    try {
      const data = formData(form.fields, answers)
      setResult(await executionsApi.submit(workflowKey, data, keyFor(data), form.start))
    } catch (e) {
      setProblem(e instanceof ApiError ? (e.problem.detail ?? e.problem.title ?? e.message) : 'The form could not be sent. Try again.')
    } finally {
      setBusy(false)
    }
  }

  const upload: UploadFile = (field, file) => uploadFormFile(workflowKey, form.start, field.section ? `${field.section}.${field.path}` : field.path, file)
  const locked = busy || result !== null

  return (
    <Dialog
      open={open}
      onOpenChange={onOpenChange}
      title={form.name}
      description={`Your answers start a new run of “${workflowName}”.`}
      footer={
        <>
          <Button onClick={() => onOpenChange(false)}>{result ? 'Done' : 'Cancel'}</Button>
          {!result && (
            <Button variant="primary" disabled={busy} onClick={() => void start()}>
              {busy ? 'Sending…' : 'Send'}
            </Button>
          )}
        </>
      }
    >
      <form
        className="flex flex-col gap-3.5"
        noValidate
        onSubmit={(e) => {
          e.preventDefault()
          void start()
        }}
      >
        <FormFields fields={form.fields} answers={answers} onChange={setAnswers} problems={problems} touched={touched} locked={locked} upload={upload} />
        {/* Enter in a text box sends the form. */}
        <button type="submit" hidden aria-hidden="true" tabIndex={-1} />
        {problem && (
          <p role="alert" className="rounded-lg border border-err/30 bg-err-soft px-4 py-2.5 text-[13px] text-err">
            {problem}
          </p>
        )}
        {result && (
          <div role="status" className="rounded-lg border border-ok/30 bg-ok-soft px-4 py-2.5 text-[13px] text-ok">
            <p>The form was sent and a new run has started.</p>
            <Link to={`/executions/${result.executionId}`} className="font-medium underline">
              Open the run
            </Link>
          </div>
        )}
      </form>
    </Dialog>
  )
}
