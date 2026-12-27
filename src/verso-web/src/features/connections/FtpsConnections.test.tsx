import { screen, waitFor, within } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { describe, expect, it } from 'vitest'

import type { FtpsConnectionDto } from '@/lib/api/generated'
import { json, openConfiguration } from '@/test/configuration'

import { blankFtps, ftpsBody, validateFtps } from './FtpsFields'

const PINNED = 'B'.repeat(64)
const OTHER = 'C'.repeat(64)

const connection = (over: Partial<FtpsConnectionDto> = {}): FtpsConnectionDto => ({
  id: 'f-1',
  key: 'partner-ftps',
  name: 'Partner FTPS',
  host: 'ftps.example.test',
  port: 21,
  userName: 'svc-verso',
  encryption: 'explicit',
  certificateThumbprint: PINNED,
  timeoutSeconds: 20,
  isActive: true,
  hasPassword: true,
  allowReading: false,
  allowUploads: false,
  updatedAt: '2026-12-23T10:00:00Z',
  updatedBy: 'dev.admin',
  ...over,
})

/** A tiny in-memory FTPS connections API that remembers what it was sent. */
function ftpsApi(initial: FtpsConnectionDto[], outcome: Record<string, unknown> = { status: 'Succeeded', entryCount: 3, presentedThumbprint: PINNED, certificateTrusted: false }) {
  const items = [...initial]
  const bodies: Record<string, unknown>[] = []
  const handler = (url: string, init?: RequestInit) => {
    if (!url.startsWith('/api/v1/ftps-connections')) return undefined
    const method = init?.method ?? 'GET'
    if (method === 'GET' && url.includes('/tests/')) return json({ id: 't1', connectionKey: 'partner-ftps', requestedAt: '2026-12-23T10:00:00Z', code: null, message: null, ...outcome })
    if (method === 'GET') return json(items)
    if (method === 'POST' && url.endsWith('/tests')) return json({ id: 't1', connectionKey: 'partner-ftps', status: 'Queued', requestedAt: '2026-12-23T10:00:00Z' }, 202)
    const body = JSON.parse(String(init!.body)) as Record<string, unknown>
    bodies.push(body)
    if (method === 'POST') {
      const created = connection({ id: `f-${items.length + 1}`, key: String(body.key), name: String(body.name), hasPassword: !!body.password, certificateThumbprint: String(body.certificateThumbprint) })
      items.push(created)
      return json(created, 201)
    }
    return json(items.find((x) => url.includes(x.id))!)
  }
  return { handler, bodies }
}

describe('ftpsBody and validateFtps', () => {
  it('normalises the thumbprint, sends null for an empty password and leaves the switch to the server when untouched', () => {
    const pasted = PINNED.toLowerCase().match(/../g)!.join(':')
    const body = ftpsBody({ ...blankFtps, key: 'p', host: ' ftps.example.test ', userName: 'u', certificateThumbprint: ` ${pasted} `, readingTouched: false, uploadsTouched: false }, ' Name ')
    expect(body).toMatchObject({ name: 'Name', host: 'ftps.example.test', port: 0, encryption: 'explicit', certificateThumbprint: PINNED, password: null, allowReading: null, allowUploads: null })
  })

  it('checks host, thumbprint, login and port', () => {
    expect(Object.keys(validateFtps({ ...blankFtps, key: 'ok-key', host: 'ftp://host', userName: '', certificateThumbprint: 'AB:CD', port: '70000' }, 'n', false)).sort()).toEqual(['certificateThumbprint', 'host', 'port', 'userName'])
    expect(validateFtps({ ...blankFtps, key: 'ok-key', host: 'h.example', userName: 'u' }, 'n', false)).toEqual({}) // an empty thumbprint is allowed: trusted authorities decide
  })
})

