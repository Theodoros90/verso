import { useEffect, useRef, useState } from 'react'
import { Link } from 'react-router'

import { Button } from '@/components/ui/button'
import { Dialog } from '@/components/ui/dialog'
import { Field, Input, Select, Switch } from '@/components/ui/form'
import { ApiError } from '@/lib/api/client'
import { executionsApi } from '@/lib/api/executions'
import type { FormRunDto, FormRunFieldDto, SubmissionDto } from '@/lib/api/generated'

import { setAt } from './RunWorkflowDialog'

/** The longest text answer (the step refuses longer ones). */
const MAX_TEXT = 1000

type Answers = Record<string, string | boolean>

/** The answer a field starts with: unticked for yes / no, empty for the rest. */
const blank = (field: FormRunFieldDto) => (field.type === 'yes-no' ? false : '')

/** The run data from the answers: each one under its field's path, as the step expects it (numbers as numbers, yes / no as true / false); empty answers left out. */
export function formData(fields: FormRunFieldDto[], answers: Answers): Record<string, unknown> {
  const data: Record<string, unknown> = {}
  for (const field of fields) {
    const answer = answers[field.path]
    if (field.type === 'yes-no') setAt(data, field.path, answer === true)
    else if (typeof answer === 'string' && answer.trim() !== '') setAt(data, field.path, field.type === 'number' ? Number(answer) : answer.trim())
  }
  return data
}

/** Why an answer can't be sent yet, or null. */
function problemOf(field: FormRunFieldDto, answer: string | boolean | undefined): string | null {
  if (field.type === 'yes-no') return null
  const text = typeof answer === 'string' ? answer.trim() : ''
  if (text === '') return field.required ? 'Required.' : null
  if (field.type === 'number' && !Number.isFinite(Number(text))) return 'Enter a number.'
  return null
}

/**
 * Starts a run of a workflow that begins with a Form submission step (ADR 0043): shows the step's form and submits the answers through the
 * ordinary submit endpoint, so all its checks apply, and the step checks the data against the form again.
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
    setAnswers(Object.fromEntries(form.fields.map((f) => [f.path, blank(f)])))
    setTouched(false)
    setProblem(null)
    setResult(null)
  }, [open, form])

  const problems = Object.fromEntries(form.fields.map((f) => [f.path, problemOf(f, answers[f.path])]))
  const ready = Object.values(problems).every((p) => p === null)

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

  const set = (path: string, value: string | boolean) => setAnswers((a) => ({ ...a, [path]: value }))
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
        {form.fields.map((field, i) => {
          const id = `form-field-${i}`
          const label = field.required && field.type !== 'yes-no' ? `${field.label} *` : field.label
          const error = touched ? (problems[field.path] ?? undefined) : undefined
          const answer = answers[field.path]
          if (field.type === 'yes-no') {
            return <Switch key={field.path} checked={answer === true} onCheckedChange={(v) => set(field.path, v)} label={field.label} disabled={locked} />
          }
          return (
            <Field key={field.path} label={label} htmlFor={id} error={error}>
              {field.type === 'choice' ? (
                <Select id={id} value={typeof answer === 'string' ? answer : ''} disabled={locked} aria-invalid={!!error} onChange={(e) => set(field.path, e.target.value)}>
                  <option value="">{field.required ? 'Choose…' : 'None'}</option>
                  {field.options.map((o) => (
                    <option key={o} value={o}>
                      {o}
                    </option>
                  ))}
                </Select>
              ) : (
                <Input
                  id={id}
                  type={field.type === 'number' ? 'number' : field.type === 'date' ? 'date' : 'text'}
                  step={field.type === 'number' ? 'any' : undefined}
                  maxLength={field.type === 'text' ? MAX_TEXT : undefined}
                  value={typeof answer === 'string' ? answer : ''}
                  disabled={locked}
                  aria-invalid={!!error}
                  onChange={(e) => set(field.path, e.target.value)}
                />
              )}
            </Field>
          )
        })}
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
