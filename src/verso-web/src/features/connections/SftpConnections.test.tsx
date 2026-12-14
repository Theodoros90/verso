import { screen, within } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { describe, expect, it } from 'vitest'

import type { SftpConnectionDto } from '@/lib/api/generated'
import { json, openConfiguration } from '@/test/configuration'

import { blankSftp, sftpBody, validateSftp } from './SftpFields'

const PINNED = 'SHA256:' + 'b'.repeat(43)
const OTHER = 'SHA256:' + 'c'.repeat(43)

const connection = (over: Partial<SftpConnectionDto> = {}): SftpConnectionDto => ({
  id: 's-1',
  key: 'partner-sftp',
  name: 'Partner SFTP',
  host: 'sftp.example.test',
  port: 22,
  userName: 'svc-verso',
  authMethod: 'password',
  hostKeyFingerprint: PINNED,
  timeoutSeconds: 20,
  isActive: true,
  hasSecret: true,
  hasPassphrase: false,
  allowUploads: false,
  allowReading: false,
  updatedAt: '2026-12-13T10:00:00Z',
  updatedBy: 'dev.admin',
  ...over,
})

/** A tiny in-memory SFTP connections API that remembers what it was sent. */
function sftpApi(initial: SftpConnectionDto[], outcome: Record<string, unknown> = { status: 'Succeeded', entryCount: 3, presentedFingerprint: PINNED }) {
  const items = [...initial]
  const bodies: Record<string, unknown>[] = []
  const handler = (url: string, init?: RequestInit) => {
    if (!url.startsWith('/api/v1/sftp-connections')) return undefined
    const method = init?.method ?? 'GET'
    if (method === 'GET' && url.includes('/tests/')) return json({ id: 't1', connectionKey: 'partner-sftp', requestedAt: '2026-12-13T10:00:00Z', ...outcome })
    if (method === 'GET') return json(items)
    if (method === 'POST' && url.endsWith('/tests')) return json({ id: 't1', connectionKey: 'partner-sftp', status: 'Queued', requestedAt: '2026-12-13T10:00:00Z' }, 202)
    const body = JSON.parse(String(init!.body)) as Record<string, unknown>
    bodies.push(body)
    if (method === 'POST') {
      const created = connection({ id: `s-${items.length + 1}`, key: String(body.key), name: String(body.name), hasSecret: !!body.secret, hostKeyFingerprint: String(body.hostKeyFingerprint) })
      items.push(created)
      return json(created, 201)
    }
    return json(items.find((x) => url.includes(x.id))!)
  }
  return { handler, bodies }
}

describe('sftpBody and validateSftp', () => {
  it('normalises the fingerprint, sends null for an empty secret and leaves the switch to the server when untouched', () => {
    const body = sftpBody({ ...blankSftp, key: 'p', host: ' sftp.example.test ', userName: 'u', hostKeyFingerprint: ` ${PINNED}= `, uploadsTouched: false, readingTouched: false }, ' Name ')
    expect(body).toMatchObject({ name: 'Name', host: 'sftp.example.test', port: 0, hostKeyFingerprint: PINNED, secret: null, passphrase: null, allowUploads: null, allowReading: null })
  })

  it('never sends a passphrase for a password login', () => {
    expect(sftpBody({ ...blankSftp, passphrase: 'x' }, 'n').passphrase).toBeNull()
  })

  it('checks host, fingerprint, login and the shape of a private key', () => {
    expect(Object.keys(validateSftp({ ...blankSftp, key: 'ok-key', host: 'user@host', userName: '', hostKeyFingerprint: 'MD5:aa' }, 'n', false)).sort()).toEqual(['host', 'hostKeyFingerprint', 'userName'])
    expect(validateSftp({ ...blankSftp, key: 'ok-key', host: 'h.example', userName: 'u', authMethod: 'private-key', secret: 'not a key' }, 'n', false)).toHaveProperty('secret')
    expect(validateSftp({ ...blankSftp, key: 'ok-key', host: 'h.example', userName: 'u' }, 'n', false)).toEqual({}) // an empty fingerprint is allowed: Test connection reads it
  })
})

