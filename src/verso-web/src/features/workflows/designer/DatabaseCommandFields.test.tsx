import { render, screen } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { useState } from 'react'
import { describe, expect, it, vi } from 'vitest'

import { json } from '@/test/configuration'

import { type FieldSchema, SchemaForm } from './SchemaForm'

const schema: FieldSchema = {
  type: 'object',
  properties: {
    command: { type: 'string', title: 'Command', 'x-widget': 'database-command' },
    parameters: { type: 'string', title: 'Values for the command', 'x-widget': 'command-parameters' },
  },
  required: ['command'],
}

const base = { description: '', connection: 'core-db', kind: 'query', maxRows: 1, timeoutSeconds: 15, isActive: true, revision: 1, updatedAt: '', updatedBy: '', workflows: 0, outdated: 0 }
const commands = [
  { ...base, key: 'customer', name: 'Customer', text: 'SELECT name FROM c WHERE id = @id AND branch = @branch', parameters: ['id', 'branch'] },
  { ...base, key: 'rates', name: 'Rates', text: 'SELECT usd FROM rates', parameters: [] },
  { ...base, key: 'old', name: 'Old', text: 'SELECT 1', parameters: [], isActive: false },
]

/** Renders the step's settings and returns the latest saved value. */
function renderForm(initial: Record<string, unknown>, status = 200) {
  vi.stubGlobal('fetch', vi.fn(async () => json(commands, status)))
  const latest = { current: initial }
  function Harness() {
    const [value, setValue] = useState(initial)
    return (
      <SchemaForm
        schema={schema}
        value={value}
        onChange={(next) => {
          latest.current = next
          setValue(next)
        }}
        ctx={{ templates: [], dataPaths: ['customer.id'], errorsFor: () => [], readOnly: false }}
      />
    )
  }
  render(<Harness />)
  return latest
}

describe('Run command settings', () => {
  it('offers the active commands and asks for each value the chosen one needs', async () => {
    const latest = renderForm({ command: '', parameters: '' })
    await screen.findByRole('option', { name: 'Customer' })
    expect(screen.queryByRole('option', { name: /Old/ })).not.toBeInTheDocument()
    await userEvent.selectOptions(screen.getByRole('combobox', { name: 'Command *' }), 'customer')
    expect(screen.getByText(/SELECT name FROM c/)).toBeInTheDocument()
    await userEvent.type(await screen.findByRole('combobox', { name: 'id' }), 'customer.id')
    await userEvent.type(screen.getByRole('combobox', { name: 'branch' }), 'branch.code')
    expect(latest.current).toEqual({ command: 'customer', parameters: 'id = customer.id\nbranch = branch.code' })
  })

  it('marks values left from another command and removes them', async () => {
    const latest = renderForm({ command: 'rates', parameters: 'id = customer.id' })
    expect(await screen.findByText('Not used by this command: id')).toBeInTheDocument()
    await userEvent.click(screen.getByRole('button', { name: 'Remove' }))
    expect(latest.current.parameters).toBe('')
    expect(screen.getByText('This command needs no values.')).toBeInTheDocument()
  })

  it('keeps a saved command that is unknown or deactivated, and marks it', async () => {
    renderForm({ command: 'old', parameters: '' })
    expect(await screen.findByRole('option', { name: 'Old, deactivated' })).toBeInTheDocument()
  })

  it('keeps the saved command when the list cannot be loaded', async () => {
    renderForm({ command: 'customer', parameters: 'id = customer.id' }, 500)
    expect(await screen.findByRole('alert')).toHaveTextContent('The commands could not be loaded.')
    expect(screen.getByRole('combobox', { name: 'Command *' })).toHaveValue('customer')
    expect(screen.getByText('id = customer.id')).toBeInTheDocument()
  })
})
