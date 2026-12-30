import { render, screen, waitFor, within } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { createMemoryRouter, RouterProvider } from 'react-router'
import { beforeEach, describe, expect, it, vi } from 'vitest'

import { routes } from '@/app/routes'

const json = (body: unknown, status = 200, headers: Record<string, string> = {}) =>
  new Response(JSON.stringify(body), { status, headers: { 'Content-Type': 'application/json', ...headers } })

const bank = { key: 'bank-ai', name: 'Bank AI', provider: 'ollama', models: [{ name: 'm-1', label: '', kind: 'standard', largeForms: false, pictures: false }] }
const documentLayout = { layoutSchemaVersion: 1, body: { blocks: [{ id: 'intro', type: 'text', props: { text: 'Intro' } }, { id: 'end', type: 'text', props: { text: 'End' } }] } }
const emailLayout = { emailSchemaVersion: 1, subject: 'Old subject', blocks: [] }
const answer = {
  id: 'r1', templateId: 't1', connection: 'bank-ai', model: 'm-1', status: 'Succeeded', code: null, message: null, subject: null as string | null, previewText: null as string | null,
  parts: [{ kind: 'heading', text: 'Reminder' }, { kind: 'paragraph', text: 'Dear {{customer.name}}, pay in 7 days. [Your Name]' }], durationMs: 1, requestedAt: '', completedAt: '',
}

function stubApi({ layout = documentLayout as unknown, options = [bank] as unknown[], result = answer as unknown, status = 'Draft' } = {}) {
  const asked: Record<string, unknown>[] = []
  const saved: { layout: Record<string, unknown> }[] = []
  const version = {
    versionId: 'v1', templateId: 't1', versionNumber: status === 'Draft' ? null : 1, status, layout,
    pageSettings: { size: 'A4', orientation: 'portrait', marginsMm: { top: 18, right: 16, bottom: 18, left: 16 } },
    dataSchema: { type: 'object', properties: { customer: { type: 'object', properties: { name: { type: 'string' } } }, dueDate: { type: 'string', format: 'date' }, lines: { type: 'array', items: { type: 'object', properties: { amount: { type: 'number' } } } } } },
    sampleData: { customer: { name: 'Maria Example' } }, updatedAt: '2026-12-29T08:00:00Z',
  }
  vi.stubGlobal(
    'fetch',
    vi.fn(async (url: string, init: RequestInit = {}) => {
      if (url === '/api/health') return json({ status: 'Healthy', totalDurationMs: 1, checks: [] })
      if (url === '/api/v1/templates/t1') return json({ id: 't1', key: 'T', name: 'Letter', kind: 'document', latestPublishedVersion: null, draftVersionId: status === 'Draft' ? 'v1' : null, categoryId: null, categoryName: null })
      if (url === '/api/v1/templates/t1/versions') return json([version])
      if (url === '/api/v1/templates/t1/versions/v1') return json(version, 200, { ETag: '"e1"' })
      if (url === '/api/v1/templates/t1/draft') {
        if (init.method === 'PUT') saved.push(JSON.parse(String(init.body)))
        return json(version, 200, { ETag: '"e1"' })
      }
      if (url === '/api/v1/template-text-options') return json(options)
      if (url === '/api/v1/template-text-requests') {
        asked.push(JSON.parse(String(init.body)))
        return json(result, 202)
      }
      return url.startsWith('/api/v1/document-categories') ? json([]) : json({ title: 'Not found' }, 404)
    }),
  )
  return { asked, saved }
}

async function openDesigner() {
  render(<RouterProvider router={createMemoryRouter(routes, { initialEntries: ['/templates/t1'] })} />)
  return screen.findByRole('toolbar', { name: 'Designer' })
}

async function write(user: ReturnType<typeof userEvent.setup>) {
  await user.click(await screen.findByRole('button', { name: 'Write with AI' }))
  const dialog = await screen.findByRole('dialog', { name: 'Write with AI' })
  await user.type(within(dialog).getByLabelText('What should it say?'), 'A reminder')
  await user.click(within(dialog).getByLabelText('customer.name'))
  await user.click(within(dialog).getByRole('button', { name: 'Write' }))
  return dialog
}

