import { render, screen } from '@testing-library/react'
import { describe, expect, it, vi } from 'vitest'

import { json } from '@/test/configuration'

import type { FieldSchema, FormContext } from './SchemaForm'
import { SchemaForm } from './SchemaForm'

// The Database query input (ADR 0025): the real settings show once a connection is chosen, the simulated ones while it is None.
const schema: FieldSchema = {
  type: 'object',
  properties: {
    connection: { type: 'string', title: 'Database connection', 'x-widget': 'database-connection', 'x-allow-none': true },
    sql: { type: 'string', title: 'SQL (one SELECT)', 'x-widget': 'sql', 'x-no-parameters': true, 'x-showWhen': { field: 'connection', filled: true } },
    keyColumn: { type: 'string', title: 'Key column', 'x-widget': 'mono', 'x-showWhen': { field: 'connection', filled: true } },
    conn: { type: 'string', title: 'Connection name (simulated)', 'x-showWhen': { field: 'connection', filled: false } },
  },
  required: [],
}

const ctx: FormContext = { templates: [], dataPaths: [], errorsFor: () => [], readOnly: false }

function stubOptions() {
  vi.stubGlobal('fetch', vi.fn(async () => json([{ key: 'core-db', name: 'Core DB', provider: 'SqlServer' }])))
}

describe('SchemaForm x-showWhen filled', () => {
  it('shows the simulated settings while no connection is chosen', async () => {
    stubOptions()
    render(<SchemaForm schema={schema} value={{ connection: '', conn: 'Core banking' }} onChange={() => {}} ctx={ctx} />)
    expect(await screen.findByLabelText('Connection name (simulated)')).toBeInTheDocument()
    expect(screen.queryByLabelText('Key column')).not.toBeInTheDocument()
    expect(screen.queryByLabelText('SQL (one SELECT)')).not.toBeInTheDocument()
  })

  it('treats a missing or blank setting as empty', async () => {
    stubOptions()
    render(<SchemaForm schema={schema} value={{ connection: '   ' }} onChange={() => {}} ctx={ctx} />)
    expect(await screen.findByLabelText('Connection name (simulated)')).toBeInTheDocument()
  })

  it('shows the real settings once a connection is chosen, with the no-parameters SQL hint', async () => {
    stubOptions()
    render(<SchemaForm schema={schema} value={{ connection: 'core-db', sql: 'SELECT id FROM t', keyColumn: 'id' }} onChange={() => {}} ctx={ctx} />)
    expect(await screen.findByLabelText('Key column')).toHaveValue('id')
    expect(screen.getByLabelText('SQL (one SELECT)')).toHaveValue('SELECT id FROM t')
    expect(screen.getByText(/without @parameters: it runs on the schedule/)).toBeInTheDocument()
    expect(screen.queryByLabelText('Connection name (simulated)')).not.toBeInTheDocument()
  })
})
