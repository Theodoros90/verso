import { render, screen, waitFor, within } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { createMemoryRouter, RouterProvider } from 'react-router'
import { describe, expect, it, vi } from 'vitest'

import { routes } from '@/app/routes'
import type { AssistantDto, AssistantMessageDto } from '@/lib/api/generated'

import { AnswerText } from './AnswerText'

const json = (body: unknown, status = 200) => new Response(JSON.stringify(body), { status, headers: { 'Content-Type': 'application/json' } })

const RUN = '0193f0aa-0000-7000-8000-000000000001'

const message = (extra: Partial<AssistantMessageDto> = {}): AssistantMessageDto => ({
  id: 'm1',
  conversationId: 'c1',
  question: 'Why did today’s runs fail?',
  status: 'Succeeded',
  answer: 'The relay refused **3 messages**.\n\n- Check `SPF`\n- Retry the run\n\n<img src=x onerror="alert(1)">',
  actions: [
    { kind: 'retry-run', id: RUN, label: 'Retry run: Invoices, Failed' },
    { kind: 'open-run', id: RUN, label: 'Open run: Invoices, Failed' },
  ],
  dropped: 0,
  code: null,
  message: null,
  durationMs: 1200,
  askedAt: '2026-12-14T09:00:00Z',
  completedAt: '2026-12-14T09:00:02Z',
  ...extra,
})

const assistant = (extra: Partial<AssistantDto> = {}): AssistantDto => ({
  enabled: true,
  model: 'qwen2.5:7b-instruct',
  provider: null,
  seen: { templates: 4, workflows: 3, runs24h: 26, problems24h: 2, archived30d: 120, runData: true },
  conversation: [],
  ...extra,
})

type Call = { url: string; method: string; body: unknown }

function stubApi(page: AssistantDto, answers: AssistantMessageDto[] = [], failedChecks: number[] = []) {
  const calls: Call[] = []
  vi.stubGlobal(
    'fetch',
    vi.fn((input: RequestInfo | URL, init?: RequestInit) => {
      const url = String(input)
      const method = init?.method ?? 'GET'
      calls.push({ url, method, body: init?.body ? JSON.parse(String(init.body)) : undefined })
      if (url.endsWith('/api/v1/assistant') && method === 'GET') return Promise.resolve(json(page))
      if (url.endsWith('/api/v1/assistant/messages') && method === 'POST') return Promise.resolve(json(answers.shift() ?? message(), 202))
      if (url.includes('/api/v1/assistant/messages/') && failedChecks.length) return Promise.resolve(json({ title: 'Server error' }, failedChecks.shift()))
      if (url.includes('/api/v1/assistant/messages/')) return Promise.resolve(json(answers.shift() ?? message()))
      if (url.includes('/retry')) return Promise.resolve(json({ id: RUN, status: 'Queued' }, 202))
      return Promise.resolve(json({ status: 'Healthy', totalDurationMs: 1, checks: [] }))
    }),
  )
  return calls
}

function renderPage() {
  const router = createMemoryRouter(routes, { initialEntries: ['/assistant'] })
  render(<RouterProvider router={router} />)
  return router
}

