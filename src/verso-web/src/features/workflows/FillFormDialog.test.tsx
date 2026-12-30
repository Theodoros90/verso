import { cleanup, render, screen, waitFor, within } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { MemoryRouter } from 'react-router'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'

import type { FormRunDto } from '@/lib/api/generated'

import { FillFormDialog, formData } from './FillFormDialog'
import { formField } from './form/formModel'

const json = (body: unknown, status = 200) => new Response(JSON.stringify(body), { status, headers: { 'Content-Type': 'application/json' } })
const submission = { executionId: 'e-123', status: 'Queued', workflowKey: 'invoice-request', workflowVersion: 1, correlationId: 'c' }

const form: FormRunDto = {
  name: 'Invoice request',
  start: 'form',
  fields: [
    formField({ label: 'Invoice number', path: 'invoice.number', type: 'text', required: true, options: [] }),
    formField({ label: 'Invoice date', path: 'invoice.date', type: 'date', required: true, options: [] }),
    formField({ label: 'Amount', path: 'totals.gross', type: 'number', required: false, options: [] }),
    formField({ label: 'Currency', path: 'invoice.currency', type: 'choice', required: true, options: ['EUR', 'USD'] }),
    formField({ label: 'Urgent', path: 'urgent', type: 'yes-no', required: false, options: [] }),
  ],
}

let fetchMock: ReturnType<typeof vi.fn>

function openDialog() {
  render(
    <MemoryRouter>
      <FillFormDialog workflowKey="invoice-request" workflowName="Invoice request flow" form={form} open onOpenChange={vi.fn()} />
    </MemoryRouter>,
  )
}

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
})

describe('formData', () => {
  it('puts each answer under its path with its type, leaving out empty ones', () => {
    expect(formData(form.fields, { 'invoice.number': ' INV-1 ', 'invoice.date': '2026-12-31', 'totals.gross': '', 'invoice.currency': 'EUR', urgent: true })).toEqual({
      invoice: { number: 'INV-1', date: '2026-12-31', currency: 'EUR' },
      urgent: true,
    })
    expect(formData([form.fields[2]!], { 'totals.gross': '12.50' })).toEqual({ totals: { gross: 12.5 } })
  })

  it('sends yes / no as false when it is not ticked', () => {
    expect(formData([form.fields[4]!], {})).toEqual({ urgent: false })
  })
})

describe('FillFormDialog', () => {
  it('shows the form, names the missing required answers, and sends nothing until they are given', async () => {
    openDialog()
    const user = userEvent.setup()
    expect(screen.getByRole('dialog', { name: 'Invoice request' })).toBeInTheDocument()

    await user.click(screen.getByRole('button', { name: 'Send' }))

    expect(screen.getAllByText('Required.')).toHaveLength(3)
    expect(fetchMock).not.toHaveBeenCalled()
  })

  it('submits the answers as run data with an idempotency key, and links the run', async () => {
    openDialog()
    const user = userEvent.setup()
    await user.type(screen.getByLabelText('Invoice number *'), 'INV-1')
    await user.type(screen.getByLabelText('Invoice date *'), '2026-12-31')
    await user.type(screen.getByLabelText('Amount'), '99.5')
    await user.selectOptions(screen.getByLabelText('Currency *'), 'USD')
    await user.click(screen.getByRole('switch', { name: 'Urgent' }))
    await user.click(screen.getByRole('button', { name: 'Send' }))

    await screen.findByRole('link', { name: 'Open the run' })
    const request = sent()
    expect(request.url).toBe('/api/v1/workflows/invoice-request/executions')
    expect(request.body).toEqual({ data: { invoice: { number: 'INV-1', date: '2026-12-31', currency: 'USD' }, totals: { gross: 99.5 }, urgent: true }, start: 'form' })
    expect(request.headers.get('Idempotency-Key')).toMatch(/^[0-9a-f-]{36}$/)
  })

  it('shows the problem the API returns and sends the same answers again with the same key', async () => {
    fetchMock.mockResolvedValueOnce(json({ title: 'Conflict', detail: 'The workflow is deactivated.' }, 409))
    openDialog()
    const user = userEvent.setup()
    await user.type(screen.getByLabelText('Invoice number *'), 'INV-1')
    await user.type(screen.getByLabelText('Invoice date *'), '2026-12-31')
    await user.selectOptions(screen.getByLabelText('Currency *'), 'EUR')
    await user.click(screen.getByRole('button', { name: 'Send' }))
    expect(await screen.findByRole('alert')).toHaveTextContent('The workflow is deactivated.')

    await user.click(screen.getByRole('button', { name: 'Send' }))
    await waitFor(() => expect(fetchMock).toHaveBeenCalledTimes(2))
    expect(sent(1).headers.get('Idempotency-Key')).toBe(sent(0).headers.get('Idempotency-Key'))
  })
})

