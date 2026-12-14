import { screen, within } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { describe, expect, it } from 'vitest'

import type { SignatureConnectionDto } from '@/lib/api/generated'
import { json, openConfiguration } from '@/test/configuration'

import { blankSignature, signatureBody, validateSignature } from './SignatureFields'

const IK = '0b1c2d3e-4f50-6172-8394-a5b6c7d8e9f0'
const USER = '11111111-2222-3333-4444-555555555555'
const ACCOUNT = '99999999-8888-7777-6666-555555555555'
const KEY = '-----BEGIN RSA PRIVATE KEY-----\nnot-a-real-key\n-----END RSA PRIVATE KEY-----'

const connection = (over: Partial<SignatureConnectionDto> = {}): SignatureConnectionDto => ({
  id: 'd-1',
  key: 'docusign',
  name: 'DocuSign sandbox',
  environment: 'demo',
  integrationKey: IK,
  userId: USER,
  accountId: ACCOUNT,
  timeoutSeconds: 30,
  isActive: true,
  hasPrivateKey: true,
  allowSending: false,
  updatedAt: '2026-12-13T10:00:00Z',
  updatedBy: 'dev.admin',
  ...over,
})

/** A tiny in-memory e-signature connections API that remembers what it was sent. */
function signatureApi(initial: SignatureConnectionDto[], outcome: Record<string, unknown> = { status: 'Succeeded', accountName: 'Verso Demo Account' }) {
  const items = [...initial]
  const bodies: Record<string, unknown>[] = []
  const handler = (url: string, init?: RequestInit) => {
    if (!url.startsWith('/api/v1/signature-connections')) return undefined
    const method = init?.method ?? 'GET'
    if (method === 'GET' && url.includes('/tests/')) return json({ id: 't1', connectionKey: 'docusign', requestedAt: '2026-12-13T10:00:00Z', ...outcome })
    if (method === 'GET') return json(items)
    if (method === 'POST' && url.endsWith('/tests')) return json({ id: 't1', connectionKey: 'docusign', status: 'Queued', requestedAt: '2026-12-13T10:00:00Z' }, 202)
    const body = JSON.parse(String(init!.body)) as Record<string, unknown>
    bodies.push(body)
    if (method === 'POST') {
      const created = connection({ id: `d-${items.length + 1}`, key: String(body.key), name: String(body.name), hasPrivateKey: !!body.privateKey })
      items.push(created)
      return json(created, 201)
    }
    return json(items.find((x) => url.includes(x.id))!)
  }
  return { handler, bodies }
}

describe('signatureBody and validateSignature', () => {
  it('trims the ids, sends null for an empty key and leaves the switch to the server when untouched', () => {
    const body = signatureBody({ ...blankSignature, key: 'ds', integrationKey: ` ${IK} `, userId: USER, accountId: ACCOUNT, sendingTouched: false }, ' Name ')
    expect(body).toMatchObject({ name: 'Name', environment: 'demo', integrationKey: IK, privateKey: null, allowSending: null, timeoutSeconds: 30 })
  })

  it('checks the three ids, the timeout and the shape of the key', () => {
    const errors = validateSignature({ ...blankSignature, key: 'ds', integrationKey: 'nope', userId: '00000000-0000-0000-0000-000000000000', accountId: ACCOUNT, timeoutSeconds: '0', privateKey: 'not a key' }, 'n', false)
    expect(Object.keys(errors).sort()).toEqual(['integrationKey', 'privateKey', 'timeoutSeconds', 'userId'])
    expect(validateSignature({ ...blankSignature, key: 'ds', integrationKey: IK, userId: USER, accountId: ACCOUNT }, 'n', false)).toEqual({})
  })
})

