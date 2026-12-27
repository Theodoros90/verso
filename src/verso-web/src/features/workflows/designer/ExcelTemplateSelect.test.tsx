import { render, screen } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { useState } from 'react'
import { describe, expect, it, vi } from 'vitest'

import { json } from '@/test/configuration'

import { type FieldSchema, SchemaForm } from './SchemaForm'

const schema: FieldSchema = {
  type: 'object',
  properties: {
    source: { type: 'string', title: 'Make the workbook from', enum: ['columns', 'template'], default: 'columns' },
    template: { type: 'string', title: 'Excel template', 'x-widget': 'excel-template', 'x-showWhen': { field: 'source', equals: 'template' } },
    list: { type: 'string', title: 'List in the data', 'x-showWhen': { field: 'source', equals: 'columns' } },
  },
}

const base = { isActive: true, revision: 1, sizeBytes: 100, updatedAt: '', updatedBy: '', workflows: 0, outdated: 0 }
const sheet = { name: 'Sheet1', hidden: false, hasNotes: false, list: 'lines', placeholders: ['customer.name', 'lines[].amount'] }
const templates = [
  { ...base, key: 'statement', name: 'Statement', sheets: [sheet, { ...sheet, name: 'Sheet2', placeholders: ['customer.name'] }] },
  { ...base, key: 'old', name: 'Old', sheets: [], isActive: false },
]

/** Renders the step's settings and returns the latest saved value. */
function renderForm(initial: Record<string, unknown>, status = 200) {
  vi.stubGlobal('fetch', vi.fn(async () => json(templates, status)))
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
        ctx={{ templates: [], dataPaths: [], errorsFor: () => [], readOnly: false }}
      />
    )
  }
  render(<Harness />)
  return latest
}

describe('Generate Excel template setting', () => {
  it('shows a step saved before templates as a list with columns', () => {
    renderForm({ list: 'lines' })
    expect(screen.getByRole('textbox', { name: 'List in the data' })).toHaveValue('lines')
    expect(screen.queryByRole('combobox', { name: 'Excel template' })).not.toBeInTheDocument()
  })

  it('offers the active templates and names the fields the chosen one needs', async () => {
    const latest = renderForm({ source: 'template', template: '' })
    expect(screen.queryByRole('textbox', { name: 'List in the data' })).not.toBeInTheDocument()
    await screen.findByRole('option', { name: 'Statement' })
    expect(screen.queryByRole('option', { name: /Old/ })).not.toBeInTheDocument()
    await userEvent.selectOptions(screen.getByRole('combobox', { name: 'Excel template' }), 'statement')
    expect(latest.current.template).toBe('statement')
    expect(screen.getByText('customer.name, lines[].amount')).toBeInTheDocument()
  })

  it('keeps a saved template that is deactivated, unknown or can’t be loaded', async () => {
    renderForm({ source: 'template', template: 'old' })
    expect(await screen.findByRole('option', { name: 'Old, deactivated' })).toBeInTheDocument()
  })

  it('keeps the saved template when the list cannot be loaded', async () => {
    renderForm({ source: 'template', template: 'statement' }, 500)
    expect(await screen.findByRole('alert')).toHaveTextContent('The Excel templates could not be loaded.')
    expect(screen.getByRole('combobox', { name: 'Excel template' })).toHaveValue('statement')
  })
})