describe('FillFormDialog with Show when, repeating sections and files (ADR 0070)', () => {
  const richForm: FormRunDto = {
    name: 'Account opening',
    start: 'form',
    fields: [
      formField({ label: 'Urgent', path: 'urgent', type: 'yes-no' }),
      formField({ label: 'Reason', path: 'reason', type: 'text', required: true, showField: 'urgent', showOp: 'equals', showValue: 'true' }),
      formField({ label: 'Holders', path: 'holders', type: 'list', min: 1, max: 2 }),
      formField({ label: 'Name', path: 'name', type: 'text', required: true, section: 'holders' }),
      formField({ label: 'ID scan', path: 'idScan', type: 'file', accept: ['.pdf'], maxBytes: 1_048_576 }),
    ],
  }

  function openRich() {
    render(
      <MemoryRouter>
        <FillFormDialog workflowKey="account-opening" workflowName="Account opening" form={richForm} open onOpenChange={vi.fn()} />
      </MemoryRouter>,
    )
  }

  it('asks a field only when the earlier answer shows it, and leaves hidden answers out', async () => {
    openRich()
    const user = userEvent.setup()
    expect(screen.queryByLabelText('Reason *')).not.toBeInTheDocument()

    await user.click(screen.getByRole('switch', { name: 'Urgent' }))
    await user.type(screen.getByLabelText('Reason *'), 'Court date')
    await user.click(screen.getByRole('switch', { name: 'Urgent' }))

    expect(screen.queryByLabelText('Reason *')).not.toBeInTheDocument()
    expect(formData(richForm.fields, { urgent: false, reason: 'Court date', holders: [] })).toEqual({ urgent: false, holders: [] }) // min 1: the empty list is sent so the step names it
  })

  it('repeats a section, sends its items as a list, and uploads a file before sending', async () => {
    fetchMock.mockImplementation(async (url: string) =>
      url.includes('/form-files') ? json({ id: 'f-1', fileName: 'id.pdf', contentType: 'application/pdf', size: 2048, sha256: 'a'.repeat(64) }, 201) : json(submission, 202),
    )
    openRich()
    const user = userEvent.setup()
    await user.type(within(screen.getByRole('group', { name: 'Holders 1' })).getByLabelText('Name *'), 'Ann')
    await user.click(screen.getByRole('button', { name: 'Add holders' }))
    await user.type(within(screen.getByRole('group', { name: 'Holders 2' })).getByLabelText('Name *'), 'Ben')
    expect(screen.getByRole('button', { name: 'Add holders' })).toBeDisabled() // at most 2
    await user.upload(screen.getByLabelText('ID scan'), new File(['%PDF-1.4'], 'id.pdf', { type: 'application/pdf' }))
    await screen.findByText(/id\.pdf/)
    await user.click(screen.getByRole('button', { name: 'Send' }))

    await screen.findByRole('link', { name: 'Open the run' })
    expect((fetchMock.mock.calls[0] as [string])[0]).toBe('/api/v1/workflows/account-opening/form-files?field=idScan&start=form')
    const [, init] = fetchMock.mock.calls[1] as [string, RequestInit]
    expect(JSON.parse(init.body as string)).toEqual({
      data: { urgent: false, holders: [{ name: 'Ann' }, { name: 'Ben' }], idScan: { id: 'f-1', fileName: 'id.pdf', contentType: 'application/pdf', size: 2048, sha256: 'a'.repeat(64) } },
      start: 'form',
    })
  })
})
