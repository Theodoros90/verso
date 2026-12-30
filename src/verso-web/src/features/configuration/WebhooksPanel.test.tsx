import { within } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { describe, expect, it } from 'vitest'

import { setSession } from '@/lib/auth'
import { json, openConfiguration } from '@/test/configuration'

const webhook = {
  key: 'monitoring',
  name: 'Monitoring',
  connection: 'ops',
  path: '/verso',
  events: ['run.failed', 'run.waiting'],
  allWorkflows: true,
  workflows: [] as { id: string; key: string; name: string }[],
  isActive: true,
  previousSecretUntil: null as string | null,
  lastDeliveredAt: null as string | null,
  failuresInRow: 0,
  problem: null as string | null,
  pending: 0,
  givenUp: 0,
  updatedAt: '2026-12-27T10:00:00Z',
  updatedBy: 'dev.admin',
}
const SECRET = 'whsec_c3ludGhldGljLXRlc3Qtc2VjcmV0'
const delivery = {
  id: 'd1', event: 'run.failed', executionId: '01981111-2222-7333-8444-555566667777', workflowKey: 'invoice-standard', state: 'GivenUp', attempts: 8,
  createdAt: '2026-12-27T10:00:00Z', nextAttemptAt: null, completedAt: '2026-12-29T07:00:00Z', httpStatus: 503, code: 'api.server_error',
  problem: 'The receiver reported an error on its side (an HTTP 5xx answer).', durationMs: 40,
}

/** A small stand-in for the API that records the changes asked of it. `refuse` answers the next save. */
function webhooksApi(items: unknown[] = [webhook], refuse?: () => Response) {
  const calls: { method: string; url: string; body?: unknown }[] = []
  const handler = (url: string, init?: RequestInit) => {
    if (url === '/api/v1/api-connection-options')
      return json([{ key: 'ops', name: 'Operations', host: 'ops.example', allowsSending: true, allowsModifying: false, allowsReading: false }])
    if (url.startsWith('/api/v1/workflows?')) return json({ items: [{ id: 'f1', name: 'Invoices' }, { id: 'f2', name: 'Statements' }], page: 1, pageSize: 100, total: 2 })
    if (!url.startsWith('/api/v1/webhooks')) return undefined
    const method = init?.method ?? 'GET'
    if (url.includes('/deliveries?')) return json({ items: [delivery], page: 1, pageSize: 25, total: 1 })
    if (method === 'GET') return json(items)
    calls.push({ method, url, body: init?.body ? JSON.parse(String(init.body)) : undefined })
    if (url.endsWith('/secret')) return json({ webhook, secret: SECRET })
    if (method === 'POST' && url === '/api/v1/webhooks') return refuse?.() ?? json({ webhook, secret: SECRET }, 201)
    return json(webhook)
  }
  return { handler, calls }
}

const dialog = (name: string) => within(document.body).findByRole('dialog', { name })

