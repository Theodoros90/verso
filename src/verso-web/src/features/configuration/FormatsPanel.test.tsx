import { screen, waitFor, within } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { describe, expect, it } from 'vitest'

import { setSession } from '@/lib/auth'
import { json, openConfiguration } from '@/test/configuration'

const english = {
  key: 'default',
  name: 'English / EUR',
  isDefault: true,
  isActive: true,
  datePattern: 'dd MMM yyyy',
  timePattern: 'HH:mm',
  dateTimePattern: 'dd MMM yyyy HH:mm',
  decimalSeparator: '.',
  thousandsSeparator: ',',
  currencySymbol: '€',
  currencyPosition: 'before',
  currencySpaced: false,
  updatedAt: '2026-12-15T10:00:00Z',
  updatedBy: 'dev.admin',
}

const greek = { ...english, key: 'greek', name: 'Greek / EUR', isDefault: false, datePattern: 'dd/MM/yyyy', decimalSeparator: ',', thousandsSeparator: '.', currencyPosition: 'after', currencySpaced: true }

/** A tiny in-memory format sets API; `onWrite` may answer a POST / PUT instead (e.g. a 400). */
function formatSetsApi(onWrite?: (method: string, url: string, body: Record<string, unknown>) => Response | undefined) {
  let items = [english, greek]
  const writes: { method: string; url: string; body: Record<string, unknown> | null }[] = []
  const handler = (url: string, init?: RequestInit) => {
    if (!url.startsWith('/api/v1/format-sets')) return undefined
    const method = init?.method ?? 'GET'
    if (method === 'GET') return json(items)
    const body = init?.body ? (JSON.parse(String(init.body)) as Record<string, unknown>) : null
    writes.push({ method, url, body })
    const custom = onWrite?.(method, url, body ?? {})
    if (custom) return custom
    if (method === 'POST' && url === '/api/v1/format-sets') {
      const created = { ...english, ...body, isDefault: false, isActive: true }
      items = [...items, created as typeof english]
      return json(created, 201)
    }
    const key = url.split('/')[4]
    if (url.endsWith('/default')) items = items.map((s) => ({ ...s, isDefault: s.key === key }))
    else if (url.endsWith('/deactivate')) items = items.map((s) => (s.key === key ? { ...s, isActive: false } : s))
    else if (url.endsWith('/activate')) items = items.map((s) => (s.key === key ? { ...s, isActive: true } : s))
    else if (method === 'PUT') items = items.map((s) => (s.key === key ? { ...s, ...body } : s))
    return json(items.find((s) => s.key === key))
  }
  return { handler, writes }
}

