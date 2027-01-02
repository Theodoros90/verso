import { screen, waitFor, within } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { describe, expect, it } from 'vitest'

import type { AzureBlobConnectionDto } from '@/lib/api/generated'
import { json, openConfiguration } from '@/test/configuration'

import { blankAzureBlob, azureBlobBody, validateAzureBlob } from './AzureBlobFields'

const TENANT = '11111111-2222-3333-4444-555555555555'
const CLIENT = '66666666-7777-8888-9999-000000000000'
const LOANS = 'loan-documents'

const connection = (over: Partial<AzureBlobConnectionDto> = {}): AzureBlobConnectionDto => ({
  id: 's-1',
  key: 'bank-files',
  name: 'Bank files',
  tenantId: TENANT,
  clientId: CLIENT,
  account: 'bankdocuments',
  containers: [LOANS, 'card-letters'],
  timeoutSeconds: 30,
  isActive: true,
  hasClientSecret: true,
  allowReading: false,
  updatedAt: '2026-12-30T10:00:00Z',
  updatedBy: 'dev.admin',
  ...over,
})

/** A tiny in-memory Azure Blob connections API that remembers what it was sent. */
function azureBlobApi(initial: AzureBlobConnectionDto[], outcome: Record<string, unknown> = {}) {
  const items = [...initial]
  const bodies: Record<string, unknown>[] = []
  const handler = (url: string, init?: RequestInit) => {
    if (!url.startsWith('/api/v1/azure-blob-connections')) return undefined
    const method = init?.method ?? 'GET'
    const test = { id: 't1', connectionKey: 'bank-files', status: 'Queued', code: null, message: null, containers: [], requestedAt: '2026-12-30T10:00:00Z', completedAt: null }
    if (method === 'GET' && url.includes('/tests/')) return json({ ...test, ...outcome })
    if (method === 'GET') return json(items)
    if (method === 'POST' && url.endsWith('/tests')) return json(test, 202)
    const body = JSON.parse(String(init!.body)) as Record<string, unknown>
    bodies.push(body)
    if (method === 'POST') {
      const created = connection({ id: `s-${items.length + 1}`, key: String(body.key), name: String(body.name) })
      items.push(created)
      return json(created, 201)
    }
    return json(items.find((x) => url.includes(x.id))!)
  }
  return { handler, bodies }
}

const valid = { ...blankAzureBlob, key: 'ok-key', tenantId: TENANT, clientId: CLIENT, account: 'bankdocuments', containers: LOANS }

describe('azureBlobBody and validateAzureBlob', () => {
  it('splits the containers, sends null for an empty secret and leaves the switch to the server when untouched', () => {
    expect(azureBlobBody({ ...valid, containers: ` ${LOANS} \n\n`, readingTouched: false }, ' Name ')).toMatchObject({ name: 'Name', account: 'bankdocuments', containers: [LOANS], clientSecret: null, allowReading: null })
  })

  it('checks the ids, the containers and the timeout', () => {
    expect(validateAzureBlob(valid, 'n', false)).toEqual({})
    expect(Object.keys(validateAzureBlob({ ...valid, tenantId: 'x', clientId: '', account: 'https://x', containers: '', timeoutSeconds: '0' }, 'n', false)).sort()).toEqual(['account', 'clientId', 'containers', 'tenantId', 'timeoutSeconds'])
    expect(validateAzureBlob({ ...valid, containers: `${LOANS}\nLoan--Documents` }, 'n', false).containers).toMatch(/^Line 2 /)
  })
})

