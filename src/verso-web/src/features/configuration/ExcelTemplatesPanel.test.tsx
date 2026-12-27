import { waitFor, within } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { describe, expect, it } from 'vitest'

import { setSession } from '@/lib/auth'
import { json, openConfiguration } from '@/test/configuration'

const template = {
  key: 'monthly-statement',
  name: 'Monthly statement',
  isActive: true,
  revision: 3,
  sizeBytes: 20480,
  sheets: [
    { name: 'Statement', hidden: false, hasNotes: true, list: 'lines', placeholders: ['customer.name', 'lines[].amount'] },
    { name: 'Rates', hidden: true, hasNotes: false, list: null, placeholders: [] },
  ],
  updatedAt: '2026-12-27T10:00:00Z',
  updatedBy: 'dev.admin',
  workflows: 2,
  outdated: 1,
}

/** A small stand-in for the API that records the changes asked of it. `refuse` answers the next save. */
function templatesApi(items: unknown[] = [template], refuse?: () => Response) {
  const calls: { method: string; url: string; body?: Record<string, unknown> }[] = []
  const handler = (url: string, init?: RequestInit) => {
    if (!url.startsWith('/api/v1/excel-templates')) return undefined
    const method = init?.method ?? 'GET'
    if (method === 'GET') return json(items)
    const body = init?.body ? (JSON.parse(String(init.body)) as Record<string, unknown>) : undefined
    calls.push({ method, url, body })
    if (url.endsWith('/republish')) return json({ revision: 3, workflows: [{ workflowId: 'w1', key: 'a', name: 'Statement run', versionNumber: 5 }] })
    if (url.endsWith('activate')) return json({ ...template, isActive: url.endsWith('/activate') })
    return refuse?.() ?? json({ ...template, name: body?.name, outdated: 0 }, method === 'POST' ? 201 : 200)
  }
  return { handler, calls }
}

const workbook = (name = 'statement.xlsx', content: BlobPart = 'abc') => new File([content], name)
const body = within(document.body)