describe('AssistantPage', () => {
  it('says where the answers come from: the bank, or a cloud provider outside it', async () => {
    stubApi(assistant({ provider: 'azure-openai', model: 'gpt-main' }))
    renderPage()
    expect(await screen.findByText(/go to Azure OpenAI, outside the bank \(gpt-main\)/)).toBeInTheDocument()
    expect(screen.queryByText(/your bank’s own model server/)).not.toBeInTheDocument()
  })

  it('says when it is not set up and takes no question', async () => {
    stubApi(assistant({ enabled: false, model: null }))
    renderPage()

    expect(await screen.findByText(/The assistant is not set up/)).toBeInTheDocument()
    expect(screen.getByRole('textbox', { name: 'Message' })).toBeDisabled()
    expect(screen.getByRole('button', { name: /Send/ })).toBeDisabled()
    for (const chip of within(screen.getByRole('group', { name: 'Suggested questions' })).getAllByRole('button')) expect(chip).toBeDisabled()
  })

  it('greets the person, shows what it can see, and asks a suggested question', async () => {
    const calls = stubApi(assistant())
    renderPage()

    expect(await screen.findByText(/Hi Alex\./)).toBeInTheDocument()
    expect(screen.getByText(/There are 2 failed or rejected runs in the last/)).toBeInTheDocument()
    const context = screen.getByRole('complementary', { name: 'Assistant context' })
    expect(within(context).getByText('26 runs, 2 failed or rejected')).toBeInTheDocument()
    expect(within(context).getByText(/personal data masked/)).toBeInTheDocument()
    expect(within(context).getByText(/qwen2.5:7b-instruct/)).toBeInTheDocument()

    await userEvent.click(screen.getByRole('button', { name: 'Why did today’s runs fail?' }))

    const asked = calls.find((c) => c.method === 'POST' && c.url.endsWith('/assistant/messages'))
    expect(asked?.body).toEqual({ conversationId: null, question: 'Why did today’s runs fail?' })
    expect(await screen.findByText('3 messages')).toHaveProperty('tagName', 'STRONG')
    expect(screen.getByText('SPF')).toHaveProperty('tagName', 'CODE')
    expect(screen.getByText('<img src=x onerror="alert(1)">')).toBeInTheDocument() // shown as text, never as HTML
    expect(document.querySelector('img')).toBeNull()
    expect(screen.getByRole('link', { name: /Open run: Invoices, Failed/ })).toHaveAttribute('href', `/executions/${RUN}`)
  })

  it('retries a failed run only after the person confirms', async () => {
    const calls = stubApi(assistant({ conversation: [message()] }))
    renderPage()

    await userEvent.click(await screen.findByRole('button', { name: /Retry run: Invoices, Failed…/ }))
    const dialog = await screen.findByRole('dialog', { name: 'Retry this run?' })
    expect(calls.some((c) => c.url.includes('/retry'))).toBe(false)

    await userEvent.click(within(dialog).getByRole('button', { name: /Retry run/ }))

    await waitFor(() => expect(calls.some((c) => c.method === 'POST' && c.url.endsWith(`/api/v1/executions/${RUN}/retry`))).toBe(true))
    expect(await screen.findByRole('button', { name: /Retry queued/ })).toBeDisabled()
  })

  it('continues the restored conversation, waits for the answer, and starts a new one on request', async () => {
    const queued = message({ id: 'm2', question: 'And how do I fix it?', status: 'Queued', answer: null, actions: [] })
    const answered = message({ id: 'm2', question: 'And how do I fix it?', answer: 'Update the SPF record.', actions: [] })
    const calls = stubApi(assistant({ conversation: [message()] }), [queued, answered])
    renderPage()

    await userEvent.type(await screen.findByRole('textbox', { name: 'Message' }), 'And how do I fix it?{Enter}')

    expect(calls.find((c) => c.method === 'POST' && c.url.endsWith('/assistant/messages'))?.body).toEqual({ conversationId: 'c1', question: 'And how do I fix it?' })
    expect(await screen.findByRole('status', { name: 'The assistant is answering' })).toBeInTheDocument()
    expect(await screen.findByText('Update the SPF record.', {}, { timeout: 3000 })).toBeInTheDocument()

    await userEvent.click(screen.getByRole('button', { name: /New conversation/ }))
    expect(screen.queryByText('Update the SPF record.')).not.toBeInTheDocument()
    await userEvent.click(screen.getByRole('button', { name: 'Translate the payment terms into Greek' }))
    await waitFor(() =>
      expect(calls.filter((c) => c.method === 'POST' && c.url.endsWith('/assistant/messages')).at(-1)?.body).toEqual({
        conversationId: null,
        question: 'Translate the payment terms into Greek',
      }),
    )
  })

  it('keeps waiting when a status check fails while the server is busy, but stops on a 404', async () => {
    const queued = message({ id: 'm2', question: 'Slow one', status: 'Queued', answer: null, actions: [] })
    const answered = message({ id: 'm2', question: 'Slow one', answer: 'Done at last.', actions: [] })
    stubApi(assistant(), [queued, answered], [500, 503])
    renderPage()

    await userEvent.type(await screen.findByRole('textbox', { name: 'Message' }), 'Slow one{Enter}')

    expect(await screen.findByText('Done at last.', {}, { timeout: 6000 })).toBeInTheDocument()
    expect(screen.queryByText(/could not be sent|An error occurred/)).not.toBeInTheDocument()
  })

  it('stops waiting when the answer is gone (404)', async () => {
    const queued = message({ id: 'm2', question: 'Gone', status: 'Queued', answer: null, actions: [] })
    stubApi(assistant(), [queued], [404])
    renderPage()

    await userEvent.type(await screen.findByRole('textbox', { name: 'Message' }), 'Gone{Enter}')

    expect(await screen.findByText(/Server error/, {}, { timeout: 4000 })).toBeInTheDocument()
  })

  it('shows Verso’s message when the model could not answer', async () => {
    stubApi(assistant({ conversation: [message({ status: 'Failed', answer: null, actions: [], code: 'ai.bad_answer', message: 'The model did not answer in the form Verso asked for.' })] }))
    renderPage()

    expect(await screen.findByRole('alert')).toHaveTextContent('The model did not answer in the form Verso asked for.')
  })
})

describe('AnswerText', () => {
  it('keeps single line breaks inside a paragraph and builds lists from "- " lines', () => {
    render(<AnswerText text={'First line\nsecond line\n\n- one\n- two'} />)
    expect(screen.getAllByRole('listitem').map((li) => li.textContent)).toEqual(['one', 'two'])
    expect(screen.getByText('First line').parentElement?.querySelector('br')).not.toBeNull()
  })
})
