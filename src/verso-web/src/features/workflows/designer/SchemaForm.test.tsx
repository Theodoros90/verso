import { render, screen } from '@testing-library/react'
import { describe, expect, it, vi } from 'vitest'

import { forgetSharedFunctionNames } from '@/lib/api/scriptLibrary'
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

describe('SchemaForm x-showWhen filled on a list', () => {
  // The Form submission step (ADR 0043): the simulated sample shows only while the form has no fields.
  const formSchema: FieldSchema = {
    type: 'object',
    properties: {
      fields: { type: 'array', title: 'Form fields', items: { type: 'object', properties: { label: { type: 'string', title: 'Label' } } } },
      sample: { type: 'string', title: 'Sample (simulated)', 'x-showWhen': { field: 'fields', filled: false } },
    },
    required: [],
  }

  it('treats an empty list as empty', () => {
    render(<SchemaForm schema={formSchema} value={{ fields: [] }} onChange={() => {}} ctx={ctx} />)
    expect(screen.getByLabelText('Sample (simulated)')).toBeInTheDocument()
  })

  it('treats a list with rows as filled', () => {
    render(<SchemaForm schema={formSchema} value={{ fields: [{ label: 'A' }] }} onChange={() => {}} ctx={ctx} />)
    expect(screen.queryByLabelText('Sample (simulated)')).not.toBeInTheDocument()
  })
})

describe('SchemaForm x-connection-field (Lookup / enrich in a SharePoint list, ADR 0097)', () => {
  it('offers the sites of the connection the named setting holds', async () => {
    const site = 'https://bank.sharepoint.com/sites/Loans'
    vi.stubGlobal('fetch', vi.fn(async () => json([{ key: 'bank', name: 'Bank', allowsReading: true, sites: [site] }])))
    const siteSchema: FieldSchema = { type: 'object', properties: { site: { type: 'string', title: 'Site', 'x-widget': 'sharepoint-site', 'x-connection-field': 'sharePointConnection' } }, required: [] }
    render(<SchemaForm schema={siteSchema} value={{ sharePointConnection: 'bank', site: '' }} onChange={() => {}} ctx={ctx} />)
    expect(await screen.findByRole('option', { name: site })).toBeInTheDocument()
  })
})

describe('SchemaForm x-showWhen with several rules (ERP connector, ADR 0096)', () => {
  const erpSchema: FieldSchema = {
    type: 'object',
    properties: {
      system: { type: 'string', title: 'System', enum: ['a', 'b'], default: 'a' },
      path: { type: 'string', title: 'Path' },
      lines: { type: 'string', title: 'Lines', 'x-showWhen': [{ field: 'path', filled: true }, { field: 'system', equals: 'b' }] },
    },
    required: [],
  }

  it('shows the setting only while every rule holds', () => {
    const { rerender } = render(<SchemaForm schema={erpSchema} value={{ system: 'b', path: '' }} onChange={() => {}} ctx={ctx} />)
    expect(screen.queryByLabelText('Lines')).not.toBeInTheDocument()
    rerender(<SchemaForm schema={erpSchema} value={{ system: 'a', path: '/x' }} onChange={() => {}} ctx={ctx} />)
    expect(screen.queryByLabelText('Lines')).not.toBeInTheDocument()
    rerender(<SchemaForm schema={erpSchema} value={{ system: 'b', path: '/x' }} onChange={() => {}} ctx={ctx} />)
    expect(screen.getByLabelText('Lines')).toBeInTheDocument()
  })
})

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

// Lookup / enrich (ADR 0032): a step saved before `source` existed must open as None (simulated), with its connection name shown.
const lookupSchema: FieldSchema = {
  type: 'object',
  properties: {
    source: { type: 'string', title: 'Look up in', enum: ['none', 'database', 'api'], 'x-enumLabels': ['None (simulated)', 'Database table', 'API'], default: 'none' },
    conn: { type: 'string', title: 'Connection name (simulated)', 'x-showWhen': { field: 'source', equals: 'none' } },
    table: { type: 'string', title: 'Table or view', 'x-widget': 'mono', 'x-showWhen': { field: 'source', equals: 'database' } },
  },
  required: [],
}

describe('SchemaForm x-showWhen equals with a default', () => {
  it('treats a missing setting as its default: an old Lookup step shows its connection name and None (simulated)', () => {
    render(<SchemaForm schema={lookupSchema} value={{ conn: 'Core banking' }} onChange={() => {}} ctx={ctx} />)
    expect(screen.getByLabelText('Connection name (simulated)')).toHaveValue('Core banking')
    expect(screen.getByLabelText('Look up in')).toHaveValue('none')
    expect(screen.queryByLabelText('Table or view')).not.toBeInTheDocument()
  })

  it('shows the chosen source once one is set', () => {
    render(<SchemaForm schema={lookupSchema} value={{ source: 'database', table: 'dbo.Customers' }} onChange={() => {}} ctx={ctx} />)
    expect(screen.getByLabelText('Table or view')).toHaveValue('dbo.Customers')
    expect(screen.queryByLabelText('Connection name (simulated)')).not.toBeInTheDocument()
  })
})