describe('Excel templates tab', () => {
  it('lists the templates with their sheets, fields and what readers of the file can see', async () => {
    const drawer = await openConfiguration('Excel templates', templatesApi().handler)
    const sheets = within(await within(drawer).findByRole('list', { name: 'Sheets of Monthly statement' })).getAllByRole('listitem')
    expect(sheets[0]).toHaveTextContent('Statement · one row per item of lines · customer.name, lines[].amount · has notes: people who get the file can read them')
    expect(sheets[1]).toHaveTextContent('Rates · hidden sheet: people who get the file can show it')
    expect(within(drawer).getByText('File 3 · 20 KB · used by 2 workflows, 1 with an older file')).toBeInTheDocument()
  })

  it('adds a workbook, with a key made from its name', async () => {
    const api = templatesApi([])
    const drawer = await openConfiguration('Excel templates', api.handler)
    await userEvent.click(await within(drawer).findByRole('button', { name: 'New Excel template' }))
    const dialog = await body.findByRole('dialog', { name: 'New Excel template' })
    await userEvent.type(within(dialog).getByLabelText('Name'), 'Fee report')
    await userEvent.upload(within(dialog).getByLabelText('Workbook'), workbook())
    await userEvent.click(within(dialog).getByRole('button', { name: 'Save template' }))

    expect(await within(drawer).findByRole('status')).toHaveTextContent('Fee report is saved.')
    expect(api.calls).toEqual([{ method: 'POST', url: '/api/v1/excel-templates', body: { key: 'fee-report', name: 'Fee report', file: btoa('abc') } }])
  })

  it('renames without sending a file, naming the revision it changes', async () => {
    const api = templatesApi()
    const drawer = await openConfiguration('Excel templates', api.handler)
    await userEvent.click(await within(drawer).findByRole('button', { name: 'Edit Monthly statement' }))
    const dialog = await body.findByRole('dialog', { name: 'Edit Monthly statement' })
    expect(within(dialog).getByLabelText('Key')).toBeDisabled()
    await userEvent.type(within(dialog).getByLabelText('Name'), ' 2027')
    await userEvent.click(within(dialog).getByRole('button', { name: 'Save template' }))
    await within(drawer).findByRole('status')
    expect(api.calls).toEqual([{ method: 'PUT', url: '/api/v1/excel-templates/monthly-statement', body: { name: 'Monthly statement 2027', file: null, revision: 3 } }])
  })

  it('lists every problem the server found in the workbook and keeps the form open', async () => {
    const problems = ["Sheet 'Statement', cell C2: use a table.", "Sheet 'Statement', row 9: nothing may stand below the repeating row."]
    const api = templatesApi([template], () => json({ status: 400, title: 'Invalid', code: 'validation', errors: { file: problems } }, 400))
    const drawer = await openConfiguration('Excel templates', api.handler)
    await userEvent.click(await within(drawer).findByRole('button', { name: 'Edit Monthly statement' }))
    const dialog = await body.findByRole('dialog', { name: 'Edit Monthly statement' })
    await userEvent.upload(within(dialog).getByLabelText('New workbook (optional)'), workbook())
    await userEvent.click(within(dialog).getByRole('button', { name: 'Save template' }))
    const alert = await within(dialog).findByRole('alert')
    expect(within(alert).getAllByRole('listitem').map((i) => i.textContent)).toEqual(problems)
    expect(within(dialog).getByRole('button', { name: 'Save template' })).toBeEnabled()
  })

  it('refuses a file over 1 MB before sending it', async () => {
    const api = templatesApi()
    const drawer = await openConfiguration('Excel templates', api.handler)
    await userEvent.click(await within(drawer).findByRole('button', { name: 'Edit Monthly statement' }))
    const dialog = await body.findByRole('dialog', { name: 'Edit Monthly statement' })
    await userEvent.upload(within(dialog).getByLabelText('New workbook (optional)'), workbook('big.xlsx', new Uint8Array(1024 * 1024 + 1)))
    await userEvent.click(within(dialog).getByRole('button', { name: 'Save template' }))
    expect(await within(dialog).findByRole('alert')).toHaveTextContent('larger than 1 MB')
    expect(api.calls).toHaveLength(0)
  })

  it('publishes the workflows on an older file after a confirmation', async () => {
    const api = templatesApi()
    const drawer = await openConfiguration('Excel templates', api.handler)
    await userEvent.click(await within(drawer).findByRole('button', { name: 'Publish 1 workflow with the current Monthly statement' }))
    expect(api.calls).toHaveLength(0)
    const dialog = await body.findByRole('dialog', { name: 'Publish with the current file' })
    await userEvent.click(within(dialog).getByRole('button', { name: 'Publish' }))
    expect(await within(drawer).findByRole('status')).toHaveTextContent('Published again: Statement run (version 5).')
  })

  it('deactivates a template', async () => {
    const api = templatesApi()
    const drawer = await openConfiguration('Excel templates', api.handler)
    await userEvent.click(await within(drawer).findByRole('button', { name: 'Deactivate Monthly statement' }))
    await waitFor(() => expect(api.calls.map((c) => c.url)).toEqual(['/api/v1/excel-templates/monthly-statement/deactivate']))
    expect(await within(drawer).findByRole('status')).toHaveTextContent('Workflows already published with it keep running.')
  })

  it('is read-only for people who are not administrators', async () => {
    setSession({
      mode: 'Development',
      me: { id: 'dev.viewer', name: 'Vera Viewer', roles: ['Viewer'], permissions: { read: true, templateAuthoring: false, workflowAuthoring: false, operate: false, readPayload: false, readAudit: false, administer: false } },
      getToken: async () => 'dev:dev.viewer',
      signOut: () => undefined,
    })
    const drawer = await openConfiguration('Excel templates', templatesApi().handler)
    await within(drawer).findByText('Monthly statement')
    expect(within(drawer).queryByRole('button', { name: /New Excel template|Download|Edit|Deactivate|Publish/ })).not.toBeInTheDocument()
  })
})
