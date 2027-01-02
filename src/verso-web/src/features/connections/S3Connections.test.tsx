import { screen, waitFor, within } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { describe, expect, it } from 'vitest'

import type { S3ConnectionDto } from '@/lib/api/generated'
import { json, openConfiguration } from '@/test/configuration'

import { blankS3, s3Body, validateS3 } from './S3Fields'

const KEY_ID = 'AKIAIOSFODNN7EXAMPLE' // AWS's own example
const REGION = 'eu-central-1'
const LOANS = 'loan-documents'

const connection = (over: Partial<S3ConnectionDto> = {}): S3ConnectionDto => ({
  id: 's-1',
  key: 'bank-files',
  name: 'Bank files',
  accessKeyId: KEY_ID,
  region: REGION,
  buckets: [LOANS, 'card-letters'],
  timeoutSeconds: 30,
  isActive: true,
  hasSecretAccessKey: true,
  allowReading: false,
  updatedAt: '2026-12-30T10:00:00Z',
  updatedBy: 'dev.admin',
  ...over,
})

/** A tiny in-memory Amazon S3 connections API that remembers what it was sent. */
function s3Api(initial: S3ConnectionDto[], outcome: Record<string, unknown> = {}) {
  const items = [...initial]
  const bodies: Record<string, unknown>[] = []
  const handler = (url: string, init?: RequestInit) => {
    if (!url.startsWith('/api/v1/s3-connections')) return undefined
    const method = init?.method ?? 'GET'
    const test = { id: 't1', connectionKey: 'bank-files', status: 'Queued', code: null, message: null, buckets: [], requestedAt: '2026-12-30T10:00:00Z', completedAt: null }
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

const valid = { ...blankS3, key: 'ok-key', accessKeyId: KEY_ID, region: REGION, buckets: LOANS }

describe('s3Body and validateS3', () => {
  it('splits the buckets, sends null for an empty secret and leaves the switch to the server when untouched', () => {
    expect(s3Body({ ...valid, buckets: ` ${LOANS} \n\n`, readingTouched: false }, ' Name ')).toMatchObject({ name: 'Name', region: REGION, buckets: [LOANS], secretAccessKey: null, allowReading: null })
  })

  it('checks the key id, the region, the buckets and the timeout', () => {
    expect(validateS3(valid, 'n', false)).toEqual({})
    expect(Object.keys(validateS3({ ...valid, accessKeyId: 'ASIAIOSFODNN7EXAMPLE', region: 'Frankfurt', buckets: '', timeoutSeconds: '0' }, 'n', false)).sort()).toEqual(['accessKeyId', 'buckets', 'region', 'timeoutSeconds'])
    expect(validateS3({ ...valid, buckets: `${LOANS}\nloan.documents` }, 'n', false).buckets).toMatch(/^Line 2 /)
  })
})

describe('Amazon S3 connections (in the Connections tab)', () => {
  it('shows a real connection as a card in Data sources, never the secret', async () => {
    const drawer = await openConfiguration('Connections', s3Api([connection({ allowReading: true })]).handler)
    const card = (await within(drawer).findByRole('heading', { name: 'Bank files' })).closest('li')!
    expect(card.closest('section')).toHaveAccessibleName('Data sources')
    expect(within(card).getByText('Ready')).toBeInTheDocument()
    expect(within(card).getByText('Reading on')).toBeInTheDocument()
    expect(within(card).getByText(`${LOANS} and 1 more`)).toBeInTheDocument()
    expect(drawer.querySelectorAll('input[type=password]')).toHaveLength(0)
  })

  it('creates a connection, sending the typed secret once and never showing it again', async () => {
    const api = s3Api([])
    const drawer = await openConfiguration('Connections', api.handler)
    await userEvent.click(await within(drawer).findByRole('button', { name: 'New connection' }))
    const dialog = screen.getByRole('dialog', { name: 'New connection' })
    await userEvent.selectOptions(within(dialog).getByLabelText('Authentication'), 'Amazon S3')
    expect(within(dialog).getByLabelText('Group')).toHaveValue('Data sources')
    const fill = async (label: string, text: string) => {
      await userEvent.click(within(dialog).getByLabelText(label))
      await userEvent.paste(text)
    }
    await fill('Name', 'Loan files')
    await fill('Access key id', KEY_ID)
    await fill('Secret access key', 'secret-not-real')
    await fill('Region', REGION)
    await fill('Buckets', LOANS)
    await fill('Connection key', 'loan-files')
    await userEvent.click(within(dialog).getByRole('button', { name: 'Create connection' }))

    expect(await within(drawer).findByText(/Amazon S3 connection “Loan files” created/)).toBeInTheDocument()
    expect(api.bodies).toEqual([
      { key: 'loan-files', name: 'Loan files', accessKeyId: KEY_ID, region: REGION, buckets: [LOANS], timeoutSeconds: 30, secretAccessKey: 'secret-not-real', clearSecretAccessKey: false, allowReading: false },
    ])
    expect(document.body.textContent).not.toContain('secret-not-real')
  }, 15000)

  it('asks before allowing workflows to read, with the safe choice focused, and sends the changed switch', async () => {
    const api = s3Api([connection()])
    const drawer = await openConfiguration('Connections', api.handler)
    await userEvent.click(await within(drawer).findByRole('button', { name: 'Configure Bank files' }))
    const dialog = screen.getByRole('dialog', { name: 'Bank files' })
    await userEvent.click(within(dialog).getByRole('switch', { name: 'Allow workflows to read' }))
    const confirm = within(dialog).getByRole('group', { name: 'Confirm reading' })
    expect(within(confirm).getByRole('button', { name: 'Keep reading off' })).toHaveFocus()
    await userEvent.click(within(confirm).getByRole('button', { name: 'Allow reading' }))
    await userEvent.click(within(dialog).getByRole('button', { name: 'Save settings' }))
    await waitFor(() => expect(api.bodies).toHaveLength(1))
    expect(api.bodies[0]).toMatchObject({ allowReading: true, secretAccessKey: null })
  })

  it('shows the result of a test for each bucket', async () => {
    const drawer = await openConfiguration('Connections', s3Api([connection()], {
      status: 'Failed',
      code: 's3.access_denied',
      message: 'At least one bucket could not be read.',
      buckets: [
        { bucket: LOANS, ok: true, code: null, message: null },
        { bucket: 'card-letters', ok: false, code: 's3.access_denied', message: 'No access to this bucket.' },
      ],
    }).handler)
    await userEvent.click(await within(drawer).findByRole('button', { name: 'Configure Bank files' }))
    const dialog = screen.getByRole('dialog', { name: 'Bank files' })
    await userEvent.click(within(dialog).getByRole('button', { name: 'Test connection' }))
    const buckets = await within(dialog).findByRole('list', { name: 'Buckets tested' }, { timeout: 4000 })
    expect(within(buckets).getByText('Can be listed')).toBeInTheDocument()
    expect(within(buckets).getByText('No access to this bucket.')).toBeInTheDocument()
    expect(within(dialog).getByText('s3.access_denied')).toBeInTheDocument()
  })
})
