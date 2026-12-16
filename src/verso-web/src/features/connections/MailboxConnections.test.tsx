import { screen, within } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { describe, expect, it } from 'vitest'

import type { MailboxConnectionDto } from '@/lib/api/generated'
import { json, openConfiguration } from '@/test/configuration'

import { mailboxBody, blankMailbox, validateMailbox } from './MailboxFields'

const connection = (over: Partial<MailboxConnectionDto> = {}): MailboxConnectionDto => ({
  id: 'm-1',
  key: 'accounts-inbox',
  provider: 'imap',
  name: 'Accounts inbox',
  address: 'accounts@example.test',
  server: 'imap.example.test',
  port: 0,
  security: 'tls',
  userName: 'svc-verso',
  tenantId: '',
  clientId: '',
  timeoutSeconds: 20,
  isActive: true,
  hasSecret: true,
  allowReading: false,
  updatedAt: '2026-11-28T10:00:00Z',
  updatedBy: 'dev.admin',
  ...over,
})

/** A tiny in-memory mailbox connections API that remembers what it was sent. */
function mailboxApi(initial: MailboxConnectionDto[], outcome: Record<string, unknown> = { status: 'Succeeded', folderCount: 4 }) {
  const items = [...initial]
  const bodies: Record<string, unknown>[] = []
  const handler = (url: string, init?: RequestInit) => {
    if (!url.startsWith('/api/v1/mailbox-connections')) return undefined
    const method = init?.method ?? 'GET'
    if (method === 'GET' && url.includes('/tests/')) return json({ id: 't1', connectionKey: 'accounts-inbox', requestedAt: '2026-11-28T10:00:00Z', ...outcome })
    if (method === 'GET') return json(items)
    if (method === 'POST' && url.endsWith('/tests')) return json({ id: 't1', connectionKey: 'accounts-inbox', status: 'Queued', requestedAt: '2026-11-28T10:00:00Z' }, 202)
    const body = JSON.parse(String(init!.body)) as Record<string, unknown>
    bodies.push(body)
    if (method === 'POST') {
      const created = connection({ id: `m-${items.length + 1}`, key: String(body.key), name: String(body.name), provider: String(body.provider), hasSecret: !!body.secret })
      items.push(created)
      return json(created, 201)
    }
    return json(items.find((x) => url.includes(x.id))!)
  }
  return { handler, bodies }
}

describe('mailboxBody and validateMailbox', () => {
  it('sends only the fields the type uses, and null when the secret is left empty', () => {
    const body = mailboxBody({ ...blankMailbox, provider: 'microsoft-365', key: 'm365', address: 'a@example.test', server: 'ignored.example', userName: 'ignored', tenantId: '0'.repeat(8) + '-0000-0000-0000-' + '0'.repeat(12), clientId: '1'.repeat(8) + '-1111-1111-1111-' + '1'.repeat(12) }, ' Name ')
    expect(body).toMatchObject({ provider: 'microsoft-365', name: 'Name', server: '', userName: '', secret: null, allowReading: false })
    expect(body.tenantId).toMatch(/^0{8}-/)
  })

  it('leaves allowReading to the server (null) when the switch was not touched', () => {
    expect(mailboxBody({ ...blankMailbox, readingTouched: false }, 'x').allowReading).toBeNull()
  })

  it('asks for the right fields per type', () => {
    expect(Object.keys(validateMailbox({ ...blankMailbox, key: 'ok-key', address: 'a@example.test' }, 'n', false)).sort()).toEqual(['server', 'userName'])
    expect(Object.keys(validateMailbox({ ...blankMailbox, provider: 'gmail', key: 'ok-key', address: 'a@example.test' }, 'n', false))).toEqual([])
    expect(Object.keys(validateMailbox({ ...blankMailbox, provider: 'microsoft-365', key: 'ok-key', address: 'a@example.test' }, 'n', false)).sort()).toEqual(['clientId', 'tenantId'])
    expect(validateMailbox({ ...blankMailbox, key: 'K', address: 'not an address', server: 'imap.example.test', userName: 'u' }, 'n', false)).toMatchObject({ key: expect.any(String), address: expect.any(String) })
  })
})

