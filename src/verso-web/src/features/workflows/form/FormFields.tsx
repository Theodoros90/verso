import { useState } from 'react'

import { Button } from '@/components/ui/button'
import { Field, Input, Select, Switch } from '@/components/ui/form'
import { ApiError } from '@/lib/api/client'
import type { FormFileDto, FormRunFieldDto } from '@/lib/api/generated'

import {
  type Answer,
  type Answers,
  blankItem,
  formData,
  isFile,
  type ItemAnswers,
  MAX_TEXT,
  sectionFields,
  shows,
  topFields,
} from './formModel'

/** Uploads a file answer before the form is sent (ADR 0070); staff forms only. */
export type UploadFile = (field: FormRunFieldDto, file: File) => Promise<FormFileDto>

const size = (bytes: number) => (bytes >= 1_048_576 ? `${(bytes / 1_048_576).toFixed(1)} MB` : `${Math.max(1, Math.round(bytes / 1024))} KB`)

/**
 * The questions of a Form submission form: only the fields their "Show when" asks for, repeating sections with Add / Remove, and file fields that upload
 * the chosen file at once (the answer is the staged file's reference).
 */
export function FormFields({
  fields,
  answers,
  onChange,
  problems,
  touched,
  locked,
  upload,
  idPrefix = 'form-field',
}: {
  fields: FormRunFieldDto[]
  answers: Answers
  onChange: (answers: Answers) => void
  problems: Record<string, string>
  touched: boolean
  locked: boolean
  upload?: UploadFile
  idPrefix?: string
}) {
  const data = formData(fields, answers)
  const setTop = (path: string, value: Answer | ItemAnswers[]) => onChange({ ...answers, [path]: value })

  return (
    <>
      {topFields(fields).map((field, i) => {
        if (!shows(field, fields, data)) return null
        const id = `${idPrefix}-${i}`
        if (field.type === 'list') {
          const items = Array.isArray(answers[field.path]) ? (answers[field.path] as ItemAnswers[]) : []
          const built = (data[field.path] as Record<string, unknown>[] | undefined) ?? []
          const max = field.max > 0 ? field.max : 50
          const setItems = (next: ItemAnswers[]) => setTop(field.path, next)
          return (
            <fieldset key={field.path} className="flex flex-col gap-3 rounded-lg border border-line px-4 py-3">
              <legend className="px-1 text-[13px] font-medium">
                {field.label}
                {field.required || field.min > 0 ? ' *' : ''}
              </legend>
              {items.map((item, n) => (
                <div key={n} className="flex flex-col gap-3 rounded-md bg-surface-2 px-3 py-2.5" role="group" aria-label={`${field.label} ${n + 1}`}>
                  <div className="flex items-center justify-between text-[12px] text-ink-3">
                    <span>
                      {field.label} {n + 1}
                    </span>
                    <Button type="button" size="sm" disabled={locked || items.length <= field.min} onClick={() => setItems(items.filter((_, k) => k !== n))}>
                      Remove
                    </Button>
                  </div>
                  {sectionFields(fields, field.path).map((child, c) =>
                    shows(child, fields, data, built[n]) ? (
                      <Question
                        key={child.path}
                        field={child}
                        id={`${id}-${n}-${c}`}
                        answer={item[child.path]}
                        error={touched ? problems[`${field.path}[${n}].${child.path}`] : undefined}
                        locked={locked}
                        upload={upload}
                        onAnswer={(value) => setItems(items.map((it, k) => (k === n ? { ...it, [child.path]: value } : it)))}
                      />
                    ) : null,
                  )}
                </div>
              ))}
              <div>
                <Button type="button" size="sm" disabled={locked || items.length >= max} onClick={() => setItems([...items, blankItem(fields, field.path)])}>
                  Add {field.label.toLowerCase()}
                </Button>
              </div>
              {touched && problems[field.path] && <p className="text-[12px] text-err">{problems[field.path]}</p>}
            </fieldset>
          )
        }
        return (
          <Question
            key={field.path}
            field={field}
            id={id}
            answer={answers[field.path] as Answer | undefined}
            error={touched ? problems[field.path] : undefined}
            locked={locked}
            upload={upload}
            onAnswer={(value) => setTop(field.path, value)}
          />
        )
      })}
      {touched && problems.files && <p className="text-[12px] text-err">{problems.files}</p>}
    </>
  )
}

function Question({
  field,
  id,
  answer,
  error,
  locked,
  upload,
  onAnswer,
}: {
  field: FormRunFieldDto
  id: string
  answer: Answer | undefined
  error: string | undefined
  locked: boolean
  upload?: UploadFile
  onAnswer: (value: Answer) => void
}) {
  const label = field.required && field.type !== 'yes-no' ? `${field.label} *` : field.label
  if (field.type === 'yes-no') {
    return <Switch checked={answer === true} onCheckedChange={(v) => onAnswer(v)} label={field.label} disabled={locked} />
  }
  if (field.type === 'file') {
    return <FileQuestion field={field} id={id} label={label} answer={answer} error={error} locked={locked} upload={upload} onAnswer={onAnswer} />
  }
  return (
    <Field label={label} htmlFor={id} error={error}>
      {field.type === 'choice' ? (
        <Select id={id} value={typeof answer === 'string' ? answer : ''} disabled={locked} aria-invalid={!!error} onChange={(e) => onAnswer(e.target.value)}>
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
          onChange={(e) => onAnswer(e.target.value)}
        />
      )}
    </Field>
  )
}

function FileQuestion({
  field,
  id,
  label,
  answer,
  error,
  locked,
  upload,
  onAnswer,
}: {
  field: FormRunFieldDto
  id: string
  label: string
  answer: Answer | undefined
  error: string | undefined
  locked: boolean
  upload?: UploadFile
  onAnswer: (value: Answer) => void
}) {
  const [busy, setBusy] = useState(false)
  const [problem, setProblem] = useState<string | null>(null)

  const choose = async (file: File | undefined) => {
    if (!file || !upload) return
    if (field.maxBytes > 0 && file.size > field.maxBytes) {
      setProblem(`The file is larger than ${size(field.maxBytes)}.`)
      return
    }
    setBusy(true)
    setProblem(null)
    try {
      onAnswer(await upload(field, file))
    } catch (e) {
      setProblem(e instanceof ApiError ? (e.problem.detail ?? e.problem.title ?? e.message) : 'The file could not be uploaded. Try again.')
    } finally {
      setBusy(false)
    }
  }

  return (
    <Field label={label} htmlFor={id} error={problem ?? error}>
      {isFile(answer) ? (
        <div className="flex items-center justify-between gap-3 rounded-md border border-line px-3 py-2 text-[13px]">
          <span className="truncate">
            {answer.fileName} <span className="text-ink-3">({size(answer.size)})</span>
          </span>
          <Button type="button" size="sm" disabled={locked} onClick={() => onAnswer('')}>
            Remove
          </Button>
        </div>
      ) : (
        <Input
          id={id}
          type="file"
          accept={field.accept.join(',')}
          disabled={locked || busy || !upload}
          aria-invalid={!!(problem ?? error)}
          onChange={(e) => void choose(e.target.files?.[0])}
        />
      )}
      {busy && <p className="text-[12px] text-ink-3">Uploading…</p>}
    </Field>
  )
}
