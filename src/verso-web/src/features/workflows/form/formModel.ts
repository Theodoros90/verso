/**
 * The answers of a Form submission form (ADR 0043, 0070, 0071) as the staff dialog and the customer page keep them, and the run data they become.
 * Mirrors Verso.Application.Executions.FormSubmissionStep, which checks the data again: a field shown by an earlier answer ("Show when", compared as
 * ADR 0062 compares), repeating sections (a list of items), and file answers (the staged file's reference).
 */
import { conditionHolds } from '@/features/templates/model/condition'
import type { ConditionOp } from '@/features/templates/model/layout'
import type { FormFileDto, FormRunFieldDto } from '@/lib/api/generated'

import { setAt } from '../RunWorkflowDialog'

/** The longest text answer (the step refuses longer ones). */
export const MAX_TEXT = 1000

/** Most files one submission may attach. */
export const MAX_FILES = 10

export type Answer = string | boolean | FormFileDto
/** One item of a repeating section: answers keyed by the item field's path. */
export type ItemAnswers = Record<string, Answer>
/** Answers keyed by a top-level field's path; a repeating section's value is its items. */
export type Answers = Record<string, Answer | ItemAnswers[]>

/** A field as the API sends it, with the ADR 0070 settings defaulted (for older callers and tests). */
export function formField(f: Partial<FormRunFieldDto> & Pick<FormRunFieldDto, 'label' | 'path' | 'type'>): FormRunFieldDto {
  return { required: false, options: [], section: '', min: 0, max: 0, showField: '', showOp: '', showValue: '', accept: [], maxBytes: 0, ...f }
}

export const isFile = (a: unknown): a is FormFileDto => typeof a === 'object' && a !== null && !Array.isArray(a) && typeof (a as FormFileDto).id === 'string'

export const topFields = (fields: FormRunFieldDto[]) => fields.filter((f) => !f.section)
export const sectionFields = (fields: FormRunFieldDto[], section: string) => fields.filter((f) => f.section === section)

/** The answer a field starts with: unticked for yes / no, no items for a section (its fewest items added by the caller), empty for the rest. */
export function blankAnswer(field: FormRunFieldDto): Answer | ItemAnswers[] {
  if (field.type === 'yes-no') return false
  if (field.type === 'list') return []
  return ''
}

export function blankItem(fields: FormRunFieldDto[], section: string): ItemAnswers {
  return Object.fromEntries(sectionFields(fields, section).map((f) => [f.path, blankAnswer(f) as Answer]))
}

/** The starting answers: each top field blank, each repeating section with its fewest items. */
export function blankAnswers(fields: FormRunFieldDto[]): Answers {
  return Object.fromEntries(
    topFields(fields).map((f) => [f.path, f.type === 'list' ? Array.from({ length: Math.max(f.min, 0) }, () => blankItem(fields, f.path)) : blankAnswer(f)]),
  )
}

/** Whether a field is asked: its rule compared within the item when it names a field of the same section, otherwise against the whole data. */
export function shows(field: FormRunFieldDto, fields: FormRunFieldDto[], data: Record<string, unknown>, item?: Record<string, unknown>): boolean {
  if (!field.showField) return true
  const sibling = item !== undefined && field.section !== '' && fields.some((f) => f.section === field.section && f.path === field.showField)
  return conditionHolds({ path: field.showField, op: (field.showOp || 'equals') as ConditionOp, value: field.showValue }, sibling ? item : data)
}

/** The value a field's answer becomes in the run data, or undefined when it has none (yes / no is always sent). */
function valueOf(field: FormRunFieldDto, answer: unknown): unknown {
  if (field.type === 'yes-no') return answer === true
  if (field.type === 'file') return isFile(answer) ? answer : undefined
  if (typeof answer !== 'string' || answer.trim() === '') return undefined
  return field.type === 'number' ? Number(answer) : answer.trim()
}

/**
 * The run data from the answers: each answer under its field's path, as the step expects it (numbers as numbers, yes / no as true / false, a section
 * as a list of objects, a file as its reference); empty answers and fields not asked left out. Earlier answers decide later fields, as on the server.
 */
export function formData(fields: FormRunFieldDto[], answers: Answers | Record<string, string | boolean>): Record<string, unknown> {
  const data: Record<string, unknown> = {}
  for (const field of topFields(fields)) {
    if (!shows(field, fields, data)) continue
    const answer = (answers as Answers)[field.path]
    if (field.type === 'list') {
      const items = Array.isArray(answer) ? answer : []
      const built = items.map((item) => {
        const one: Record<string, unknown> = {}
        for (const child of sectionFields(fields, field.path)) {
          if (!shows(child, fields, data, one)) continue
          const value = valueOf(child, item[child.path])
          if (value !== undefined) setAt(one, child.path, value)
        }
        return one
      })
      if (built.length > 0 || field.min > 0) setAt(data, field.path, built)
      continue
    }
    const value = valueOf(field, answer)
    if (value !== undefined) setAt(data, field.path, value)
  }
  return data
}

/** Why an answer can't be sent yet, or null. */
function problemOf(field: FormRunFieldDto, answer: unknown): string | null {
  if (field.type === 'yes-no') return null
  if (field.type === 'file') return isFile(answer) || !field.required ? null : 'Required.'
  const text = typeof answer === 'string' ? answer.trim() : ''
  if (text === '') return field.required ? 'Required.' : null
  if (field.type === 'number' && !Number.isFinite(Number(text))) return 'Enter a number.'
  return null
}

/** Problems keyed `path` or `section[i].path` (also `section` for a count problem, `files` for too many files); only fields that are asked. */
export function formProblems(fields: FormRunFieldDto[], answers: Answers): Record<string, string> {
  const problems: Record<string, string> = {}
  const data = formData(fields, answers)
  let files = 0
  for (const field of topFields(fields)) {
    if (!shows(field, fields, data)) continue
    const answer = answers[field.path]
    if (field.type === 'list') {
      const items = Array.isArray(answer) ? answer : []
      const fewest = Math.max(field.min, field.required ? 1 : 0)
      if (items.length < fewest) problems[field.path] = `Add at least ${fewest} item${fewest === 1 ? '' : 's'}.`
      else if (field.max > 0 && items.length > field.max) problems[field.path] = `At most ${field.max} item${field.max === 1 ? '' : 's'}.`
      const built = (data[field.path] as Record<string, unknown>[] | undefined) ?? []
      items.forEach((item, i) => {
        for (const child of sectionFields(fields, field.path)) {
          if (!shows(child, fields, data, built[i])) continue
          if (child.type === 'file' && isFile(item[child.path])) files++
          const problem = problemOf(child, item[child.path])
          if (problem) problems[`${field.path}[${i}].${child.path}`] = problem
        }
      })
      continue
    }
    if (field.type === 'file' && isFile(answer)) files++
    const problem = problemOf(field, answer)
    if (problem) problems[field.path] = problem
  }
  if (files > MAX_FILES) problems.files = `A form can attach at most ${MAX_FILES} files.`
  return problems
}
