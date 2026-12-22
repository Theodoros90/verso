import { GitBranch, Plus, Trash2 } from 'lucide-react'

import { Button } from '@/components/ui/button'
import { Input, Select } from '@/components/ui/form'
import { cn } from '@/lib/utils'

import { addToGroup, depthOf, isGroup, needsValue, newRule, replaceAt, type ConditionPath } from '../model/condition'
import { CONDITION_OPS, MAX_CONDITION_DEPTH, type Condition, type ConditionGroup, type ConditionOp, type ConditionRule } from '../model/layout'
import type { SchemaField } from '../model/schema'
import { Section } from './SidePanel'

/** Every field of the data model a rule may name: groups and lists too, but not the fields inside list items (those are per row). */
function allPaths(fields: SchemaField[]): SchemaField[] {
  return fields.flatMap((f) => [f, ...(f.kind === 'array' ? [] : allPaths(f.children))])
}

function isScalarField(f: SchemaField): boolean {
  return f.kind !== 'object' && f.kind !== 'array'
}

/**
 * The "Show when" of any element (ADR 0062): no rule (always shown), one rule, or a group of rules matched all / any, which may
 * hold groups of their own. Each rule compares a field with a typed value or with another field.
 */
export function ShowWhenEditor({
  condition,
  fields,
  readOnly,
  invalid,
  onChange,
}: {
  condition: Condition | undefined
  fields: SchemaField[]
  readOnly: boolean
  invalid: boolean
  /** `key` merges typing into one undo step. */
  onChange: (next: Condition | undefined, key?: string) => void
}) {
  const options = allPaths(fields)
  const set = (path: ConditionPath, node: Condition | undefined, key?: string) => onChange(condition && replaceAt(condition, path, node), key)

  if (!condition)
    return (
      <Section title="Show when" icon={GitBranch}>
        <div className="flex flex-col items-start gap-2">
          <p className="text-[12.5px] text-ink-3">Always shown.</p>
          {!readOnly && (
            <Button size="sm" onClick={() => onChange(newRule())}>
              <Plus /> Add a rule
            </Button>
          )}
        </div>
      </Section>
    )

  return (
    <Section title="Show when" icon={GitBranch}>
      <div className={cn('flex flex-col gap-2', invalid && 'rounded-md ring-1 ring-err/40')}>
        {isGroup(condition) ? (
          <GroupEditor group={condition} path={[]} options={options} readOnly={readOnly} set={set} onAdd={(path, node) => onChange(addToGroup(condition, path, node))} />
        ) : (
          <>
            <RuleEditor rule={condition} path={[]} options={options} readOnly={readOnly} set={set} />
            {!readOnly && (
              <div className="flex flex-wrap gap-1.5">
                <Button size="sm" onClick={() => onChange(addToGroup(condition, [], newRule()))}>
                  <Plus /> Add another rule
                </Button>
                <Button size="sm" variant="ghost" className="text-err" onClick={() => onChange(undefined)}>
                  <Trash2 /> Always show
                </Button>
              </div>
            )}
          </>
        )}
        {isGroup(condition) && !readOnly && (
          <Button size="sm" variant="ghost" className="self-start text-err" onClick={() => onChange(undefined)}>
            <Trash2 /> Remove every rule (always show)
          </Button>
        )}
        <p className="text-[11.5px] text-ink-3">
          When the rules don't hold, the element is left out of the document and takes no space. Numbers compare as numbers, dates written yyyy-mm-dd as dates, other text ignoring capitals. For logic these rules can't express, compute a field in the
          workflow (Transform data, Run JavaScript) and check it here.
        </p>
      </div>
    </Section>
  )
}

type Setter = (path: ConditionPath, node: Condition | undefined, key?: string) => void

