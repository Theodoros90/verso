/**
 * "Show when" rules (ADR 0062) in the designer: whether they hold for the sample data, how they read, what they bind, and editing
 * a rule tree. Mirrors Verso.Rendering.Layout.ShowConditions, which decides for every preview and document.
 */
import { isValidPath } from './bindings'
import {
  CONDITION_OPS,
  MAX_CONDITION_DEPTH,
  MAX_CONDITION_GROUP_RULES,
  MAX_CONDITION_RULES,
  MAX_CONDITION_VALUE_CHARS,
  type Condition,
  type ConditionGroup,
  type ConditionOp,
  type ConditionRule,
} from './layout'
import { resolvePath } from './sampleValues'

const ISO_DATE = /^\d{4}-\d{2}-\d{2}([T ][\d:.]+(Z|[+-]\d{2}:?\d{2})?)?$/
const NUMBER = /^[+-]?(\d+\.?\d*|\.\d+)([eE][+-]?\d+)?$/

export function isGroup(c: Condition): c is ConditionGroup {
  return 'rules' in c || 'match' in c
}

export function needsValue(op: ConditionOp): boolean {
  return CONDITION_OPS.find((o) => o.value === op)?.needsValue ?? true
}

/** Every rule in the tree, in order. */
export function rulesOf(c: Condition): ConditionRule[] {
  return isGroup(c) ? (c.rules ?? []).flatMap(rulesOf) : [c]
}

/** A short reading, e.g. `invoice.daysOverdue is greater than 14 and (currency equals EUR or …)`. */
export function describeCondition(c: Condition, nested = false): string {
  if (isGroup(c)) {
    const parts = (c.rules ?? []).map((r) => describeCondition(r, true))
    const text = parts.join(c.match === 'any' ? ' or ' : ' and ')
    return nested && parts.length > 1 ? `(${text})` : text
  }
  const label = CONDITION_OPS.find((o) => o.value === c.op)?.label ?? c.op
  if (!needsValue(c.op)) return `${c.path || '?'} ${label}`
  return `${c.path || '?'} ${label} ${c.field ? c.field : (c.value ?? '')}`
}

/** Whether the rule holds for `data` (the designer's sample). */
export function conditionHolds(c: Condition, data: unknown): boolean {
  if (isGroup(c)) return c.match === 'any' ? c.rules.some((r) => conditionHolds(r, data)) : c.rules.every((r) => conditionHolds(r, data))
  const value = resolvePath(data, c.path)
  const blank =
    value === undefined ||
    (typeof value === 'string' && value.trim() === '') ||
    (Array.isArray(value) && value.length === 0) ||
    (typeof value === 'object' && value !== null && !Array.isArray(value) && Object.keys(value).length === 0)
  if (c.op === 'filled') return !blank
  if (c.op === 'empty') return blank

  const text = scalarText(value)
  const expected = c.field !== undefined ? scalarText(resolvePath(data, c.field)) : (c.value ?? '').trim()
  // A missing or non-single value equals nothing: only "not equals" holds.
  if (text === undefined || expected === undefined) return c.op === 'not-equals'

  const order = compare(text, expected)
  switch (c.op) {
    case 'equals':
      return order !== undefined ? order === 0 : text.toLowerCase() === expected.toLowerCase()
    case 'not-equals':
      return order !== undefined ? order !== 0 : text.toLowerCase() !== expected.toLowerCase()
    case 'greater':
      return order !== undefined && order > 0
    case 'greater-or-equal':
      return order !== undefined && order >= 0
    case 'less':
      return order !== undefined && order < 0
    case 'less-or-equal':
      return order !== undefined && order <= 0
  }
}