describe('Azure Blob connections (in the Connections tab)', () => {
  it('shows a real connection as a card in Data sources, never the secret', async () => {
    const drawer = await openConfiguration('Connections', azureBlobApi([connection({ allowReading: true })]).handler)
    const card = (await within(drawer).findByRole('heading', { name: 'Bank files' })).closest('li')!
    expect(card.closest('section')).toHaveAccessibleName('Data sources')
    expect(within(card).getByText('Ready')).toBeInTheDocument()
    expect(within(card).getByText('Reading on')).toBeInTheDocument()
    expect(within(card).getByText(`${LOANS} and 1 more`)).toBeInTheDocument()
    expect(drawer.querySelectorAll('input[type=password]')).toHaveLength(0)
  })

  it('creates a connection, sending the typed secret once and never showing it again', async () => {
    const api = azureBlobApi([])
    const drawer = await openConfiguration('Connections', api.handler)
    await userEvent.click(await within(drawer).findByRole('button', { name: 'New connection' }))
    const dialog = screen.getByRole('dialog', { name: 'New connection' })
    await userEvent.selectOptions(within(dialog).getByLabelText('Authentication'), 'Azure Blob Storage')
    expect(within(dialog).getByLabelText('Group')).toHaveValue('Data sources')
    const fill = async (label: string, text: string) => {
      await userEvent.click(within(dialog).getByLabelText(label))
      await userEvent.paste(text)
    }
    await fill('Name', 'Loan files')
    await fill('Directory (tenant) id', TENANT)
    await fill('Application (client) id', CLIENT)
    await fill('Client secret', 'secret-not-real')
    await fill('Storage account', 'bankdocuments')
    await fill('Containers', LOANS)
    await fill('Connection key', 'loan-files')
    await userEvent.click(within(dialog).getByRole('button', { name: 'Create connection' }))

    expect(await within(drawer).findByText(/Azure Blob connection “Loan files” created/)).toBeInTheDocument()
    expect(api.bodies).toEqual([
      { key: 'loan-files', name: 'Loan files', tenantId: TENANT, clientId: CLIENT, account: 'bankdocuments', containers: [LOANS], timeoutSeconds: 30, clientSecret: 'secret-not-real', clearClientSecret: false, allowReading: false },
    ])
    expect(document.body.textContent).not.toContain('secret-not-real')
  }, 15000)

  it('asks before allowing workflows to read, with the safe choice focused, and sends the changed switch', async () => {
    const api = azureBlobApi([connection()])
    const drawer = await openConfiguration('Connections', api.handler)
    await userEvent.click(await within(drawer).findByRole('button', { name: 'Configure Bank files' }))
    const dialog = screen.getByRole('dialog', { name: 'Bank files' })
    await userEvent.click(within(dialog).getByRole('switch', { name: 'Allow workflows to read' }))
    const confirm = within(dialog).getByRole('group', { name: 'Confirm reading' })
    expect(within(confirm).getByRole('button', { name: 'Keep reading off' })).toHaveFocus()
    await userEvent.click(within(confirm).getByRole('button', { name: 'Allow reading' }))
    await userEvent.click(within(dialog).getByRole('button', { name: 'Save settings' }))
    await waitFor(() => expect(api.bodies).toHaveLength(1))
    expect(api.bodies[0]).toMatchObject({ allowReading: true, clientSecret: null })
  })

  it('shows the result of a test for each container', async () => {
    const drawer = await openConfiguration('Connections', azureBlobApi([connection()], {
      status: 'Failed',
      code: 'azureblob.access_denied',
      message: 'At least one container could not be read.',
      containers: [
        { container: LOANS, ok: true, code: null, message: null },
        { container: 'card-letters', ok: false, code: 'azureblob.access_denied', message: 'No access to this container.' },
      ],
    }).handler)
    await userEvent.click(await within(drawer).findByRole('button', { name: 'Configure Bank files' }))
    const dialog = screen.getByRole('dialog', { name: 'Bank files' })
    await userEvent.click(within(dialog).getByRole('button', { name: 'Test connection' }))
    const containers = await within(dialog).findByRole('list', { name: 'Containers tested' }, { timeout: 4000 })
    expect(within(containers).getByText('Can be read')).toBeInTheDocument()
    expect(within(containers).getByText('No access to this container.')).toBeInTheDocument()
    expect(within(dialog).getByText('azureblob.access_denied')).toBeInTheDocument()
  })
})
