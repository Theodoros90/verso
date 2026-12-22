import { describe, expect, it } from 'vitest'

import { bindingsOf, usedPaths } from './bindings'
import { addToGroup, conditionHolds, describeCondition, newRule, nodeAt, replaceAt } from './condition'
import { DEFAULT_PAGE_SETTINGS, type Condition, type ConditionRule, type Layout } from './layout'
import { addElement, setShowWhen } from './ops'
import { validateDesign } from './validate'

const page = DEFAULT_PAGE_SETTINGS
const schema = {
  type: 'object',
  properties: {
    invoice: {
      type: 'object',
      properties: {
        number: { type: 'string' },
        daysOverdue: { type: 'number' },
        paidAmount: { type: 'number' },
        total: { type: 'number' },
        lines: { type: 'array', items: { type: 'object', properties: { amount: { type: 'number' } } } },
      },
    },
  },
}

const textWith = (showWhen: unknown): Layout => ({
  layoutSchemaVersion: 1,
  body: { blocks: [{ id: 't1', type: 'text', showWhen, props: { text: 'Overdue {{invoice.number}}' } } as never] },
})

const data = {
  invoice: { number: 'INV-7', daysOverdue: 21, currency: 'EUR', note: ' ', dueDate: '2026-12-01', reminderDate: '2026-12-01', lines: [], amount: '1500.50', paidAmount: 900, total: 1500.5 },
  customer: { type: 'retail' },
}
const rule = (path: string, op: ConditionRule['op'], value?: string): ConditionRule => (value === undefined ? { path, op } : { path, op, value })
const holds = (c: Condition) => conditionHolds(c, data)

const overdue = rule('invoice.daysOverdue', 'greater', '14')
const usd = rule('invoice.currency', 'equals', 'USD')
const retail = rule('customer.type', 'equals', 'retail')

describe('Show when on any element', () => {
  it('the palette Conditional block adds a text element with a rule to fill in', () => {
    const { layout } = addElement({ layoutSchemaVersion: 1 }, page, 'body', 'text', { showWhen: newRule() })
    expect(layout.body!.blocks[0]).toMatchObject({ type: 'text', showWhen: { path: '', op: 'filled' }, props: { text: 'Shown only when the rule holds.' } })
    const { layout: band } = addElement({ layoutSchemaVersion: 1 }, page, 'footer', 'barcode', { showWhen: overdue })
    expect(band.footer!.elements[0]).toMatchObject({ type: 'barcode', showWhen: overdue })
  })

  it('setShowWhen adds and removes a rule', () => {
    const { layout, id } = addElement({ layoutSchemaVersion: 1 }, page, 'body', 'divider')
    const withRule = setShowWhen(layout, id, retail)
    expect(withRule.body!.blocks[0]!.showWhen).toEqual(retail)
    expect('showWhen' in setShowWhen(withRule, id, undefined).body!.blocks[0]!).toBe(false)
  })

  it('binds the rule fields before the content, the other field too', () => {
    const element = textWith({ match: 'all', rules: [overdue, { path: 'invoice.paidAmount', op: 'less', field: 'invoice.total' }, rule('invoice.lines', 'filled')] }).body!.blocks[0]!
    expect(bindingsOf(element).map((b) => [b.path, b.expects])).toEqual([
      ['invoice.daysOverdue', 'scalar'],
      ['invoice.paidAmount', 'scalar'],
      ['invoice.total', 'scalar'],
      ['invoice.lines', 'any'],
      ['invoice.number', 'scalar'],
    ])
    expect(usedPaths([element]).has('invoice.total')).toBe(true)
  })

  it('is valid with mapped rules; "has a value" may check a list, a comparison may not', () => {
    expect(validateDesign(textWith(overdue), page, schema)).toEqual([])
    expect(validateDesign(textWith({ match: 'any', rules: [rule('invoice.lines', 'filled'), { path: 'invoice.paidAmount', op: 'less', field: 'invoice.total' }] }), page, schema)).toEqual([])
    const unmapped = validateDesign(textWith(rule('invoice.lines', 'equals', '1')), page, schema)
    expect(unmapped.map((i) => [i.code, i.field])).toEqual([['binding.unmapped', 'showWhen']])
  })

  it('a rule on a table is checked too', () => {
    const layout: Layout = {
      layoutSchemaVersion: 1,
      body: { blocks: [{ id: 'tb', type: 'table', showWhen: rule('invoice.nope', 'filled'), props: { binding: 'invoice.lines', columns: [{ header: 'A', binding: 'amount' }] } }] },
    }
    expect(validateDesign(layout, page, schema).map((i) => [i.code, i.field])).toEqual([['binding.unmapped', 'showWhen']])
  })

  it.each([
    [{ path: '', op: 'filled' }, 'Rule: choose the field it checks.'],
    [{ path: '1bad', op: 'filled' }, "isn't a valid data path"],
    [{ path: 'a', op: 'between', value: '1' }, 'choose how the field is compared'],
    [{ path: 'a', op: 'equals' }, 'enter the value'],
    [{ path: 'a', op: 'equals', value: 'x'.repeat(201) }, 'at most 200'],
    [{ path: 'a', op: 'equals', value: '1', field: 'b' }, 'not both'],
    [{ path: 'a', op: 'equals', field: '' }, 'choose the field to compare with'],
    [{ path: 'a', op: 'empty', value: 'x' }, 'compares with nothing'],
    [{ match: 'all', rules: [] }, 'The group: add at least one rule.'],
    [{ match: 'all', rules: [{ path: '', op: 'filled' }] }, 'Rule 1: choose the field'],
    [{ match: 'all', rules: [{ match: 'any', rules: [{ match: 'all', rules: [{ match: 'any', rules: [rule('a', 'filled')] }] }] }] }, 'nest at most 3'],
    [{ match: 'all', rules: Array.from({ length: 21 }, () => rule('a', 'filled')) }, 'at most 20 rules'],
  ])('reports %j', (showWhen, message) => {
    const issues = validateDesign(textWith(showWhen), page, { type: 'object' }).filter((i) => i.code === 'condition.invalid')
    expect(issues.map((i) => i.message).join(' | ')).toContain(message)
    expect(issues.every((i) => i.field === 'showWhen')).toBe(true)
  })

  it('describes rules and groups', () => {
    expect(describeCondition(overdue)).toBe('invoice.daysOverdue is greater than 14')
    expect(describeCondition(rule('invoice.note', 'empty'))).toBe('invoice.note is empty or missing')
    expect(describeCondition({ path: 'invoice.paidAmount', op: 'less', field: 'invoice.total' })).toBe('invoice.paidAmount is less than invoice.total')
    expect(describeCondition({ match: 'all', rules: [overdue, { match: 'any', rules: [usd, retail] }] })).toBe(
      'invoice.daysOverdue is greater than 14 and (invoice.currency equals USD or customer.type equals retail)',
    )
  })

  it('edits a rule tree', () => {
    let c: Condition = overdue
    c = addToGroup(c, [], usd) // a single rule becomes a group
    expect(c).toEqual({ match: 'all', rules: [overdue, usd] })
    c = addToGroup(c, [], { match: 'any', rules: [retail] })
    c = addToGroup(c, [2], usd)
    expect(nodeAt(c, [2, 1])).toEqual(usd)
    c = replaceAt(c, [1], undefined)!
    expect(describeCondition(c)).toBe('invoice.daysOverdue is greater than 14 and (customer.type equals retail or invoice.currency equals USD)')
    expect(replaceAt(c, [], undefined)).toBeUndefined()
  })
})

