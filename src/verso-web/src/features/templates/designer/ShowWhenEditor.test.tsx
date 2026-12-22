import { render, screen } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { describe, expect, it, vi } from 'vitest'

import type { Condition } from '../model/layout'
import { schemaFields } from '../model/schema'
import { ShowWhenEditor } from './ShowWhenEditor'

const fields = schemaFields({
  type: 'object',
  properties: {
    invoice: { type: 'object', properties: { daysOverdue: { type: 'number' }, total: { type: 'number' }, lines: { type: 'array', items: { type: 'object' } } } },
  },
})

function setup(condition: Condition | undefined, readOnly = false) {
  const onChange = vi.fn<(next: Condition | undefined, key?: string) => void>()
  render(<ShowWhenEditor condition={condition} fields={fields} readOnly={readOnly} invalid={false} onChange={onChange} />)
  return { onChange, user: userEvent.setup() }
}

describe('ShowWhenEditor', () => {
  it('starts with "Always shown" and adds a rule', async () => {
    const { onChange, user } = setup(undefined)
    expect(screen.getByText('Always shown.')).toBeInTheDocument()
    await user.click(screen.getByRole('button', { name: /add a rule/i }))
    expect(onChange).toHaveBeenCalledWith({ path: '', op: 'filled' })
  })

  it('edits a rule: field, comparison, then the value', async () => {
    const { onChange, user } = setup({ path: 'invoice.daysOverdue', op: 'filled' })
    // "Has a value" may check a list; a comparison offers single values only.
    expect(screen.getByRole('option', { name: 'invoice.lines' })).toBeInTheDocument()
    await user.selectOptions(screen.getByRole('combobox', { name: 'Rule comparison' }), 'greater')
    expect(onChange).toHaveBeenLastCalledWith({ path: 'invoice.daysOverdue', op: 'greater', value: '' }, undefined)
  })

  it('compares with another field', async () => {
    const { onChange, user } = setup({ path: 'invoice.daysOverdue', op: 'less', value: '3' })
    await user.selectOptions(screen.getByRole('combobox', { name: 'Rule compares with' }), 'field')
    expect(onChange).toHaveBeenLastCalledWith({ path: 'invoice.daysOverdue', op: 'less', field: '' }, undefined)
  })

  it('turns one rule into an "all" group with "Add another rule"', async () => {
    const { onChange, user } = setup({ path: 'invoice.daysOverdue', op: 'filled' })
    await user.click(screen.getByRole('button', { name: /add another rule/i }))
    expect(onChange).toHaveBeenCalledWith({ match: 'all', rules: [{ path: 'invoice.daysOverdue', op: 'filled' }, { path: '', op: 'filled' }] })
  })

  it('shows a group with "or" between rules, and adds a nested group', async () => {
    const group: Condition = { match: 'any', rules: [{ path: 'invoice.daysOverdue', op: 'filled' }, { path: 'invoice.total', op: 'filled' }] }
    const { onChange, user } = setup(group)
    expect(screen.getByText('or')).toBeInTheDocument()
    await user.click(screen.getByRole('button', { name: 'Group' }))
    expect(onChange).toHaveBeenCalledWith({ ...group, rules: [...group.rules, { match: 'all', rules: [{ path: '', op: 'filled' }] }] })
    await user.click(screen.getByRole('button', { name: 'Remove rule 2' }))
    expect(onChange).toHaveBeenLastCalledWith({ match: 'any', rules: [group.rules[0]] }, undefined)
  })

  it('read-only shows no buttons', () => {
    setup({ path: 'invoice.daysOverdue', op: 'filled' }, true)
    expect(screen.queryByRole('button')).toBeNull()
    expect(screen.getByRole('combobox', { name: 'Rule comparison' })).toBeDisabled()
  })
})