describe('E-signature connections (DocuSign in the Connections tab)', () => {
  it('shows the real connections as cards in Delivery channels, never the key', async () => {
    const drawer = await openConfiguration('Connections', signatureApi([connection(), connection({ id: 'd-2', key: 'other', name: 'DocuSign prod', hasPrivateKey: false, environment: 'production' })]).handler)

    const card = (await within(drawer).findByRole('heading', { name: 'DocuSign sandbox' })).closest('li')!
    expect(card.closest('section')).toHaveAccessibleName('Delivery channels')
    expect(within(card).getByText('Ready')).toBeInTheDocument()
    expect(within(card).getByText('Key saved')).toBeInTheDocument()
    const other = within(drawer).getByRole('heading', { name: 'DocuSign prod' }).closest('li')!
    expect(within(other).getByText('No key')).toBeInTheDocument()
    expect(within(other).getByText('Production')).toBeInTheDocument()
  })

  it('creates a connection, sending the pasted key once and never showing it again', async () => {
    const api = signatureApi([])
    const drawer = await openConfiguration('Connections', api.handler)
    await userEvent.click(await within(drawer).findByRole('button', { name: 'New connection' }))
    const dialog = screen.getByRole('dialog', { name: 'New connection' })
    await userEvent.selectOptions(within(dialog).getByLabelText('Authentication'), 'E-signature (DocuSign)')
    expect(within(dialog).getByLabelText('Group')).toHaveValue('Delivery channels')
    await userEvent.type(within(dialog).getByLabelText('Name'), 'DocuSign sandbox')
    await userEvent.click(within(dialog).getByLabelText('Integration key'))
    await userEvent.paste(IK)
    await userEvent.click(within(dialog).getByLabelText('User id'))
    await userEvent.paste(USER)
    await userEvent.click(within(dialog).getByLabelText('Account id'))
    await userEvent.paste(ACCOUNT)
    await userEvent.click(within(dialog).getByLabelText('RSA private key'))
    await userEvent.paste(KEY)
    await userEvent.type(within(dialog).getByLabelText('Connection key'), 'docusign')
    await userEvent.click(within(dialog).getByRole('button', { name: 'Create connection' }))

    expect(await within(drawer).findByText(/E-signature connection “DocuSign sandbox” created/)).toBeInTheDocument()
    expect(api.bodies).toHaveLength(1)
    expect(api.bodies[0]).toMatchObject({ key: 'docusign', environment: 'demo', integrationKey: IK, userId: USER, accountId: ACCOUNT, privateKey: KEY, allowSending: false })
    expect(document.body.textContent).not.toContain('not-a-real-key')
  }, 15000)

  it('asks before allowing workflows to send, with the safe choice focused', async () => {
    const drawer = await openConfiguration('Connections', signatureApi([connection()]).handler)
    await userEvent.click(await within(drawer).findByRole('button', { name: 'Configure DocuSign sandbox' }))
    const dialog = screen.getByRole('dialog', { name: 'DocuSign sandbox' })

    await userEvent.click(within(dialog).getByRole('switch', { name: 'Allow workflows to send for signature' }))
    const confirm = within(dialog).getByRole('group', { name: 'Confirm sending' })
    expect(within(confirm).getByRole('button', { name: 'Keep sending off' })).toHaveFocus()
    await userEvent.click(within(confirm).getByRole('button', { name: 'Allow sending' }))
    expect(within(dialog).getByRole('switch', { name: 'Allow workflows to send for signature' })).toBeChecked()
  })

  it('tests a saved connection and shows the account name', async () => {
    const drawer = await openConfiguration('Connections', signatureApi([connection()]).handler)
    await userEvent.click(await within(drawer).findByRole('button', { name: 'Configure DocuSign sandbox' }))
    await userEvent.click(within(screen.getByRole('dialog', { name: 'DocuSign sandbox' })).getByRole('button', { name: 'Test connection' }))
    expect(await screen.findByText(/Signed in · account Verso Demo Account/, undefined, { timeout: 4000 })).toBeInTheDocument()
  })

  it('shows why a test failed, with its code', async () => {
    const drawer = await openConfiguration('Connections', signatureApi([connection()], {
      status: 'Failed', code: 'signature.consent_required', message: 'The DocuSign user has not granted this app consent yet.',
    }).handler)
    await userEvent.click(await within(drawer).findByRole('button', { name: 'Configure DocuSign sandbox' }))
    const dialog = screen.getByRole('dialog', { name: 'DocuSign sandbox' })
    await userEvent.click(within(dialog).getByRole('button', { name: 'Test connection' }))

    expect(await within(dialog).findByText('signature.consent_required', undefined, { timeout: 4000 })).toBeInTheDocument()
  })
})