describe('FTPS connections (real servers in the Connections tab)', () => {
  it('shows the real connections as cards in Data sources, never the password, and says how the certificate is checked', async () => {
    const drawer = await openConfiguration('Connections', ftpsApi([connection(), connection({ id: 'f-2', key: 'other', name: 'Other FTPS', certificateThumbprint: '', encryption: 'implicit', port: 990 })]).handler)

    const card = (await within(drawer).findByRole('heading', { name: 'Partner FTPS' })).closest('li')!
    expect(card.closest('section')).toHaveAccessibleName('Data sources')
    expect(within(card).getByText('Ready')).toBeInTheDocument()
    expect(within(card).getByText('Certificate pinned')).toBeInTheDocument()
    expect(within(card).getByText(/Explicit TLS · svc-verso@ftps\.example\.test$/)).toBeInTheDocument()
    const other = within(drawer).getByRole('heading', { name: 'Other FTPS' }).closest('li')!
    expect(within(other).getByText('Trusted certificate authorities')).toBeInTheDocument()
    expect(within(other).getByText(/Implicit TLS · svc-verso@ftps\.example\.test$/)).toBeInTheDocument()
    expect(drawer.querySelectorAll('input[type=password]')).toHaveLength(0)
  })

  it('creates a connection, sending the typed password once and never showing it again', async () => {
    const api = ftpsApi([])
    const drawer = await openConfiguration('Connections', api.handler)
    await userEvent.click(await within(drawer).findByRole('button', { name: 'New connection' }))
    const dialog = screen.getByRole('dialog', { name: 'New connection' })
    await userEvent.selectOptions(within(dialog).getByLabelText('Authentication'), 'FTPS (FTP over TLS)')
    expect(within(dialog).getByLabelText('Group')).toHaveValue('Data sources')
    expect(within(within(dialog).getByLabelText('TLS')).queryByRole('option', { name: /plain/i })).not.toBeInTheDocument()
    await userEvent.type(within(dialog).getByLabelText('Name'), 'Partner FTPS')
    await userEvent.type(within(dialog).getByLabelText('Server name'), 'ftps.example.test')
    await userEvent.type(within(dialog).getByLabelText('Login'), 'svc-verso')
    await userEvent.selectOptions(within(dialog).getByLabelText('TLS'), 'implicit')
    await userEvent.type(within(dialog).getByLabelText('Password'), 'pw-not-real')
    await userEvent.click(within(dialog).getByLabelText('Certificate thumbprint (optional)'))
    await userEvent.paste(PINNED)
    await userEvent.type(within(dialog).getByLabelText('Connection key'), 'partner-ftps')
    await userEvent.click(within(dialog).getByRole('button', { name: 'Create connection' }))

    expect(await within(drawer).findByText(/FTPS connection “Partner FTPS” created/)).toBeInTheDocument()
    expect(api.bodies).toHaveLength(1)
    expect(api.bodies[0]).toMatchObject({ encryption: 'implicit', password: 'pw-not-real', key: 'partner-ftps', certificateThumbprint: PINNED, allowReading: false, allowUploads: false, port: 0 })
    expect(document.body.textContent).not.toContain('pw-not-real')
  }, 15000)

  it('asks before allowing workflows to read files, with the safe choice focused', async () => {
    const drawer = await openConfiguration('Connections', ftpsApi([connection()]).handler)
    await userEvent.click(await within(drawer).findByRole('button', { name: 'Configure Partner FTPS' }))
    const dialog = screen.getByRole('dialog', { name: 'Partner FTPS' })

    await userEvent.click(within(dialog).getByRole('switch', { name: 'Allow workflows to read files' }))
    const confirm = within(dialog).getByRole('group', { name: 'Confirm reading' })
    expect(within(confirm).getByRole('button', { name: 'Keep reading off' })).toHaveFocus()
    await userEvent.click(within(confirm).getByRole('button', { name: 'Keep reading off' }))
    expect(within(dialog).getByRole('switch', { name: 'Allow workflows to read files' })).not.toBeChecked()

    await userEvent.click(within(dialog).getByRole('switch', { name: 'Allow workflows to read files' }))
    await userEvent.click(within(within(dialog).getByRole('group', { name: 'Confirm reading' })).getByRole('button', { name: 'Allow reading' }))
    expect(within(dialog).getByRole('switch', { name: 'Allow workflows to read files' })).toBeChecked()
  })

  it('asks before allowing uploads, and sends only the switch that was changed', async () => {
    const api = ftpsApi([connection()])
    const drawer = await openConfiguration('Connections', api.handler)
    await userEvent.click(await within(drawer).findByRole('button', { name: 'Configure Partner FTPS' }))
    const dialog = screen.getByRole('dialog', { name: 'Partner FTPS' })

    await userEvent.click(within(dialog).getByRole('switch', { name: 'Allow workflows to upload' }))
    const confirm = within(dialog).getByRole('group', { name: 'Confirm uploads' })
    expect(within(confirm).getByRole('button', { name: 'Keep uploads off' })).toHaveFocus()
    await userEvent.click(within(confirm).getByRole('button', { name: 'Allow uploads' }))
    expect(within(dialog).getByRole('switch', { name: 'Allow workflows to upload' })).toBeChecked()
    expect(within(dialog).getByRole('switch', { name: 'Allow workflows to read files' })).not.toBeChecked()

    await userEvent.click(within(dialog).getByRole('button', { name: /^Save/ }))
    await waitFor(() => expect(api.bodies).toHaveLength(1))
    expect(api.bodies[0]).toMatchObject({ allowUploads: true, allowReading: null })
  })

  it('marks a connection that workflows may read from', async () => {
    const drawer = await openConfiguration('Connections', ftpsApi([connection({ allowReading: true })]).handler)
    const card = (await within(drawer).findByRole('heading', { name: 'Partner FTPS' })).closest('li')!
    expect(within(card).getByText('Reading on')).toBeInTheDocument()
  })

  it('tests a saved connection and shows the entry count', async () => {
    const drawer = await openConfiguration('Connections', ftpsApi([connection()]).handler)
    await userEvent.click(await within(drawer).findByRole('button', { name: 'Configure Partner FTPS' }))
    await userEvent.click(within(screen.getByRole('dialog', { name: 'Partner FTPS' })).getByRole('button', { name: 'Test connection' }))
    expect(await screen.findByText(/Certificate accepted, signed in over TLS · 3 entries/, undefined, { timeout: 4000 })).toBeInTheDocument()
    expect(screen.queryByRole('button', { name: 'Use this thumbprint' })).not.toBeInTheDocument()
  })

  it('shows a changed certificate with a warning, and lets the administrator copy its thumbprint into the field', async () => {
    const drawer = await openConfiguration('Connections', ftpsApi([connection()], {
      status: 'Failed', code: 'ftps.certificate_mismatch', message: 'The server’s certificate does not match the pinned thumbprint.', presentedThumbprint: OTHER, certificateTrusted: false,
    }).handler)
    await userEvent.click(await within(drawer).findByRole('button', { name: 'Configure Partner FTPS' }))
    const dialog = screen.getByRole('dialog', { name: 'Partner FTPS' })
    await userEvent.click(within(dialog).getByRole('button', { name: 'Test connection' }))

    expect(await within(dialog).findByText(/differs from the pinned thumbprint/, undefined, { timeout: 4000 })).toBeInTheDocument()
    expect(within(dialog).getByText('ftps.certificate_mismatch')).toBeInTheDocument()
    expect(within(dialog).getByText(/not trusted by the Worker/)).toBeInTheDocument()
    await userEvent.click(within(dialog).getByRole('button', { name: 'Use this thumbprint' }))
    expect(within(dialog).getByLabelText('Certificate thumbprint (optional)')).toHaveValue(OTHER)
  })
})