// The same cases as the server's ConditionalBlockTests, so the canvas agrees with the document.
describe('conditionHolds', () => {
  it.each([
    ['invoice.number', true],
    ['invoice.daysOverdue', true],
    ['invoice.note', false],
    ['invoice.lines', false],
    ['invoice.missing', false],
  ])('%s filled: %s', (path, filled) => {
    expect(holds(rule(path, 'filled'))).toBe(filled)
    expect(holds(rule(path, 'empty'))).toBe(!filled)
  })

  it.each([
    ['invoice.currency', 'eur', true],
    ['invoice.currency', 'USD', false],
    ['invoice.daysOverdue', '21.0', true],
    ['invoice.amount', '1500.5', true],
    ['invoice.dueDate', '2026-12-01', true],
  ])('%s equals %s: %s', (path, value, equal) => {
    expect(holds(rule(path, 'equals', value))).toBe(equal)
    expect(holds(rule(path, 'not-equals', value))).toBe(!equal)
  })

  it.each([
    ['invoice.daysOverdue', 'greater', '14', true],
    ['invoice.daysOverdue', 'greater', '21', false],
    ['invoice.daysOverdue', 'greater-or-equal', '21', true],
    ['invoice.daysOverdue', 'less', '100', true],
    ['invoice.daysOverdue', 'less-or-equal', '20', false],
    ['invoice.dueDate', 'less', '2026-12-15', true],
    ['invoice.currency', 'greater', 'A', false],
    ['invoice.dueDate', 'greater', '5', false],
  ] as const)('%s %s %s: %s', (path, op, value, expected) => {
    expect(holds(rule(path, op, value))).toBe(expected)
  })

  it('a missing value equals nothing', () => {
    expect(holds(rule('invoice.missing', 'equals', 'x'))).toBe(false)
    expect(holds(rule('invoice.missing', 'not-equals', 'x'))).toBe(true)
    expect(holds(rule('invoice.lines', 'equals', 'x'))).toBe(false)
  })

  it.each([
    ['invoice.paidAmount', 'less', 'invoice.total', true],
    ['invoice.total', 'greater', 'invoice.amount', false],
    ['invoice.total', 'equals', 'invoice.amount', true],
    ['invoice.dueDate', 'equals', 'invoice.reminderDate', true],
    ['invoice.dueDate', 'greater', 'invoice.missing', false],
    ['invoice.currency', 'not-equals', 'invoice.missing', true],
  ] as const)('%s %s field %s: %s', (path, op, field, expected) => {
    expect(holds({ path, op, field })).toBe(expected)
  })

  it('groups match all or any, and nest', () => {
    expect(holds({ match: 'all', rules: [overdue, retail] })).toBe(true)
    expect(holds({ match: 'all', rules: [overdue, usd] })).toBe(false)
    expect(holds({ match: 'any', rules: [usd, retail] })).toBe(true)
    expect(holds({ match: 'all', rules: [overdue, { match: 'any', rules: [usd, retail] }] })).toBe(true)
    expect(holds({ match: 'any', rules: [usd, { match: 'all', rules: [overdue, rule('customer.type', 'not-equals', 'retail')] }] })).toBe(false)
  })
})
