import { render, screen, waitFor, within } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { createMemoryRouter, RouterProvider } from 'react-router'
import { describe, expect, it, vi } from 'vitest'

import { routes } from '@/app/routes'

import { PreviewPane, subjectOf } from './PreviewPane'

const json = (body: unknown, status = 200, headers: Record<string, string> = {}) =>
  new Response(JSON.stringify(body), { status, headers: { 'Content-Type': 'application/json', ...headers } })

const layout = {
  emailSchemaVersion: 1,
  subject: 'Invoice {{invoice.number}}',
  previewText: 'Your invoice is ready',
  theme: { accent: '#1A3442', darkMode: true },
  blocks: [
    { id: 'message', type: 'text', props: { text: 'Dear {{customer.name}}' } },
    { id: 'pay', type: 'button', spaceBeforeMm: 6, props: { label: 'View your account', link: 'https://www.example.com/account' } },
  ],
}
const draft = {
  versionId: 'v1',
  templateId: 't1',
  versionNumber: null,
  status: 'Draft',
  pageSettings: { size: 'A4', orientation: 'portrait', marginsMm: { top: 18, right: 16, bottom: 18, left: 16 } },
  layout,
  dataSchema: { type: 'object', properties: { customer: { type: 'object', properties: { name: { type: 'string' } } }, invoice: { type: 'object', properties: { number: { type: 'string' } } } } },
  sampleData: { customer: { name: 'Maria Example' }, invoice: { number: 'INV-1001' } },
}

function stubApi() {
  const saved: { layout: Record<string, unknown>; pageSettings: unknown }[] = []
  vi.stubGlobal(
    'fetch',
    vi.fn(async (url: string, init: RequestInit = {}) => {
      if (url === '/api/health') return json({ status: 'Healthy', totalDurationMs: 1, checks: [] })
      if (url === '/api/v1/templates/t1') return json({ id: 't1', key: 'EML-INVOICE', name: 'Invoice email', kind: 'email', documentType: 'Invoice', latestPublishedVersion: null, draftVersionId: 'v1', categoryId: null, categoryName: null })
      if (url === '/api/v1/templates/t1/draft' && init.method === 'PUT') {
        const body = JSON.parse(String(init.body))
        saved.push(body)
        return json({ ...draft, layout: body.layout }, 200, { ETag: '"e2"' })
      }
      if (url === '/api/v1/templates/t1/draft') return json(draft, 200, { ETag: '"e1"' })
      if (url.endsWith('/draft/preview/html')) return json({ html: '<!doctype html><title>Invoice INV-1001 &amp; more</title><p>x</p>', issues: [] })
      if (url.startsWith('/api/v1/document-categories') || url === '/api/v1/shared-images') return json([])
      return json({ title: 'Not found' }, 404)
    }),
  )
  return saved
}

async function open() {
  render(<RouterProvider router={createMemoryRouter(routes, { initialEntries: ['/templates/t1'] })} />)
  await screen.findByRole('toolbar', { name: 'Designer' })
}

describe('Email template designer (ADR 0079)', { timeout: 20_000 }, () => {
  it('shows the message without pages, bands or document-only elements', async () => {
    stubApi()
    await open()

    const email = screen.getByRole('region', { name: 'Email message' })
    expect(within(email).getByText('View your account')).toBeInTheDocument()
    expect(screen.getByRole('button', { name: 'Add Button' })).toBeEnabled()
    for (const name of ['Add Barcode', 'Add Signature', 'Add header']) expect(screen.queryByRole('button', { name })).not.toBeInTheDocument()
    expect(screen.queryByTitle(/Word \(.docx\) or RTF/)).not.toBeInTheDocument()
  })

  it('edits the subject and the look, adds a button, and saves the email in its own form', async () => {
    const saved = stubApi()
    await open()
    const user = userEvent.setup()

    const subject = screen.getByLabelText('Subject')
    expect(subject).toHaveValue('Invoice {{invoice.number}}')
    await user.type(subject, ' for ')
    await user.selectOptions(screen.getByLabelText('Insert data field in subject'), 'customer.name')
    expect(subject).toHaveValue('Invoice {{invoice.number}} for {{customer.name}}')
    await user.selectOptions(screen.getByLabelText('Font'), 'serif')

    await user.click(screen.getByRole('button', { name: 'Add Button' }))
    const link = await screen.findByLabelText('Link')
    await user.clear(link)
    await user.type(link, 'https://pay.example.com/')
    await user.click(screen.getByRole('button', { name: 'Save draft' }))

    await waitFor(() => expect(saved).toHaveLength(1))
    expect(saved[0]!.pageSettings).toBeNull()
    expect(saved[0]!.layout).toMatchObject({
      emailSchemaVersion: 1,
      subject: 'Invoice {{invoice.number}} for {{customer.name}}',
      previewText: 'Your invoice is ready',
      theme: { accent: '#1A3442', darkMode: true, font: 'serif' },
    })
    expect(saved[0]!.layout).not.toHaveProperty('body')
    const blocks = saved[0]!.layout.blocks as { type: string; props: unknown }[]
    expect(blocks).toHaveLength(3)
    expect(blocks).toContainEqual(expect.objectContaining({ type: 'button', props: expect.objectContaining({ link: 'https://pay.example.com/' }) }))
  })
})

describe('Email preview', () => {
  it('shows the subject at a desktop and a phone width, and offers no PDF', async () => {
    stubApi()
    render(<PreviewPane templateId="t1" email revision={0} dirty={false} onSave={() => {}} onClose={() => {}} onSelectElement={() => {}} />)
    const user = userEvent.setup()

    const frame = await screen.findByTitle('Email preview')
    expect(frame).toHaveStyle({ width: '720px' })
    expect(screen.getByText('Invoice INV-1001 & more')).toBeInTheDocument()
    expect(screen.queryByRole('radio', { name: 'PDF' })).not.toBeInTheDocument()

    await user.click(screen.getByRole('radio', { name: 'Phone' }))
    expect(screen.getByTitle('Email preview')).toHaveStyle({ width: '375px' })
  })

  it('reads the subject from the title', () => {
    expect(subjectOf('<title>A &lt;b&gt;</title>')).toBe('A <b>')
  })
})