describe('SFTP connections (real servers in the Connections tab)', () => {
  it('shows the real connections as cards in Delivery channels, never the secret, and flags an unpinned host key', async () => {
    const drawer = await openConfiguration('Connections', sftpApi([connection(), connection({ id: 's-2', key: 'other', name: 'Other SFTP', hostKeyFingerprint: '' })]).handler)

    const card = (await within(drawer).findByRole('heading', { name: 'Partner SFTP' })).closest('li')!
    expect(card.closest('section')).toHaveAccessibleName('Delivery channels')
    expect(within(card).getByText('Ready')).toBeInTheDocument()
    expect(within(card).getByText('Secret saved')).toBeInTheDocument()
    const other = within(drawer).getByRole('heading', { name: 'Other SFTP' }).closest('li')!
    expect(within(other).getByText('Host key not pinned')).toBeInTheDocument()
    expect(drawer.querySelectorAll('input[type=password]')).toHaveLength(0)
  })

  it('creates a password connection, sending the typed password once and never showing it again', async () => {
    const api = sftpApi([])
    const drawer = await openConfiguration('Connections', api.handler)
    await userEvent.click(await within(drawer).findByRole('button', { name: 'New connection' }))
    const dialog = screen.getByRole('dialog', { name: 'New connection' })
    await userEvent.selectOptions(within(dialog).getByLabelText('Authentication'), 'SFTP (SSH)')
    expect(within(dialog).getByLabelText('Group')).toHaveValue('Delivery channels')
    await userEvent.type(within(dialog).getByLabelText('Name'), 'Partner SFTP')
    await userEvent.type(within(dialog).getByLabelText('Server name'), 'sftp.example.test')
    await userEvent.type(within(dialog).getByLabelText('Login'), 'svc-verso')
    await userEvent.type(within(dialog).getByLabelText('Password'), 'pw-not-real')
    await userEvent.click(within(dialog).getByLabelText('Host key fingerprint'))
    await userEvent.paste(PINNED)
    await userEvent.type(within(dialog).getByLabelText('Connection key'), 'partner-sftp')
    await userEvent.click(within(dialog).getByRole('button', { name: 'Create connection' }))

    expect(await within(drawer).findByText(/SFTP connection “Partner SFTP” created/)).toBeInTheDocument()
    expect(api.bodies).toHaveLength(1)
    expect(api.bodies[0]).toMatchObject({ authMethod: 'password', secret: 'pw-not-real', key: 'partner-sftp', hostKeyFingerprint: PINNED, allowUploads: false, allowReading: false })
    expect(document.body.textContent).not.toContain('pw-not-real')
  }, 15000)

  it('asks before allowing workflows to upload, with the safe choice focused', async () => {
    const drawer = await openConfiguration('Connections', sftpApi([connection()]).handler)
    await userEvent.click(await within(drawer).findByRole('button', { name: 'Configure Partner SFTP' }))
    const dialog = screen.getByRole('dialog', { name: 'Partner SFTP' })

    await userEvent.click(within(dialog).getByRole('switch', { name: 'Allow workflows to upload' }))
    const confirm = within(dialog).getByRole('group', { name: 'Confirm uploads' })
    expect(within(confirm).getByRole('button', { name: 'Keep uploads off' })).toHaveFocus()
    await userEvent.click(within(confirm).getByRole('button', { name: 'Allow uploads' }))
    expect(within(dialog).getByRole('switch', { name: 'Allow workflows to upload' })).toBeChecked()
  })

  it('asks before allowing workflows to read files, and keeps reading off when the administrator says so', async () => {
    const drawer = await openConfiguration('Connections', sftpApi([connection()]).handler)
    await userEvent.click(await within(drawer).findByRole('button', { name: 'Configure Partner SFTP' }))
    const dialog = screen.getByRole('dialog', { name: 'Partner SFTP' })

    await userEvent.click(within(dialog).getByRole('switch', { name: 'Allow workflows to read files' }))
    const confirm = within(dialog).getByRole('group', { name: 'Confirm reading' })
    expect(within(confirm).getByRole('button', { name: 'Keep reading off' })).toHaveFocus()
    await userEvent.click(within(confirm).getByRole('button', { name: 'Keep reading off' }))
    expect(within(dialog).getByRole('switch', { name: 'Allow workflows to read files' })).not.toBeChecked()

    await userEvent.click(within(dialog).getByRole('switch', { name: 'Allow workflows to read files' }))
    await userEvent.click(within(within(dialog).getByRole('group', { name: 'Confirm reading' })).getByRole('button', { name: 'Allow reading' }))
    expect(within(dialog).getByRole('switch', { name: 'Allow workflows to read files' })).toBeChecked()
    expect(within(dialog).getByRole('switch', { name: 'Allow workflows to upload' })).not.toBeChecked()
  })

  it('marks a connection that workflows may read from', async () => {
    const drawer = await openConfiguration('Connections', sftpApi([connection({ allowReading: true })]).handler)
    const card = (await within(drawer).findByRole('heading', { name: 'Partner SFTP' })).closest('li')!
    expect(within(card).getByText('Reading on')).toBeInTheDocument()
  })

  it('tests a saved connection and shows the entry count', async () => {
    const drawer = await openConfiguration('Connections', sftpApi([connection()]).handler)
    await userEvent.click(await within(drawer).findByRole('button', { name: 'Configure Partner SFTP' }))
    await userEvent.click(within(screen.getByRole('dialog', { name: 'Partner SFTP' })).getByRole('button', { name: 'Test connection' }))
    expect(await screen.findByText(/Host key matches, signed in · 3 entries/, undefined, { timeout: 4000 })).toBeInTheDocument()
    expect(screen.queryByRole('button', { name: 'Use this fingerprint' })).not.toBeInTheDocument()
  })

  it('shows a changed host key with a warning, and lets the administrator copy it into the field', async () => {
    const drawer = await openConfiguration('Connections', sftpApi([connection()], {
      status: 'Failed', code: 'sftp.host_key_mismatch', message: 'The server’s host key does not match the pinned fingerprint.', presentedFingerprint: OTHER,
    }).handler)
    await userEvent.click(await within(drawer).findByRole('button', { name: 'Configure Partner SFTP' }))
    const dialog = screen.getByRole('dialog', { name: 'Partner SFTP' })
    await userEvent.click(within(dialog).getByRole('button', { name: 'Test connection' }))

    expect(await within(dialog).findByText(/differs from the pinned key/, undefined, { timeout: 4000 })).toBeInTheDocument()
    expect(within(dialog).getByText('sftp.host_key_mismatch')).toBeInTheDocument()
    await userEvent.click(within(dialog).getByRole('button', { name: 'Use this fingerprint' }))
    expect(within(dialog).getByLabelText('Host key fingerprint')).toHaveValue(OTHER)
  })
})