/** Structural problems, as the server's layout parser finds them. */
export function conditionProblems(c: Condition): string[] {
  const problems: string[] = []
  const count = rulesOf(c).length
  if (count > MAX_CONDITION_RULES) problems.push(`Too many rules (${count}); at most ${MAX_CONDITION_RULES}.`)
  // Labels: "Rule" for a single rule, "Rule 2" / "Rule 2.1" inside groups.
  const walk = (node: Condition, depth: number, label: string) => {
    const where = label ? `Rule ${label}` : 'Rule'
    if (isGroup(node)) {
      const group = label ? `Group ${label}` : 'The group'
      if (depth > MAX_CONDITION_DEPTH) problems.push(`${group}: groups nest at most ${MAX_CONDITION_DEPTH} levels.`)
      if (node.match !== 'all' && node.match !== 'any') problems.push(`${group}: choose all or any.`)
      const rules = node.rules ?? []
      if (rules.length === 0) problems.push(`${group}: add at least one rule.`)
      else if (rules.length > MAX_CONDITION_GROUP_RULES) problems.push(`${group}: at most ${MAX_CONDITION_GROUP_RULES} rules.`)
      rules.forEach((r, i) => walk(r, depth + 1, label ? `${label}.${i + 1}` : `${i + 1}`))
      return
    }
    if (!node.path) problems.push(`${where}: choose the field it checks.`)
    else if (!isValidPath(node.path)) problems.push(`${where}: '${node.path}' isn't a valid data path.`)
    if (!CONDITION_OPS.some((o) => o.value === node.op)) problems.push(`${where}: choose how the field is compared.`)
    else if (needsValue(node.op)) {
      if (node.field !== undefined && node.value !== undefined) problems.push(`${where}: compare with a value or another field, not both.`)
      else if (node.field !== undefined) {
        if (!node.field) problems.push(`${where}: choose the field to compare with.`)
        else if (!isValidPath(node.field)) problems.push(`${where}: '${node.field}' isn't a valid data path.`)
      } else if (!node.value) problems.push(`${where}: enter the value to compare with.`)
      else if (node.value.length > MAX_CONDITION_VALUE_CHARS) problems.push(`${where}: the value has at most ${MAX_CONDITION_VALUE_CHARS} characters.`)
    } else if (node.value !== undefined || node.field !== undefined) problems.push(`${where}: this rule compares with nothing.`)
  }
  walk(c, 1, '')
  return problems
}

/* ---------- editing a rule tree ---------- */

/** Where a node sits: the indexes from the top group down (`[]` = the top). */
export type ConditionPath = number[]

export function nodeAt(c: Condition, path: ConditionPath): Condition | undefined {
  let node: Condition | undefined = c
  for (const i of path) node = node && isGroup(node) ? node.rules[i] : undefined
  return node
}

/** Replaces (or with `undefined` removes) the node at `path`. Removing the top returns undefined. */
export function replaceAt(c: Condition, path: ConditionPath, next: Condition | undefined): Condition | undefined {
  if (path.length === 0) return next
  if (!isGroup(c)) return c
  const [head, ...rest] = path
  const rules = c.rules.flatMap((r, i) => {
    if (i !== head) return [r]
    const replaced = replaceAt(r, rest, next)
    return replaced ? [replaced] : []
  })
  return { ...c, rules }
}

export function newRule(path = ''): ConditionRule {
  return { path, op: 'filled' }
}

/** Adds a rule (or a group) to the group at `path`. A single rule at the top first becomes a group of one. */
export function addToGroup(c: Condition | undefined, path: ConditionPath, node: Condition): Condition {
  if (!c) return node
  const top: Condition = isGroup(c) ? c : { match: 'all', rules: [c] }
  const target = nodeAt(top, path)
  if (!target || !isGroup(target)) return top
  return replaceAt(top, path, { ...target, rules: [...target.rules, node] })!
}

/** Depth of the node at `path` counted as the server does (the top group is level 1). */
export function depthOf(path: ConditionPath): number {
  return path.length + 1
}

function scalarText(value: unknown): string | undefined {
  if (typeof value === 'string' || typeof value === 'number' || typeof value === 'boolean') return String(value).trim()
  return undefined
}

function compare(a: string, b: string): number | undefined {
  if (NUMBER.test(a) && NUMBER.test(b)) return Math.sign(Number(a) - Number(b))
  if (ISO_DATE.test(a) && ISO_DATE.test(b)) {
    const da = Date.parse(withZone(a))
    const db = Date.parse(withZone(b))
    if (!Number.isNaN(da) && !Number.isNaN(db)) return Math.sign(da - db)
  }
  return undefined
}

/** The server reads a date without a zone as UTC; so does this. */
function withZone(s: string): string {
  if (s.length === 10) return `${s}T00:00:00Z`
  return /(Z|[+-]\d{2}:?\d{2})$/.test(s) ? s.replace(' ', 'T') : `${s.replace(' ', 'T')}Z`
}