describe('Mailbox connections (real mailboxes in the Connections tab)', () => {
  it('shows the real connections as cards in Data sources, never the secret', async () => {
    const drawer = await openConfiguration('Connections', mailboxApi([connection(), connection({ id: 'm-2', key: 'sales', name: 'Sales inbox', provider: 'gmail', isActive: false, hasSecret: false })]).handler)

    const card = (await within(drawer).findByRole('heading', { name: 'Accounts inbox' })).closest('li')!
    expect(card.closest('section')).toHaveAccessibleName('Data sources')
    expect(within(card).getByText('Ready')).toBeInTheDocument()
    expect(within(card).getByText('Secret saved')).toBeInTheDocument()
    const other = within(drawer).getByRole('heading', { name: 'Sales inbox' }).closest('li')!
    expect(within(other).getByText('Off')).toBeInTheDocument()
    expect(drawer.querySelectorAll('input[type=password]')).toHaveLength(0)
  })

  it('creates an IMAP connection, sending the typed password once and never showing it again', async () => {
    const api = mailboxApi([])
    const drawer = await openConfiguration('Connections', api.handler)
    await userEvent.click(await within(drawer).findByRole('button', { name: 'New connection' }))
    const dialog = screen.getByRole('dialog', { name: 'New connection' })
    await userEvent.selectOptions(within(dialog).getByLabelText('Authentication'), 'Mailbox (Email inbox)')
    await userEvent.type(within(dialog).getByLabelText('Name'), 'Accounts inbox')
    await userEvent.type(within(dialog).getByLabelText('Mailbox address'), 'accounts@example.test')
    await userEvent.type(within(dialog).getByLabelText('Server name'), 'imap.example.test')
    await userEvent.type(within(dialog).getByLabelText('Login'), 'svc-verso')
    await userEvent.type(within(dialog).getByLabelText('Password'), 'pw-not-real')
    await userEvent.type(within(dialog).getByLabelText('Connection key'), 'accounts-inbox')
    await userEvent.click(within(dialog).getByRole('button', { name: 'Create connection' }))

    expect(await within(drawer).findByText(/Mailbox connection “Accounts inbox” created/)).toBeInTheDocument()
    expect(api.bodies).toHaveLength(1)
    expect(api.bodies[0]).toMatchObject({ provider: 'imap', security: 'tls', secret: 'pw-not-real', key: 'accounts-inbox', allowReading: false })
    expect(document.body.textContent).not.toContain('pw-not-real')
  }, 20_000) // types ~90 characters with userEvent: slow when the whole suite loads the machine

  it('refuses to create a connection with a bad address before calling the server', async () => {
    const api = mailboxApi([])
    const drawer = await openConfiguration('Connections', api.handler)
    await userEvent.click(await within(drawer).findByRole('button', { name: 'New connection' }))
    const dialog = screen.getByRole('dialog', { name: 'New connection' })
    await userEvent.selectOptions(within(dialog).getByLabelText('Authentication'), 'Mailbox (Email inbox)')
    await userEvent.type(within(dialog).getByLabelText('Name'), 'Bad')
    await userEvent.type(within(dialog).getByLabelText('Mailbox address'), 'not an address')
    await userEvent.click(within(dialog).getByRole('button', { name: 'Create connection' }))

    expect(await within(dialog).findByText('Enter the mailbox address, such as accounts@example.com.')).toBeInTheDocument()
    expect(api.bodies).toHaveLength(0)
  })

  it('asks before allowing workflows to read the mailbox, with the safe choice focused', async () => {
    const drawer = await openConfiguration('Connections', mailboxApi([connection()]).handler)
    await userEvent.click(await within(drawer).findByRole('button', { name: 'Configure Accounts inbox' }))
    const dialog = screen.getByRole('dialog', { name: 'Accounts inbox' })

    await userEvent.click(within(dialog).getByRole('switch', { name: 'Allow workflows to read this mailbox' }))
    const confirm = within(dialog).getByRole('group', { name: 'Confirm reading' })
    expect(within(confirm).getByRole('button', { name: 'Keep reading off' })).toHaveFocus()
    await userEvent.click(within(confirm).getByRole('button', { name: 'Allow reading' }))
    expect(within(dialog).getByRole('switch', { name: 'Allow workflows to read this mailbox' })).toBeChecked()
  })

  it('tests a saved connection and shows the folder count, or Verso’s own failure wording', async () => {
    const ok = await openConfiguration('Connections', mailboxApi([connection()]).handler)
    await userEvent.click(await within(ok).findByRole('button', { name: 'Configure Accounts inbox' }))
    await userEvent.click(within(screen.getByRole('dialog', { name: 'Accounts inbox' })).getByRole('button', { name: 'Test connection' }))
    expect(await screen.findByText(/Signed in · 4 folders/, undefined, { timeout: 4000 })).toBeInTheDocument()
  })

  it('shows a failed test with the safe message and code', async () => {
    const drawer = await openConfiguration('Connections', mailboxApi([connection()], { status: 'Failed', code: 'mailbox.login_failed', message: 'The provider rejected the login, the password or the secret.' }).handler)
    await userEvent.click(await within(drawer).findByRole('button', { name: 'Configure Accounts inbox' }))
    await userEvent.click(within(screen.getByRole('dialog', { name: 'Accounts inbox' })).getByRole('button', { name: 'Test connection' }))
    expect(await screen.findByText(/The provider rejected the login/, undefined, { timeout: 4000 })).toBeInTheDocument()
    expect(screen.getByText('mailbox.login_failed')).toBeInTheDocument()
  })
})