describe('Write with AI (ADR 0093)', { timeout: 20_000 }, () => {
  beforeEach(() => localStorage.clear())

  it('sends names only, blocks a placeholder, and inserts the corrected text after the selection as one undo step', async () => {
    const { asked, saved } = stubApi()
    await openDesigner()
    const user = userEvent.setup()
    await user.click(within(screen.getByRole('tree', { name: 'Elements' })).getByRole('treeitem', { name: /Intro/ }))
    const dialog = await write(user)

    const paragraph = await within(dialog).findByLabelText('Paragraph 2')
    expect(asked).toEqual([
      { templateId: 't1', connection: 'bank-ai', model: 'm-1', language: 'en', tone: 'neutral', length: 'short', description: 'A reminder', fields: [{ path: 'customer.name', type: 'text' }] },
    ])
    const insert = within(dialog).getByRole('button', { name: 'Insert' })
    expect(insert).toBeDisabled()
    expect(within(dialog).getByText(/A placeholder/)).toBeInTheDocument()
    expect(within(dialog).getByText(/You didn’t type this number/)).toBeInTheDocument()

    await user.clear(paragraph)
    await user.click(paragraph)
    await user.paste('Dear {{customer.name}}, please pay soon.')
    expect(insert).toBeEnabled()
    await user.click(insert)

    await user.click(screen.getByRole('button', { name: 'Save draft' }))
    await waitFor(() => expect(saved).toHaveLength(1))
    const texts = (saved[0]!.layout.body as { blocks: { props: { text: string } }[] }).blocks.map((b) => b.props.text)
    expect(texts).toEqual(['Intro', 'Reminder', 'Dear {{customer.name}}, please pay soon.', 'End'])

    await user.click(screen.getByRole('button', { name: 'Undo' }))
    expect(screen.getByRole('button', { name: 'Undo' })).toBeDisabled()
  })

  it('replaces an email’s subject only when the author ticks it', async () => {
    const { saved } = stubApi({ layout: emailLayout, result: { ...answer, subject: 'New subject', previewText: 'New preview', parts: [{ kind: 'paragraph', text: 'Hello' }] } })
    await openDesigner()
    const user = userEvent.setup()
    const dialog = await write(user)

    expect(await within(dialog).findByLabelText('Use this subject')).not.toBeChecked()
    expect(within(dialog).getByText('Now: Old subject')).toBeInTheDocument()
    expect(within(dialog).getByLabelText('Use this preview text')).toBeChecked() // there was none
    await user.click(within(dialog).getByRole('button', { name: 'Insert' }))
    await user.click(screen.getByRole('button', { name: 'Save draft' }))
    await waitFor(() => expect(saved).toHaveLength(1))
    expect(saved[0]!.layout).toMatchObject({ subject: 'Old subject', previewText: 'New preview' })
  })

  it('shows why nothing was written, and keeps the description', async () => {
    stubApi({ result: { ...answer, status: 'Failed', code: 'ai.use_not_allowed', message: 'Not allowed.', parts: [] } })
    await openDesigner()
    const dialog = await write(userEvent.setup())
    expect(await within(dialog).findByRole('alert')).toHaveTextContent('Not allowed.')
    expect(within(dialog).getByLabelText('What should it say?')).toHaveValue('A reminder')
  })

  it('offers no fields inside lists, and says when a cloud provider gets the text', async () => {
    stubApi({ options: [{ ...bank, provider: 'openai' }] })
    await openDesigner()
    await userEvent.click(await screen.findByRole('button', { name: 'Write with AI' }))
    const dialog = await screen.findByRole('dialog', { name: 'Write with AI' })
    expect(within(dialog).getAllByRole('checkbox')).toHaveLength(2)
    expect(within(dialog).getByText(/outside the bank/)).toBeInTheDocument()
  })

  it.each([
    ['no connection allows it', { options: [] as unknown[] }],
    ['the version is published', { status: 'Published' }],
  ])('has no button when %s', async (_, setup) => {
    stubApi(setup)
    await openDesigner()
    await waitFor(() => expect(screen.getByRole('toolbar', { name: 'Designer' })).toBeInTheDocument())
    await new Promise((resolve) => setTimeout(resolve, 50))
    expect(screen.queryByRole('button', { name: 'Write with AI' })).not.toBeInTheDocument()
  })
})
