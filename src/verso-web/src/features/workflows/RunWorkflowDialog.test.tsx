import { cleanup, render, screen, waitFor } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { MemoryRouter } from 'react-router'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'

import { dataAt, RunWorkflowDialog } from './RunWorkflowDialog'

const json = (body: unknown, status = 200) => new Response(JSON.stringify(body), { status, headers: { 'Content-Type': 'application/json' } })
const submission = { executionId: 'e-123', status: 'Queued', workflowKey: 'invoice-standard', workflowVersion: 1, correlationId: 'c' }

let fetchMock: ReturnType<typeof vi.fn>
const closed = vi.fn()

function openDialog(settings: { ask: string | null; field: string }) {
  const manualRun = { ...settings, start: 'by-hand', title: 'By hand' }
  render(
    <MemoryRouter>
      <RunWorkflowDialog workflowKey="invoice-standard" workflowName="Invoice standard" manualRun={manualRun} open onOpenChange={closed} />
    </MemoryRouter>,
  )
}

/** The JSON body and headers of the n-th request sent. */
const sent = (n = 0) => {
  const [url, init] = fetchMock.mock.calls[n] as [string, RequestInit]
  return { url, body: JSON.parse(init.body as string) as unknown, headers: new Headers(init.headers) }
}

beforeEach(() => {
  fetchMock = vi.fn(async () => json(submission, 202))
  vi.stubGlobal('fetch', fetchMock)
})

afterEach(() => {
  cleanup()
  vi.unstubAllGlobals()
  closed.mockReset()
})

describe('dataAt', () => {
  it('nests the value under a dotted path', () => {
    expect(dataAt('invoice.number', 'INV-1')).toEqual({ invoice: { number: 'INV-1' } })
  })

  it('puts the value at the top level for a one-part path', () => {
    expect(dataAt('input', 'x')).toEqual({ input: 'x' })
  })

  it('keeps a value under a __proto__ field as ordinary data', () => {
    expect(JSON.stringify(dataAt('__proto__', 'x'))).toBe('{"__proto__":"x"}')
    expect(JSON.stringify(dataAt('a.__proto__.b', 'x'))).toBe('{"a":{"__proto__":{"b":"x"}}}')
  })
})

describe('RunWorkflowDialog', () => {
  it('asks for the value and submits it as text under the field, with an idempotency key', async () => {
    openDialog({ ask: 'Invoice number', field: 'invoice.reference' })
    const user = userEvent.setup()
    const run = screen.getByRole('button', { name: 'Start run' })
    expect(run).toBeDisabled()

    await user.type(screen.getByLabelText('Invoice number'), '  INV-1  ')
    await user.click(run)

    await screen.findByRole('link', { name: 'Open the run' })
    const request = sent()
    expect(request.url).toBe('/api/v1/workflows/invoice-standard/executions')
    expect(request.body).toEqual({ data: { invoice: { reference: 'INV-1' } }, start: 'by-hand' })
    expect(request.headers.get('Idempotency-Key')).toMatch(/^[0-9a-f-]{36}$/)
    expect(screen.getByRole('link', { name: 'Open the run' })).toHaveAttribute('href', '/executions/e-123')
  })

  it('keeps Start run disabled while the value is only spaces', async () => {
    openDialog({ ask: 'Invoice number', field: 'input' })
    await userEvent.setup().type(screen.getByLabelText('Invoice number'), '   ')
    expect(screen.getByRole('button', { name: 'Start run' })).toBeDisabled()
  })

  it('asks for a confirmation and starts the run with no data when nothing is asked', async () => {
    openDialog({ ask: null, field: 'input' })
    const user = userEvent.setup()
    expect(screen.getByText(/starts a new run of this workflow with no data/i)).toBeInTheDocument()

    await user.click(screen.getByRole('button', { name: 'Start run' }))

    await screen.findByRole('link', { name: 'Open the run' })
    expect(sent().body).toEqual({ data: {}, start: 'by-hand' })
  })

  it('shows the problem the API returns and lets the person try again with the same key', async () => {
    fetchMock.mockResolvedValueOnce(json({ title: 'Conflict', detail: 'The workflow is deactivated.' }, 409))
    openDialog({ ask: 'Invoice number', field: 'input' })
    const user = userEvent.setup()
    await user.type(screen.getByLabelText('Invoice number'), 'INV-1')
    await user.click(screen.getByRole('button', { name: 'Start run' }))

    expect(await screen.findByRole('alert')).toHaveTextContent('The workflow is deactivated.')

    await user.click(screen.getByRole('button', { name: 'Start run' }))
    await screen.findByRole('link', { name: 'Open the run' })
    expect(sent(1).headers.get('Idempotency-Key')).toBe(sent(0).headers.get('Idempotency-Key'))
  })

  it('keeps the idempotency key when the same value is typed again after a failure', async () => {
    fetchMock.mockResolvedValueOnce(json({ title: 'The API did not respond.' }, 503))
    openDialog({ ask: 'Invoice number', field: 'input' })
    const user = userEvent.setup()
    const box = screen.getByLabelText('Invoice number')
    await user.type(box, 'INV-1')
    await user.click(screen.getByRole('button', { name: 'Start run' }))
    await screen.findByRole('alert')

    await user.clear(box)
    await user.type(box, 'INV-1')
    await user.click(screen.getByRole('button', { name: 'Start run' }))
    await waitFor(() => expect(fetchMock).toHaveBeenCalledTimes(2))
    expect(sent(1).headers.get('Idempotency-Key')).toBe(sent(0).headers.get('Idempotency-Key'))
  })

  it('uses a new idempotency key when the value changes after a failure', async () => {
    fetchMock.mockResolvedValueOnce(json({ title: 'The API did not respond.' }, 503))
    openDialog({ ask: 'Invoice number', field: 'input' })
    const user = userEvent.setup()
    const box = screen.getByLabelText('Invoice number')
    await user.type(box, 'INV-1')
    await user.click(screen.getByRole('button', { name: 'Start run' }))
    await screen.findByRole('alert')

    await user.type(box, '2')
    await user.click(screen.getByRole('button', { name: 'Start run' }))
    await waitFor(() => expect(fetchMock).toHaveBeenCalledTimes(2))
    expect(sent(1).body).toEqual({ data: { input: 'INV-12' }, start: 'by-hand' })
    expect(sent(1).headers.get('Idempotency-Key')).not.toBe(sent(0).headers.get('Idempotency-Key'))
  })
})