describe('Formats tab', () => {
  it('lists the formats, marks the default and shows an example of each', async () => {
    const drawer = await openConfiguration('Formats', formatSetsApi().handler)

    const list = await within(drawer).findByRole('list', { name: 'Formats' })
    const items = within(list).getAllByRole('listitem')
    expect(items).toHaveLength(2)
    expect(items[0]).toHaveTextContent('English / EUR')
    expect(items[0]).toHaveTextContent('Default')
    expect(items[0]).toHaveTextContent('02 Nov 2026 · €1,234.50')
    expect(items[1]).toHaveTextContent('Greek / EUR')
    expect(items[1]).toHaveTextContent('02/11/2026 · 1.234,50 €')
  })

  it('adds a format, suggesting the key from the name, and the examples follow the edits', async () => {
    const api = formatSetsApi()
    const drawer = await openConfiguration('Formats', api.handler)
    await within(drawer).findByRole('list', { name: 'Formats' })

    await userEvent.click(within(drawer).getByRole('button', { name: /New format/ }))
    const dialog = await screen.findByRole('dialog', { name: 'New format' })
    await userEvent.type(within(dialog).getByLabelText('Name'), 'US / USD')
    expect(within(dialog).getByLabelText('Key')).toHaveValue('us-usd')

    const date = within(dialog).getByLabelText('Date')
    await userEvent.clear(date)
    await userEvent.type(date, 'MM/dd/yyyy')
    expect(within(within(dialog).getByRole('list', { name: 'Examples' })).getByText('11/02/2026')).toBeInTheDocument()
    const symbol = within(dialog).getByLabelText('Currency symbol')
    await userEvent.clear(symbol)
    await userEvent.type(symbol, '$')
    await userEvent.click(within(dialog).getByRole('button', { name: 'Save format' }))

    await waitFor(() => expect(api.writes).toHaveLength(1))
    expect(api.writes[0]).toMatchObject({ method: 'POST', body: { key: 'us-usd', name: 'US / USD', datePattern: 'MM/dd/yyyy', currencySymbol: '$' } })
    expect(await within(drawer).findByText('US / USD')).toBeInTheDocument()
    expect(within(drawer).getByRole('status')).toHaveTextContent('US / USD is saved')
  })

  it('edits a format without letting the key change', async () => {
    const api = formatSetsApi()
    const drawer = await openConfiguration('Formats', api.handler)
    await userEvent.click(await within(drawer).findByRole('button', { name: 'Edit Greek / EUR' }))
    const dialog = await screen.findByRole('dialog', { name: 'Edit Greek / EUR' })
    expect(within(dialog).getByLabelText('Key')).toBeDisabled()

    await userEvent.selectOptions(within(dialog).getByLabelText('Currency symbol position'), 'before')
    await userEvent.click(within(dialog).getByRole('button', { name: 'Save format' }))

    await waitFor(() => expect(api.writes).toHaveLength(1))
    expect(api.writes[0]).toMatchObject({ method: 'PUT', url: '/api/v1/format-sets/greek', body: { currencyPosition: 'before', name: 'Greek / EUR' } })
  })

  it('makes another format the default and deactivates one', async () => {
    const api = formatSetsApi()
    const drawer = await openConfiguration('Formats', api.handler)

    await userEvent.click(await within(drawer).findByRole('button', { name: 'Make Greek / EUR the default' }))
    expect(await within(drawer).findByRole('status')).toHaveTextContent('Greek / EUR is the default')
    // The default can't be deactivated or made default again, the old default now can be.
    await waitFor(() => expect(within(drawer).queryByRole('button', { name: 'Deactivate Greek / EUR' })).not.toBeInTheDocument())

    await userEvent.click(await within(drawer).findByRole('button', { name: 'Deactivate English / EUR' }))
    await waitFor(() => expect(api.writes.map((w) => w.url)).toEqual(['/api/v1/format-sets/greek/default', '/api/v1/format-sets/default/deactivate']))
    expect(await within(drawer).findByText('Inactive')).toBeInTheDocument()
  })

  it('shows the server field errors', async () => {
    const api = formatSetsApi((method) =>
      method === 'PUT' ? json({ title: 'Validation', status: 400, errors: { datePattern: ["'QQ' can't be used here."] } }, 400) : undefined,
    )
    const drawer = await openConfiguration('Formats', api.handler)
    await userEvent.click(await within(drawer).findByRole('button', { name: 'Edit Greek / EUR' }))
    const dialog = await screen.findByRole('dialog', { name: 'Edit Greek / EUR' })

    await userEvent.click(within(dialog).getByRole('button', { name: 'Save format' }))

    expect(await within(dialog).findByText("'QQ' can't be used here.")).toBeInTheDocument()
    expect(within(dialog).getByLabelText('Date')).toHaveAttribute('aria-invalid', 'true')
  })

  it('is read-only for people who are not administrators', async () => {
    setSession({
      mode: 'Development',
      me: { id: 'dev.viewer', name: 'Vera Viewer', roles: ['Viewer'], permissions: { read: true, templateAuthoring: false, workflowAuthoring: false, operate: false, readPayload: false, readAudit: false, administer: false } },
      getToken: async () => 'dev:dev.viewer',
      signOut: () => undefined,
    })
    const drawer = await openConfiguration('Formats', formatSetsApi().handler)

    await within(drawer).findByRole('list', { name: 'Formats' })
    expect(within(drawer).queryByRole('button', { name: /New format/ })).not.toBeInTheDocument()
    expect(within(drawer).queryByRole('button', { name: /^Edit / })).not.toBeInTheDocument()
    expect(within(drawer).getByText('Only administrators can change the formats.')).toBeInTheDocument()
  })
})
