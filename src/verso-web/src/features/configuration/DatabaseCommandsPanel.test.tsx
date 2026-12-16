import { within } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { describe, expect, it } from 'vitest'

import { setSession } from '@/lib/auth'
import { json, openConfiguration } from '@/test/configuration'

const command = {
  key: 'customer-by-id',
  name: 'Customer by id',
  description: 'Name and IBAN of one customer',
  connection: 'core-db',
  kind: 'query',
  text: 'SELECT name, iban FROM customers WHERE id = @customerId',
  parameters: ['customerId'],
  maxRows: 1,
  timeoutSeconds: 15,
  isActive: true,
  revision: 2,
  updatedAt: '2026-12-16T10:00:00Z',
  updatedBy: 'dev.admin',
  workflows: 3,
  outdated: 2,
}

/** A small stand-in for the API that records the changes asked of it. `refuse` answers the next save. */
function commandsApi(items: unknown[] = [command], refuse?: () => Response) {
  const calls: { method: string; url: string; body?: Record<string, unknown> }[] = []
  const handler = (url: string, init?: RequestInit) => {
    if (url === '/api/v1/database-connection-options')
      return json([{ key: 'core-db', name: 'Core DB', provider: 'SqlServer', allowsWrites: false, allowsProcedures: true }])
    if (!url.startsWith('/api/v1/database-commands')) return undefined
    const method = init?.method ?? 'GET'
    if (method === 'GET') return json(items)
    const body = init?.body ? (JSON.parse(String(init.body)) as Record<string, unknown>) : undefined
    calls.push({ method, url, body })
    if (url.endsWith('/republish'))
      return json({ revision: 2, workflows: [{ workflowId: 'w1', key: 'a', name: 'Invoice run', versionNumber: 5 }], skipped: [{ workflowId: 'w2', key: 'b', name: 'Statement run' }] })
    if (url.endsWith('activate')) return json({ ...command, isActive: url.endsWith('/activate') })
    return refuse?.() ?? json({ ...command, ...body, outdated: 0 }, method === 'POST' ? 201 : 200)
  }
  return { handler, calls }
}

describe('Database commands tab', () => {
  it('lists the commands with what they run, need and where they are used', async () => {
    const drawer = await openConfiguration('Database commands', commandsApi().handler)
    const list = await within(drawer).findByRole('list', { name: 'Database commands' })
    expect(within(list).getByText(command.text)).toBeInTheDocument()
    expect(within(list).getByText('Query on core-db · needs customerId · used by 3 workflows, 2 with an older copy')).toBeInTheDocument()
  })

  it('adds a query, with a key made from its name', async () => {
    const api = commandsApi([])
    const drawer = await openConfiguration('Database commands', api.handler)
    await userEvent.click(await within(drawer).findByRole('button', { name: 'New command' }))
    const dialog = await within(document.body).findByRole('dialog', { name: 'New database command' })
    await userEvent.type(within(dialog).getByLabelText('Name'), 'Rates today')
    await within(dialog).findByRole('option', { name: 'Core DB (SQL Server)' })
    await userEvent.selectOptions(within(dialog).getByLabelText('Database connection'), 'core-db')
    await userEvent.type(within(dialog).getByLabelText('SQL (one SELECT)'), 'SELECT usd FROM rates')
    await userEvent.click(within(dialog).getByRole('button', { name: 'Save command' }))

    expect(await within(drawer).findByRole('status')).toHaveTextContent('Rates today is saved.')
    expect(api.calls).toEqual([
      {
        method: 'POST',
        url: '/api/v1/database-commands',
        body: {
          key: 'rates-today', name: 'Rates today', description: '', connection: 'core-db', kind: 'query', text: 'SELECT usd FROM rates', parameters: null,
          maxRows: 1, timeoutSeconds: 15, revision: null,
        },
      },
    ])
  })

  it('saves a stored procedure with its parameter names and the revision it replaces', async () => {
    const api = commandsApi()
    const drawer = await openConfiguration('Database commands', api.handler)
    await userEvent.click(await within(drawer).findByRole('button', { name: 'Edit Customer by id' }))
    const dialog = await within(document.body).findByRole('dialog', { name: 'Edit Customer by id' })
    expect(within(dialog).getByLabelText('Key')).toBeDisabled()
    await userEvent.click(within(dialog).getByRole('radio', { name: 'Stored procedure' }))
    await userEvent.type(within(dialog).getByLabelText('Procedure'), 'dbo.GetCustomer')
    await userEvent.type(within(dialog).getByLabelText('Parameters'), 'id, branch')
    await userEvent.click(within(dialog).getByRole('button', { name: 'Save command' }))

    await within(drawer).findByRole('status')
    expect(api.calls[0]).toMatchObject({
      method: 'PUT', url: '/api/v1/database-commands/customer-by-id', body: { kind: 'procedure', text: 'dbo.GetCustomer', parameters: ['id', 'branch'], revision: 2 },
    })
  })

  it('shows what the server refused next to the field and keeps the form open', async () => {
    const api = commandsApi([command], () => json({ status: 400, title: 'Invalid', code: 'validation', errors: { text: ['Only one SELECT statement is allowed.'] } }, 400))
    const drawer = await openConfiguration('Database commands', api.handler)
    await userEvent.click(await within(drawer).findByRole('button', { name: 'Edit Customer by id' }))
    const dialog = await within(document.body).findByRole('dialog', { name: 'Edit Customer by id' })
    await userEvent.click(within(dialog).getByRole('button', { name: 'Save command' }))
    expect(await within(dialog).findByText('Only one SELECT statement is allowed.')).toBeInTheDocument()
    expect(within(dialog).getByRole('button', { name: 'Save command' })).toBeEnabled()
  })

  it('publishes the workflows on an older copy after a confirmation, and names the ones left out', async () => {
    const api = commandsApi()
    const drawer = await openConfiguration('Database commands', api.handler)
    await userEvent.click(await within(drawer).findByRole('button', { name: 'Publish 2 workflows with the current Customer by id' }))
    expect(api.calls).toHaveLength(0)
    const dialog = await within(document.body).findByRole('dialog', { name: 'Publish with the current command' })
    await userEvent.click(within(dialog).getByRole('button', { name: 'Publish' }))
    const status = await within(drawer).findByRole('status')
    expect(status).toHaveTextContent('Invoice run (version 5)')
    expect(status).toHaveTextContent('Statement run')
  })

  it('is read-only for people who are not administrators', async () => {
    setSession({
      mode: 'Development',
      me: { id: 'dev.viewer', name: 'Vera Viewer', roles: ['Viewer'], permissions: { read: true, templateAuthoring: false, workflowAuthoring: false, operate: false, readPayload: false, readAudit: false, administer: false } },
      getToken: async () => 'dev:dev.viewer',
      signOut: () => undefined,
    })
    const drawer = await openConfiguration('Database commands', commandsApi().handler)
    await within(drawer).findByText('Customer by id')
    expect(within(drawer).queryByRole('button', { name: /New command|Edit|Deactivate|Publish/ })).not.toBeInTheDocument()
  })
})