describe('Webhooks tab', () => {
  it('adds a webhook for chosen workflows and shows its secret once', async () => {
    const api = webhooksApi([])
    const drawer = await openConfiguration('Webhooks', api.handler)
    await userEvent.click(await within(drawer).findByRole('button', { name: 'New webhook' }))
    const form = await dialog('New webhook')
    await userEvent.type(within(form).getByLabelText('Name'), 'Ops desk')
    await within(form).findByRole('option', { name: 'Operations (ops.example)' })
    await userEvent.selectOptions(within(form).getByLabelText('API connection'), 'ops')
    await userEvent.type(within(form).getByLabelText('Path'), 'verso')
    await userEvent.click(within(form).getByRole('checkbox', { name: 'A run was rejected' }))
    await userEvent.click(within(form).getByText('Chosen workflows'))
    await userEvent.click(await within(form).findByRole('checkbox', { name: 'Statements' }))
    await userEvent.click(within(form).getByRole('button', { name: 'Save webhook' }))

    const shown = await dialog('Signing secret')
    expect(within(shown).getByLabelText('Secret')).toHaveValue(SECRET)
    expect(api.calls).toEqual([
      {
        method: 'POST',
        url: '/api/v1/webhooks',
        body: { key: 'ops-desk', name: 'Ops desk', connection: 'ops', path: '/verso', events: ['run.failed', 'run.rejected'], workflowIds: ['f2'] },
      },
    ])
    await userEvent.click(within(shown).getByRole('button', { name: 'I have saved it' }))
    expect(within(document.body).queryByDisplayValue(SECRET)).not.toBeInTheDocument()
  })

  it('shows what the server refuses next to its field', async () => {
    const refuse = () => json({ title: 'Invalid', status: 400, code: 'validation', errors: { connection: ['Choose an active API connection.'] } }, 400)
    const drawer = await openConfiguration('Webhooks', webhooksApi([], refuse).handler)
    await userEvent.click(await within(drawer).findByRole('button', { name: 'New webhook' }))
    const form = await dialog('New webhook')
    await userEvent.click(within(form).getByRole('button', { name: 'Save webhook' }))
    expect(await within(form).findByText('Choose an active API connection.')).toBeInTheDocument()
  })

  it('says when a webhook is failing, has given up messages or still uses an old secret', async () => {
    const failing = { ...webhook, failuresInRow: 3, problem: 'The receiver could not be reached.', givenUp: 2, pending: 4, previousSecretUntil: '2026-12-28T10:00:00Z' }
    const api = webhooksApi([failing])
    const drawer = await openConfiguration('Webhooks', api.handler)
    const list = await within(drawer).findByRole('list', { name: 'Webhooks' })
    expect(within(list).getByText('Failing')).toBeInTheDocument()
    expect(within(list).getByText('The receiver could not be reached.')).toBeInTheDocument()
    expect(within(list).getByText(/2 messages were given up/)).toBeInTheDocument()
    expect(within(list).getByText(/4 waiting/)).toBeInTheDocument()
    await userEvent.click(within(list).getByRole('button', { name: 'End the old secret of Monitoring now' }))
    expect(api.calls.map((c) => c.url)).toEqual(['/api/v1/webhooks/monitoring/secret/end-previous'])
  })

  it('sends a test, switches off, and replaces the secret after a confirmation', async () => {
    const api = webhooksApi()
    const drawer = await openConfiguration('Webhooks', api.handler)
    await userEvent.click(await within(drawer).findByRole('button', { name: 'Send test to Monitoring' }))
    expect(await within(drawer).findByRole('status')).toHaveTextContent('A test message for Monitoring is on its way.')
    await userEvent.click(within(drawer).getByRole('button', { name: 'Switch off Monitoring' }))
    expect(await within(drawer).findByText(/Monitoring is switched off/)).toBeInTheDocument()
    await userEvent.click(within(drawer).getByRole('button', { name: 'Replace secret of Monitoring' }))
    await userEvent.click(within(await dialog('Replace the signing secret')).getByRole('button', { name: 'Replace secret' }))
    expect(within(await dialog('New signing secret')).getByLabelText('Secret')).toHaveValue(SECRET)
    expect(api.calls.map((c) => c.url)).toEqual(['/api/v1/webhooks/monitoring/test', '/api/v1/webhooks/monitoring/deactivate', '/api/v1/webhooks/monitoring/secret'])
  })

  it('lists the deliveries and sends one again', async () => {
    const api = webhooksApi()
    const drawer = await openConfiguration('Webhooks', api.handler)
    await userEvent.click(await within(drawer).findByRole('button', { name: 'Deliveries of Monitoring' }))
    const shown = await dialog('Deliveries of Monitoring')
    const list = await within(shown).findByRole('list', { name: 'Deliveries' })
    expect(within(list).getByText('Given up')).toBeInTheDocument()
    expect(within(list).getByText(/8 attempts · HTTP 503/)).toBeInTheDocument()
    await userEvent.click(within(list).getByRole('button', { name: /^Send again/ }))
    expect(api.calls).toEqual([{ method: 'POST', url: '/api/v1/webhooks/monitoring/deliveries/d1/resend', body: undefined }])
  })

  it('is for administrators only', async () => {
    setSession({
      mode: 'Development',
      me: { id: 'dev.viewer', name: 'Vera Viewer', roles: ['Viewer'], permissions: { read: true, templateAuthoring: false, workflowAuthoring: false, operate: false, readPayload: false, readAudit: false, administer: false } },
      getToken: async () => 'dev:dev.viewer',
      signOut: () => undefined,
    })
    const drawer = await openConfiguration('Webhooks', webhooksApi().handler)
    expect(within(drawer).getByText('Webhooks are managed by an administrator.')).toBeInTheDocument()
  })
})
