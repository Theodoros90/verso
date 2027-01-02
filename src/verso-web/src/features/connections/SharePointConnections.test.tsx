import { screen, waitFor, within } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { describe, expect, it } from 'vitest'

import type { SharePointConnectionDto } from '@/lib/api/generated'
import { json, openConfiguration } from '@/test/configuration'

import { blankSharePoint, sharePointBody, validateSharePoint } from './SharePointFields'

const TENANT = '11111111-2222-3333-4444-555555555555'
const CLIENT = '66666666-7777-8888-9999-000000000000'
const LOANS = 'https://bank.sharepoint.com/sites/Loans'

const connection = (over: Partial<SharePointConnectionDto> = {}): SharePointConnectionDto => ({
  id: 's-1',
  key: 'bank-files',
  name: 'Bank files',
  tenantId: TENANT,
  clientId: CLIENT,
  sites: [LOANS, 'https://bank.sharepoint.com/sites/Cards'],
  timeoutSeconds: 30,
  isActive: true,
  hasClientSecret: true,
  allowReading: false,
  updatedAt: '2026-12-30T10:00:00Z',
  updatedBy: 'dev.admin',
  ...over,
})

/** A tiny in-memory SharePoint connections API that remembers what it was sent. */
function sharePointApi(initial: SharePointConnectionDto[], outcome: Record<string, unknown> = {}) {
  const items = [...initial]
  const bodies: Record<string, unknown>[] = []
  const handler = (url: string, init?: RequestInit) => {
    if (!url.startsWith('/api/v1/sharepoint-connections')) return undefined
    const method = init?.method ?? 'GET'
    const test = { id: 't1', connectionKey: 'bank-files', status: 'Queued', code: null, message: null, sites: [], requestedAt: '2026-12-30T10:00:00Z', completedAt: null }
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

const valid = { ...blankSharePoint, key: 'ok-key', tenantId: TENANT, clientId: CLIENT, sites: LOANS }

describe('sharePointBody and validateSharePoint', () => {
  it('splits the sites, sends null for an empty secret and leaves the switch to the server when untouched', () => {
    expect(sharePointBody({ ...valid, sites: ` ${LOANS} \n\n`, readingTouched: false }, ' Name ')).toMatchObject({ name: 'Name', sites: [LOANS], clientSecret: null, allowReading: null })
  })

  it('checks the ids, the sites and the timeout', () => {
    expect(validateSharePoint(valid, 'n', false)).toEqual({})
    expect(Object.keys(validateSharePoint({ ...valid, tenantId: 'x', clientId: '', sites: '', timeoutSeconds: '0' }, 'n', false)).sort()).toEqual(['clientId', 'sites', 'tenantId', 'timeoutSeconds'])
    expect(validateSharePoint({ ...valid, sites: `${LOANS}\nhttps://bank.example.test/sites/Loans` }, 'n', false).sites).toMatch(/^Line 2 /)
  })
})

describe('SharePoint connections (in the Connections tab)', () => {
  it('shows a real connection as a card in Data sources, never the secret', async () => {
    const drawer = await openConfiguration('Connections', sharePointApi([connection({ allowReading: true })]).handler)
    const card = (await within(drawer).findByRole('heading', { name: 'Bank files' })).closest('li')!
    expect(card.closest('section')).toHaveAccessibleName('Data sources')
    expect(within(card).getByText('Ready')).toBeInTheDocument()
    expect(within(card).getByText('Reading on')).toBeInTheDocument()
    expect(within(card).getByText(`${LOANS} and 1 more`)).toBeInTheDocument()
    expect(drawer.querySelectorAll('input[type=password]')).toHaveLength(0)
  })

  it('creates a connection, sending the typed secret once and never showing it again', async () => {
    const api = sharePointApi([])
    const drawer = await openConfiguration('Connections', api.handler)
    await userEvent.click(await within(drawer).findByRole('button', { name: 'New connection' }))
    const dialog = screen.getByRole('dialog', { name: 'New connection' })
    await userEvent.selectOptions(within(dialog).getByLabelText('Authentication'), 'SharePoint Online')
    expect(within(dialog).getByLabelText('Group')).toHaveValue('Data sources')
    const fill = async (label: string, text: string) => {
      await userEvent.click(within(dialog).getByLabelText(label))
      await userEvent.paste(text)
    }
    await fill('Name', 'Loan files')
    await fill('Directory (tenant) id', TENANT)
    await fill('Application (client) id', CLIENT)
    await fill('Client secret', 'secret-not-real')
    await fill('Sites', LOANS)
    await fill('Connection key', 'loan-files')
    await userEvent.click(within(dialog).getByRole('button', { name: 'Create connection' }))

    expect(await within(drawer).findByText(/SharePoint connection “Loan files” created/)).toBeInTheDocument()
    expect(api.bodies).toEqual([
      { key: 'loan-files', name: 'Loan files', tenantId: TENANT, clientId: CLIENT, sites: [LOANS], timeoutSeconds: 30, clientSecret: 'secret-not-real', clearClientSecret: false, allowReading: false },
    ])
    expect(document.body.textContent).not.toContain('secret-not-real')
  }, 15000)

  it('asks before allowing workflows to read, with the safe choice focused, and sends the changed switch', async () => {
    const api = sharePointApi([connection()])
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

  it('shows the result of a test for each site', async () => {
    const drawer = await openConfiguration('Connections', sharePointApi([connection()], {
      status: 'Failed',
      code: 'sharepoint.access_denied',
      message: 'At least one site could not be read.',
      sites: [
        { site: LOANS, ok: true, code: null, message: null, name: 'Loans', libraries: 1, lists: 4 },
        { site: 'https://bank.sharepoint.com/sites/Cards', ok: false, code: 'sharepoint.access_denied', message: 'No access to this site.', name: null, libraries: null, lists: null },
      ],
    }).handler)
    await userEvent.click(await within(drawer).findByRole('button', { name: 'Configure Bank files' }))
    const dialog = screen.getByRole('dialog', { name: 'Bank files' })
    await userEvent.click(within(dialog).getByRole('button', { name: 'Test connection' }))
    const sites = await within(dialog).findByRole('list', { name: 'Sites tested' }, { timeout: 4000 })
    expect(within(sites).getByText('Loans: 1 library, 4 lists')).toBeInTheDocument()
    expect(within(sites).getByText('No access to this site.')).toBeInTheDocument()
    expect(within(dialog).getByText('sharepoint.access_denied')).toBeInTheDocument()
  })
})