function GroupEditor({
  group,
  path,
  options,
  readOnly,
  set,
  onAdd,
}: {
  group: ConditionGroup
  path: ConditionPath
  options: SchemaField[]
  readOnly: boolean
  set: Setter
  onAdd: (path: ConditionPath, node: Condition) => void
}) {
  const nested = path.length > 0
  const canNest = depthOf(path) < MAX_CONDITION_DEPTH
  return (
    <div className={cn('flex flex-col gap-2', nested && 'rounded-md border border-line bg-surface-2 p-2')}>
      <div className="flex items-center gap-1.5 text-[12.5px]">
        <span>{nested ? 'Group:' : 'Show when'}</span>
        <Select
          aria-label={nested ? 'Group match' : 'Match'}
          className="w-auto"
          value={group.match}
          disabled={readOnly}
          onChange={(e) => set(path, { ...group, match: e.target.value as ConditionGroup['match'] })}
        >
          <option value="all">all</option>
          <option value="any">any</option>
        </Select>
        <span>of these hold</span>
        {nested && !readOnly && (
          <button type="button" aria-label="Remove group" className="ml-auto rounded p-1 text-ink-3 hover:bg-black/5 hover:text-err" onClick={() => set(path, undefined)}>
            <Trash2 className="size-3.5" />
          </button>
        )}
      </div>
      {group.rules.map((node, i) => {
        const childPath = [...path, i]
        return (
          <div key={i} className="flex flex-col gap-1">
            {i > 0 && <span className="text-[11px] font-medium tracking-wide text-ink-3 uppercase">{group.match === 'any' ? 'or' : 'and'}</span>}
            {isGroup(node) ? (
              <GroupEditor group={node} path={childPath} options={options} readOnly={readOnly} set={set} onAdd={onAdd} />
            ) : (
              <RuleEditor rule={node} path={childPath} options={options} readOnly={readOnly} set={set} removable />
            )}
          </div>
        )
      })}
      {!readOnly && (
        <div className="flex flex-wrap gap-1.5">
          <Button size="sm" onClick={() => onAdd(path, newRule())}>
            <Plus /> Rule
          </Button>
          {canNest && (
            <Button size="sm" onClick={() => onAdd(path, { match: group.match === 'all' ? 'any' : 'all', rules: [newRule()] })}>
              <Plus /> Group
            </Button>
          )}
        </div>
      )}
    </div>
  )
}

function RuleEditor({
  rule,
  path,
  options,
  readOnly,
  set,
  removable,
}: {
  rule: ConditionRule
  path: ConditionPath
  options: SchemaField[]
  readOnly: boolean
  set: Setter
  removable?: boolean
}) {
  const key = `rule:${path.join('.')}`
  const update = (patch: Partial<ConditionRule>, typing?: boolean) => {
    const next: ConditionRule = { ...rule, ...patch }
    if (!needsValue(next.op)) {
      delete next.value
      delete next.field
    } else if (next.field === undefined && next.value === undefined) next.value = ''
    set(path, next, typing ? key : undefined)
  }
  const compareWithField = rule.field !== undefined
  // "Has a value" / "is empty" may check a list or a group; comparisons need a single value.
  const fieldOptions = needsValue(rule.op) ? options.filter(isScalarField) : options
  const label = path.length ? `Rule ${path.map((i) => i + 1).join('.')}` : 'Rule'
  return (
    <div className="flex flex-col gap-1.5 rounded-md border border-line p-2" data-rule={path.join('.') || 'top'}>
      <div className="flex items-center gap-1.5">
        <PathSelect label={`${label} field`} value={rule.path} options={fieldOptions} readOnly={readOnly} onChange={(p) => update({ path: p })} />
        {removable && !readOnly && (
          <button type="button" aria-label={`Remove ${label.toLowerCase()}`} className="rounded p-1 text-ink-3 hover:bg-black/5 hover:text-err" onClick={() => set(path, undefined)}>
            <Trash2 className="size-3.5" />
          </button>
        )}
      </div>
      <Select aria-label={`${label} comparison`} value={rule.op} disabled={readOnly} onChange={(e) => update({ op: e.target.value as ConditionOp })}>
        {CONDITION_OPS.map((o) => (
          <option key={o.value} value={o.value}>
            {o.label}
          </option>
        ))}
      </Select>
      {needsValue(rule.op) && (
        <div className="grid grid-cols-[auto_1fr] gap-1.5">
          <Select
            aria-label={`${label} compares with`}
            className="w-auto"
            value={compareWithField ? 'field' : 'value'}
            disabled={readOnly}
            onChange={(e) => update(e.target.value === 'field' ? { field: '', value: undefined } : { value: '', field: undefined })}
          >
            <option value="value">the value</option>
            <option value="field">the field</option>
          </Select>
          {compareWithField ? (
            <PathSelect label={`${label} other field`} value={rule.field ?? ''} options={options.filter(isScalarField)} readOnly={readOnly} onChange={(f) => update({ field: f })} />
          ) : (
            <Input aria-label={`${label} value`} value={rule.value ?? ''} disabled={readOnly} className="font-mono text-[12.5px]" onChange={(e) => update({ value: e.target.value }, true)} />
          )}
        </div>
      )}
    </div>
  )
}

function PathSelect({ label, value, options, readOnly, onChange }: { label: string; value: string; options: SchemaField[]; readOnly: boolean; onChange: (path: string) => void }) {
  const known = options.some((o) => o.path === value)
  return (
    <Select aria-label={label} className="min-w-0 flex-1 font-mono text-[12px]" value={value} disabled={readOnly} onChange={(e) => onChange(e.target.value)}>
      <option value="">{options.length === 0 ? 'No fields in the data model' : 'Choose a field…'}</option>
      {value && !known && <option value={value}>{value} (not in the data model)</option>}
      {options.map((o) => (
        <option key={o.path} value={o.path}>
          {o.path}
        </option>
      ))}
    </Select>
  )
}