describe('SchemaForm x-showWhen inside list rows', () => {
  // Transform data (ADR 0048): a Run JavaScript rule shows its script box and hides A, B and Text; every other rule is the other way round.
  const notScript = { field: 'operation', notEquals: 'script' }
  const rulesSchema: FieldSchema = {
    type: 'object',
    properties: {
      rules: {
        type: 'array',
        title: 'Rules',
        items: {
          type: 'object',
          properties: {
            target: { type: 'string', title: 'Target field', 'x-widget': 'data-path' },
            operation: { type: 'string', title: 'Operation', enum: ['add', 'script'], 'x-enumLabels': ['Add (A + B)', 'Run JavaScript'] },
            a: { type: 'string', title: 'A: field or number', 'x-widget': 'mono', 'x-showWhen': notScript },
            script: { type: 'string', title: 'JavaScript', maxLength: 10000, 'x-widget': 'script', 'x-showWhen': { field: 'operation', equals: 'script' } },
          },
        },
      },
    },
    required: [],
  }

  it('shows the script box only on a Run JavaScript rule', () => {
    render(
      <SchemaForm
        schema={rulesSchema}
        value={{ rules: [{ target: 'x', operation: 'add', a: 'n' }, { target: 'band', operation: 'script', script: "return 'High';" }] }}
        onChange={() => {}}
        ctx={ctx}
      />,
    )
    expect(screen.getByLabelText('Rules 1: A: field or number')).toBeInTheDocument()
    expect(screen.queryByLabelText('Rules 1: JavaScript')).not.toBeInTheDocument()
    expect(screen.getByLabelText('Rules 2: JavaScript')).toHaveValue("return 'High';")
    expect(screen.queryByLabelText('Rules 2: A: field or number')).not.toBeInTheDocument()
    expect(screen.getByText('14 / 10000')).toBeInTheDocument()
  })

  it('lists the shared JavaScript functions the rule can call (ADR 0051)', async () => {
    forgetSharedFunctionNames()
    vi.stubGlobal(
      'fetch',
      vi.fn(async () => json({ files: [{ name: 'Bands', script: 'function riskBand(amount) { return 1; }' }, { name: 'Labels', script: 'const label = (code, lang) => code' }], revision: 4, workflows: 0, outdated: 0 })),
    )
    render(<SchemaForm schema={rulesSchema} value={{ rules: [{ target: 'band', operation: 'script', script: 'return riskBand(data.amount);' }] }} onChange={() => {}} ctx={ctx} />)
    expect(await screen.findByText('riskBand(amount), label(code, lang)')).toBeInTheDocument()
    forgetSharedFunctionNames()
  })
})
describe('SchemaForm template lists by kind (ADR 0079)', () => {
  const templates = [
    { id: 'doc', key: 'INV', name: 'Invoice', kind: 'document' },
    { id: 'eml', key: 'EML', name: 'Invoice email', kind: 'email' },
  ] as unknown as FormContext['templates']
  const form = (kind?: 'email'): FieldSchema => ({ type: 'object', properties: { templateId: { type: 'string', title: 'Template', 'x-widget': 'template', 'x-templateKind': kind } }, required: [] })
  const options = () => Array.from((screen.getByLabelText('Template') as HTMLSelectElement).options, (o) => o.text)

  it('lists only document templates, or only email templates', () => {
    const { unmount } = render(<SchemaForm schema={form()} value={{}} onChange={() => {}} ctx={{ ...ctx, templates }} />)
    expect(options()).toEqual(['Choose a template…', 'Invoice (INV)'])
    unmount()
    render(<SchemaForm schema={form('email')} value={{}} onChange={() => {}} ctx={{ ...ctx, templates }} />)
    expect(options()).toEqual(['Choose a template…', 'Invoice email (EML)'])
  })

  it('names a chosen template of the other kind', () => {
    render(<SchemaForm schema={form('email')} value={{ templateId: 'doc' }} onChange={() => {}} ctx={{ ...ctx, templates }} />)
    expect(options()).toContain('Invoice (not an email template)')
  })
})

describe('SchemaForm settings that depend on a hidden choice (Deliver via API, ADR 0081)', () => {
  const deliver: FieldSchema = {
    type: 'object',
    properties: {
      connection: { type: 'string', title: 'API connection', 'x-widget': 'api-connection', 'x-allow-none': true, 'x-requires-sending': true },
      method: { type: 'string', title: 'Method', enum: ['POST', 'DELETE'], default: 'POST', 'x-showWhen': { field: 'connection', filled: true } },
      body: { type: 'string', title: 'What to send', enum: ['document', 'json'], default: 'document', 'x-showWhen': { field: 'method', notEquals: 'DELETE' } },
      json: { type: 'string', title: 'JSON to send', 'x-widget': 'multiline', 'x-showWhen': { field: 'body', equals: 'json' } },
    },
    required: [],
  }
  const show = (value: Record<string, unknown>) => {
    stubOptions()
    render(<SchemaForm schema={deliver} value={value} onChange={() => {}} ctx={ctx} />)
  }

  it('shows the JSON box, without the SMS character count', () => {
    show({ connection: 'partner', method: 'POST', body: 'json', json: '{}' })
    expect(screen.getByLabelText('JSON to send')).toBeInTheDocument()
    expect(screen.queryByText(/is one SMS/)).not.toBeInTheDocument()
  })

  it.each([
    ['a DELETE', { connection: 'partner', method: 'DELETE', body: 'json' }],
    ['a simulated step', { connection: '', method: 'POST', body: 'json' }],
  ])('hides the body and its JSON for %s', (_, value) => {
    show(value)
    expect(screen.queryByLabelText('What to send')).not.toBeInTheDocument()
    expect(screen.queryByLabelText('JSON to send')).not.toBeInTheDocument()
  })
})
