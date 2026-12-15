import { waitFor, within } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { describe, expect, it } from 'vitest'

import { setSession } from '@/lib/auth'
import { json, openConfiguration } from '@/test/configuration'

const defaults = {
  datePattern: 'dd MMM yyyy',
  timePattern: 'HH:mm',
  dateTimePattern: 'dd MMM yyyy HH:mm',
  decimalSeparator: '.',
  thousandsSeparator: ',',
  currencySymbol: '€',
  currencyPosition: 'before',
  currencySpaced: false,
  updatedAt: null,
}

/** A tiny in-memory format settings API; `onPut` may answer instead (e.g. a 400). */
function formatsApi(onPut?: (body: Record<string, unknown>) => Response | undefined) {
  let current: Record<string, unknown> = { ...defaults }
  const puts: Record<string, unknown>[] = []
  const handler = (url: string, init?: RequestInit) => {
    if (!url.startsWith('/api/v1/format-settings')) return undefined
    if ((init?.method ?? 'GET') === 'GET') return json(current)
    const body = JSON.parse(String(init!.body)) as Record<string, unknown>
    puts.push(body)
    const custom = onPut?.(body)
    if (custom) return custom
    current = { ...body, updatedAt: '2026-12-15T10:00:00Z' }
    return json(current)
  }
  return { handler, puts }
}


describe('Formats tab', () => {
  it('shows the settings with examples, and the examples follow edits', async () => {
    const drawer = await openConfiguration('Formats', formatsApi().handler)

    expect(await within(drawer).findByLabelText('Date')).toHaveValue('dd MMM yyyy')
    const examples = within(drawer).getByRole('list', { name: 'Examples' })
    expect(within(examples).getByText('02 Nov 2026')).toBeInTheDocument()
    expect(within(examples).getByText('€1,234.50')).toBeInTheDocument()

    const date = within(drawer).getByLabelText('Date')
    await userEvent.clear(date)
    await userEvent.type(date, 'dd/MM/yyyy')
    expect(within(examples).getByText('02/11/2026')).toBeInTheDocument()
  })

  it('saves the settings', async () => {
    const api = formatsApi()
    const drawer = await openConfiguration('Formats', api.handler)
    await within(drawer).findByLabelText('Date')

    await userEvent.selectOptions(within(drawer).getByLabelText('Decimal separator'), ',')
    await userEvent.selectOptions(within(drawer).getByLabelText('Thousands separator'), '.')
    await userEvent.selectOptions(within(drawer).getByLabelText('Currency symbol position'), 'after')
    await userEvent.click(within(drawer).getByRole('button', { name: 'Save formats' }))

    await waitFor(() => expect(api.puts).toHaveLength(1))
    expect(api.puts[0]).toMatchObject({ decimalSeparator: ',', thousandsSeparator: '.', currencyPosition: 'after', datePattern: 'dd MMM yyyy' })
    expect(await within(drawer).findByRole('status')).toHaveTextContent('Saved')
  })

  it('shows the server field errors', async () => {
    const api = formatsApi(() => json({ title: 'Validation', status: 400, errors: { datePattern: ["'QQ' can't be used here."] } }, 400))
    const drawer = await openConfiguration('Formats', api.handler)
    await within(drawer).findByLabelText('Date')

    await userEvent.click(within(drawer).getByRole('button', { name: 'Save formats' }))

    expect(await within(drawer).findByText("'QQ' can't be used here.")).toBeInTheDocument()
    expect(within(drawer).getByLabelText('Date')).toHaveAttribute('aria-invalid', 'true')
  })

  it('is read-only for people who are not administrators', async () => {
    setSession({
      mode: 'Development',
      me: { id: 'dev.viewer', name: 'Vera Viewer', roles: ['Viewer'], permissions: { read: true, templateAuthoring: false, workflowAuthoring: false, operate: false, readPayload: false, readAudit: false, administer: false } },
      getToken: async () => 'dev:dev.viewer',
      signOut: () => undefined,
    })
    const drawer = await openConfiguration('Formats', formatsApi().handler)

    expect(await within(drawer).findByLabelText('Date')).toBeDisabled()
    expect(within(drawer).queryByRole('button', { name: 'Save formats' })).not.toBeInTheDocument()
  })
})
