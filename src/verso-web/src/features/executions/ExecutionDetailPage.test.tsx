import { render, screen, waitFor, within } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { createMemoryRouter, RouterProvider } from 'react-router'
import { beforeEach, describe, expect, it, vi } from 'vitest'

import { routes } from '@/app/routes'
import type { ExecutionDto, ExecutionEventDto, ExecutionStepDto } from '@/lib/api/generated'

// A fake hub: tests push notifications to the registered handlers and simulate a reconnect.
const handlers = new Map<string, (msg: unknown) => void>()
const hubState = { invoked: [] as unknown[][], reconnected: null as null | (() => void) }

vi.mock('@microsoft/signalr', () => {
  class FakeConnection {
    state = 'Disconnected'
    async start() {
      this.state = 'Connected'
    }
    on(name: string, fn: (msg: unknown) => void) {
      handlers.set(name, fn)
    }
    off(name: string) {
      handlers.delete(name)
    }
    onreconnected(fn: () => void) {
      hubState.reconnected = fn
    }
    async invoke(...args: unknown[]) {
      hubState.invoked.push(args)
    }
  }
  class HubConnectionBuilder {
    withUrl() {
      return this
    }
    withAutomaticReconnect() {
      return this
    }
    configureLogging() {
      return this
    }
    build() {
      return new FakeConnection()
    }
  }
  return { HubConnectionBuilder, HubConnectionState: { Connected: 'Connected', Disconnected: 'Disconnected' }, LogLevel: { Warning: 3 } }
})

const json = (body: unknown, status = 200) => new Response(JSON.stringify(body), { status, headers: { 'Content-Type': 'application/json' } })

const step = (nodeId: string, type: string, status: string, extra: Partial<ExecutionStepDto> = {}): ExecutionStepDto => ({
  nodeId,
  type,
  title: { trigger: 'API trigger', validate: 'Validate invoice data', pdf: 'Generate invoice PDF', archive: 'Archive' }[nodeId] ?? nodeId,
  sequence: 1,
  status,
  outputPort: null,
  attempt: 1,
  startedAt: null,
  completedAt: null,
  durationMs: null,
  error: null,
  result: null,
  iteration: 0,
  ...extra,
})

const event = (id: number, type: string, nodeId: string | null = null): ExecutionEventDto => ({
  id,
  executionId: 'x1',
  nodeId,
  type,
  occurredAt: '2026-11-10T09:00:00Z',
  data: null,
})

function execution(status: string, steps: ExecutionStepDto[], extra: Partial<ExecutionDto> = {}): ExecutionDto {
  return {
    id: 'x1',
    status,
    workflow: { id: 'w1', key: 'invoice-standard', version: 3, versionId: 'wv1' },
    templateVersions: {},
    idempotencyKey: 'key-1',
    correlationId: 'corr-1',
    inputHash: 'a'.repeat(64),
    submittedAt: '2026-11-10T09:00:00Z',
    submittedBy: 'dev.user',
    startedAt: '2026-11-10T09:00:01Z',
    completedAt: null,
    attempt: 1,
    failureCode: null,
    failureMessage: null,
    steps,
    documents: [],
    ...extra,
  }
}

interface Api {
  current: ExecutionDto
  events: ExecutionEventDto[]
  inputStatus: number
  decisions: { url: string; body: unknown }[]
  requested: string[]
}

function stubApi(initial: ExecutionDto, events: ExecutionEventDto[]): Api {
  const api: Api = { current: initial, events, inputStatus: 200, decisions: [], requested: [] }
  vi.stubGlobal(
    'fetch',
    vi.fn(async (url: string, init?: RequestInit) => {
      api.requested.push(url)
      if (url === '/api/health') return json({ status: 'Healthy', totalDurationMs: 1, checks: [] })
      if (url.startsWith('/api/v1/executions/x1/reviews/') && init?.method === 'POST') {
        api.decisions.push({ url, body: JSON.parse(String(init?.body)) })
        return json(api.current, 202)
      }
      if (url.startsWith('/api/v1/executions/x1/approvals/')) {
        api.decisions.push({ url, body: JSON.parse(String(init?.body)) })
        return json(api.current, 202)
      }
      if (url === '/api/v1/executions/x1') return json(api.current)
      if (url.startsWith('/api/v1/executions/x1/events')) {
        const after = Number(new URL(url, 'http://x').searchParams.get('after'))
        return json(api.events.filter((e) => e.id > after))
      }
      if (url === '/api/v1/executions/x1/input') {
        return api.inputStatus === 200
          ? json({ executionId: 'x1', inputHash: 'a'.repeat(64), data: { invoice: { number: 'INV-1' } } })
          : json({ code: 'forbidden', title: 'Forbidden', detail: 'Reading submitted data requires the Auditor or Admin role.' }, api.inputStatus)
      }
      return json({ title: 'Not found' }, 404)
    }),
  )
  return api
}

const open = () => render(<RouterProvider router={createMemoryRouter(routes, { initialEntries: ['/executions/x1'] })} />)
const statusOf = (name: string) => within(screen.getByRole('list', { name: 'Steps' })).getByText(name).closest('li')!.getAttribute('data-status')

describe('Execution detail', () => {
  beforeEach(() => {
    handlers.clear()
    hubState.invoked = []
  })

  it('follows a run live: a notification makes it re-read, and only the events it has not seen are requested', async () => {
    const api = stubApi(
      execution('Running', [step('trigger', 'api-trigger', 'Succeeded', { outputPort: 'out' }), step('validate', 'validate', 'Running'), step('pdf', 'generate-pdf', 'Pending')]),
      [event(1, 'Submitted'), event(2, 'Started'), event(3, 'StepStarted', 'validate')],
    )
    open()

    await screen.findByRole('list', { name: 'Steps' })
    expect(statusOf('Validate invoice data')).toBe('Running')
    expect(statusOf('Generate invoice PDF')).toBe('Pending')
    expect(screen.getByText('Updating live')).toBeInTheDocument()
    await vi.waitFor(() => expect(hubState.invoked).toContainEqual(['SubscribeExecution', 'x1']))

    api.current = execution(
      'Succeeded',
      [step('trigger', 'api-trigger', 'Succeeded'), step('validate', 'validate', 'Succeeded', { outputPort: 'valid' }), step('pdf', 'generate-pdf', 'Succeeded', { outputPort: 'success' })],
      { completedAt: '2026-11-10T09:00:04Z' },
    )
    api.events.push(event(4, 'StepSucceeded', 'validate'), event(5, 'Succeeded'))
    handlers.get('ExecutionUpdated')!({ executionId: 'x1', status: 'Succeeded', eventId: 5 })

    await waitFor(() => expect(statusOf('Validate invoice data')).toBe('Succeeded'))
    expect(statusOf('Generate invoice PDF')).toBe('Succeeded')
    expect(screen.queryByText('Updating live')).not.toBeInTheDocument()
    expect(api.requested).toContain('/api/v1/executions/x1/events?after=3') // caught up from the last event seen
    const activity = within(screen.getByRole('list', { name: 'Activity' })).getAllByRole('listitem')
    expect(activity.map((li) => li.textContent)).toHaveLength(5) // each event once
  })

  it('ignores notifications about other executions', async () => {
    const api = stubApi(execution('Running', [step('trigger', 'api-trigger', 'Running')]), [event(1, 'Submitted')])
    open()
    await screen.findByRole('list', { name: 'Steps' })
    const before = api.requested.length

    handlers.get('ExecutionUpdated')!({ executionId: 'someone-else' })
    await new Promise((resolve) => setTimeout(resolve, 250))

    expect(api.requested.length).toBe(before)
  })

  it('after a reconnect it joins the group again and catches up on what it missed', async () => {
    const api = stubApi(execution('Running', [step('trigger', 'api-trigger', 'Running')]), [event(1, 'Submitted')])
    open()
    await screen.findByRole('list', { name: 'Steps' })
    await vi.waitFor(() => expect(hubState.invoked.filter((c) => c[0] === 'SubscribeExecution')).toHaveLength(1))

    // While disconnected the run finished; no notification could arrive.
    api.current = execution('Succeeded', [step('trigger', 'api-trigger', 'Succeeded')], { completedAt: '2026-11-10T09:00:04Z' })
    api.events.push(event(2, 'StepSucceeded', 'trigger'), event(3, 'Succeeded'))
    hubState.reconnected!()

    await waitFor(() => expect(statusOf('API trigger')).toBe('Succeeded'))
    expect(hubState.invoked.filter((c) => c[0] === 'SubscribeExecution')).toHaveLength(2)
    expect(within(screen.getByRole('list', { name: 'Activity' })).getAllByRole('listitem')).toHaveLength(3)
  })

  it('shows what a Rejected run found wrong, without offering a retry', async () => {
    stubApi(
      execution(
        'Rejected',
        [
          step('trigger', 'api-trigger', 'Succeeded'),
          step('validate', 'validate', 'Succeeded', {
            outputPort: 'invalid',
            result: { issues: [{ path: 'customer.name', rule: 'required', message: 'missing or empty' }, { path: 'invoice.date', rule: 'type:date', message: 'expected YYYY-MM-DD' }] } as never,
          }),
          step('pdf', 'generate-pdf', 'Skipped'),
        ],
        { failureCode: 'data.invalid', failureMessage: "The data failed 2 validation rule(s) in step 'Validate invoice data'.", completedAt: '2026-11-10T09:00:02Z' },
      ),
      [],
    )
    open()

    expect(await screen.findByText(/Rejected: the data needs correcting/)).toBeInTheDocument()
    const problems = screen.getByRole('list', { name: 'Problems found in Validate invoice data' })
    expect(within(problems).getAllByRole('listitem').map((li) => li.textContent)).toEqual([
      'customer.name [required]: missing or empty',
      'invoice.date [type:date]: expected YYYY-MM-DD',
    ])
    expect(statusOf('Generate invoice PDF')).toBe('Skipped')
    expect(screen.queryByRole('button', { name: /Retry/ })).not.toBeInTheDocument()
  })

  it.each([
    ['get-sharepoint-file', 'SharePoint'],
    ['get-azure-blob-file', 'Azure Blob Storage'],
    ['s3-folder', 'Amazon S3'],
    ['get-s3-file', 'Amazon S3'],
  ])('names the file a %s step brought in', async (type, from) => {
    stubApi(
      execution('Succeeded', [
        step('get', type, 'Succeeded', {
          title: 'Get contract',
          outputPort: 'found',
          result: { fileName: 'contract.pdf', contentType: 'application/pdf', size: 2048, sha256: 'b'.repeat(64) } as never,
        }),
      ]),
      [],
    )
    open()

    expect((await screen.findByText(new RegExp(`File from ${from}:`))).textContent).toBe(`File from ${from}: contract.pdf (2.0 KB)`)
  })

  it('names the uploaded file and its size on a File upload step, and nothing else of the result', async () => {
    stubApi(
      execution('Succeeded', [
        step('upload', 'file-upload', 'Succeeded', {
          title: 'File upload',
          outputPort: 'out',
          result: { fileName: 'customers.csv', contentType: 'text/csv', size: 2048, sha256: 'b'.repeat(64) } as never,
        }),
      ]),
      [],
    )
    open()

    const line = await screen.findByText(/Uploaded file:/)
    expect(line.textContent).toBe('Uploaded file: customers.csv (2.0 KB)')
    expect(screen.queryByText('b'.repeat(64))).not.toBeInTheDocument()
  })

  it('says what Wait for branches merged from Branch A, and whose document continues', async () => {
    stubApi(
      execution('Succeeded', [
        step('join', 'wait-branches', 'Succeeded', {
          title: 'Wait for branches',
          outputPort: 'out',
          result: { branches: 2, data: 'merge', merged: 2, fromA: ['account', 'customer.segment'], document: 'a' } as never,
        }),
        step('join2', 'wait-branches', 'Succeeded', { title: 'Old join', outputPort: 'out', result: { branches: 2, data: 'branch-b' } as never }),
      ]),
      [],
    )
    open()

    const line = await screen.findByText(/Merged 2 values from Branch A/)
    expect(line.textContent).toBe('Merged 2 values from Branch A into Branch B’s data. Branch A’s document continues.')
    expect(screen.getByText('account, customer.segment')).toBeInTheDocument()
    expect(screen.getByText('Continued with Branch B’s data.')).toBeInTheDocument()
  })

  it('lists the attachments an Email inbox step kept, with sizes, and the ones it refused, with the reason', async () => {
    stubApi(
      execution('Succeeded', [
        step('trigger', 'email-inbox', 'Succeeded', {
          title: 'Email inbox',
          outputPort: 'out',
          result: {
            attachments: 2,
            files: [{ fileName: 'invoice.pdf', size: 2048 }, { fileName: 'lines.csv', size: 512 }],
            rejected: [{ name: 'run-me.exe', reason: 'upload.type_not_allowed' }],
          } as never,
        }),
      ]),
      [],
    )
    open()

    const line = await screen.findByText(/Attachments:/)
    expect(line.textContent).toBe('Attachments: invoice.pdf (2.0 KB), lines.csv (512 B)')
    expect(screen.getByText(/Not kept:/).textContent).toBe('Not kept: run-me.exe (upload.type_not_allowed)')
  })

  it('lists the values an Extract fields step kept, marks the ones not found, and shows why', async () => {
    stubApi(
      execution('Rejected', [
        step('extract', 'ai-extract', 'Succeeded', {
          title: 'Extract fields',
          outputPort: 'needs-review',
          result: {
            connection: 'model-server', model: 'qwen2.5:7b-instruct', durationMs: 900, characters: 120, pages: 1, truncated: false,
            fields: { invoiceNumber: 'INV-1001', total: 1250.5, invoiceDate: null },
            issues: [{ field: 'invoiceDate', code: 'not_a_date', message: "The value found for 'invoiceDate' is not a date written YYYY-MM-DD." }],
          } as never,
        }),
      ]),
      [],
    )
    open()

    const list = await screen.findByLabelText('Extracted values')
    expect(list.textContent).toBe('invoiceNumberINV-1001total1250.5invoiceDatenot found')
    expect(screen.getByText('Read by qwen2.5:7b-instruct')).toBeInTheDocument()
    expect(screen.getByRole('list', { name: 'Problems found in Extract fields' }).textContent).toContain("not_a_date: The value found for 'invoiceDate' is not a date")
  })

  it('shows nothing extra for a simulated Email inbox step', async () => {
    stubApi(execution('Succeeded', [step('trigger', 'email-inbox', 'Succeeded', { title: 'Email inbox', outputPort: 'out', result: null })]), [])
    open()

    await screen.findAllByText('Email inbox')
    expect(screen.queryByText(/Attachments:/)).not.toBeInTheDocument()
    expect(screen.queryByText(/Email without accepted attachments/)).not.toBeInTheDocument()
  })

  it('lists a step once per loop item, each marked with its item', async () => {
    stubApi(
      execution('Succeeded', [
        step('loop', 'for-each', 'Succeeded', { outputPort: 'each' }),
        step('pdf', 'generate-pdf', 'Succeeded', { iteration: 1 }),
        step('pdf', 'generate-pdf', 'Succeeded', { iteration: 2 }),
      ]),
      [],
    )
    open()

    const items = await screen.findAllByText(/Generate invoice PDF/)
    expect(items).toHaveLength(2)
    expect(screen.getByText(/· item 1/)).toBeInTheDocument()
    expect(screen.getByText(/· item 2/)).toBeInTheDocument()
  })

  it('offers a retry for a Failed run and reads again afterwards', async () => {
    const api = stubApi(execution('Failed', [step('pdf', 'generate-pdf', 'Failed', { error: 'IOException: disk full', attempt: 3 })], { failureCode: 'step.technical_error', failureMessage: 'Step failed' }), [])
    const fetchMock = vi.mocked(fetch)
    const base = fetchMock.getMockImplementation()!
    fetchMock.mockImplementation(async (input, init) => {
      if (String(input).endsWith('/retry') && init?.method === 'POST') {
        api.current = execution('Queued', [step('pdf', 'generate-pdf', 'Pending')], { attempt: 2 })
        return json(api.current, 202)
      }
      return base(input, init)
    })
    open()
    const user = userEvent.setup()

    expect(await screen.findByText('IOException: disk full')).toBeInTheDocument()
    await user.click(screen.getByRole('button', { name: /Retry from the failed step/ }))

    await waitFor(() => expect(screen.getByText('Queued')).toBeInTheDocument())
    expect(screen.queryByRole('button', { name: /Retry/ })).not.toBeInTheDocument()
  })

  it('lists archived documents with a verified download link', async () => {
    stubApi(
      execution('Succeeded', [step('archive', 'archive', 'Succeeded')], {
        completedAt: '2026-11-10T09:00:04Z',
        documents: [
          {
            id: 'd1',
            nodeId: 'pdf',
            templateVersionId: 'tv1',
            fileName: 'INV-2026-003901.pdf',
            contentType: 'application/pdf',
            sizeBytes: 21284,
            sha256: 'b'.repeat(64),
            status: 'Archived',
            createdAt: '2026-11-10T09:00:03Z',
            iteration: 0,
            archive: { archivedAt: '2026-11-10T09:00:04Z', folderPath: 'invoices/2026/11', retention: '7y', retentionUntil: '2033-11-10T09:00:04Z', metadata: { Customer: 'Kestrel Logistics Ltd' } },
          },
        ],
      }),
      [],
    )
    // The download is fetched with the user's token (a plain link couldn't send it) and handed to the browser.
    const fetchMock = vi.mocked(fetch)
    const base = fetchMock.getMockImplementation()!
    let auth: string | null = null
    fetchMock.mockImplementation(async (input, init) => {
      if (String(input) === '/api/v1/documents/d1/content') {
        auth = new Headers(init?.headers).get('Authorization')
        return new Response('%PDF-1.7', { status: 200, headers: { 'Content-Type': 'application/pdf' } })
      }
      return base(input, init)
    })
    vi.stubGlobal('URL', Object.assign(URL, { createObjectURL: () => 'blob:doc-d1', revokeObjectURL: () => undefined }))
    const saved: string[] = []
    const click = vi.spyOn(HTMLAnchorElement.prototype, 'click').mockImplementation(function (this: HTMLAnchorElement) {
      saved.push(`${this.download} <- ${this.getAttribute('href')}`)
    })
    open()
    const user = userEvent.setup()

    await user.click(await screen.findByRole('button', { name: 'Download INV-2026-003901.pdf' }))

    await waitFor(() => expect(saved).toEqual(['INV-2026-003901.pdf <- blob:doc-d1']))
    expect(auth).toBe('Bearer dev:dev.admin')
    click.mockRestore()
    expect(screen.getByText('b'.repeat(64))).toBeInTheDocument()
    expect(screen.getByText('invoices/2026/11')).toBeInTheDocument()
    expect(screen.getByText('Kestrel Logistics Ltd')).toBeInTheDocument()
  })

  describe('submitted data', () => {
    it('is not fetched until asked for, then shown to an auditor', async () => {
      const api = stubApi(execution('Succeeded', [step('trigger', 'api-trigger', 'Succeeded')]), [])
      open()
      const user = userEvent.setup()

      await screen.findByRole('button', { name: 'Show submitted data' })
      expect(api.requested).not.toContain('/api/v1/executions/x1/input')
      await user.click(screen.getByRole('button', { name: 'Show submitted data' }))

      expect(await screen.findByLabelText('Submitted JSON')).toHaveTextContent('"number": "INV-1"')
    })

    it('shows only a notice, never the data, when the user lacks the role (403)', async () => {
      const api = stubApi(execution('Succeeded', [step('trigger', 'api-trigger', 'Succeeded')]), [])
      api.inputStatus = 403
      open()
      const user = userEvent.setup()

      await user.click(await screen.findByRole('button', { name: 'Show submitted data' }))

      expect(await screen.findByText(/You don’t have access to submitted data/)).toBeInTheDocument()
      expect(screen.queryByLabelText('Submitted JSON')).not.toBeInTheDocument()
      expect(screen.queryByText(/INV-1/)).not.toBeInTheDocument()
    })
  })

  it('shows a waiting Human review with editable values and sends the corrected, typed values', async () => {
    const api = stubApi(
      execution('AwaitingApproval', [
        step('trigger', 'file-upload', 'Succeeded', { outputPort: 'out' }),
        step('review', 'human-review', 'Waiting', {
          title: 'Check the invoice',
          result: { reviewer: 'operator', dueAt: '2099-01-01T00:00:00Z', field: 'extracted', instructions: 'Type the total from the PDF.', document: true, values: { invoiceNumber: 'INV-1001', total: null, amount: 12 } } as never,
        }),
      ]),
      [],
    )
    open()
    const user = userEvent.setup()

    const panel = await screen.findByTestId('review-panel')
    expect(panel).toHaveTextContent('Waiting for operators')
    expect(panel).toHaveTextContent('Type the total from the PDF.')
    expect(within(panel).getByRole('button', { name: /Open the document/ })).toBeInTheDocument()
    expect(within(panel).getByLabelText('invoiceNumber')).toHaveValue('INV-1001')

    await user.type(within(panel).getByLabelText('total'), '1300.50')
    await user.clear(within(panel).getByLabelText('amount'))
    await user.type(within(panel).getByLabelText('amount'), 'twelve')
    expect(within(panel).getByText('A number, such as 1250.50')).toBeInTheDocument()
    expect(within(panel).getByRole('button', { name: /Approve values/ })).toBeDisabled()
    await user.clear(within(panel).getByLabelText('amount'))
    await user.type(within(panel).getByLabelText('amount'), '15')
    await user.click(within(panel).getByRole('button', { name: /Approve values/ }))

    await waitFor(() => expect(api.decisions).toHaveLength(1))
    expect(api.decisions[0]!.url).toBe('/api/v1/executions/x1/reviews/review')
    expect(api.decisions[0]!.body).toEqual({ decision: 'approved', values: { invoiceNumber: 'INV-1001', total: '1300.50', amount: 15 }, iteration: 0 })
  })

  it('shows a scanned image under review as a picture scaled to fit, a PDF in a frame and a TIFF as a download (ADR 0068)', async () => {
    stubApi(
      execution('AwaitingApproval', [
        step('trigger', 'file-upload', 'Succeeded', { outputPort: 'out' }),
        step('review', 'human-review', 'Waiting', {
          title: 'Check the scan',
          result: { reviewer: 'operator', dueAt: '2099-01-01T00:00:00Z', field: 'extracted', document: true, values: { total: 3100 } } as never,
        }),
      ]),
      [],
    )
    const fetchMock = vi.mocked(fetch)
    const base = fetchMock.getMockImplementation()!
    let type = 'image/png'
    fetchMock.mockImplementation(async (input, init) =>
      String(input) === '/api/v1/executions/x1/reviews/review/document'
        ? new Response(new Uint8Array([0x89, 0x50, 0x4e, 0x47]), { status: 200, headers: { 'Content-Type': type } })
        : base(input, init),
    )
    vi.stubGlobal('URL', Object.assign(URL, { createObjectURL: () => 'blob:scan', revokeObjectURL: () => undefined }))
    open()
    const user = userEvent.setup()

    await user.click(await screen.findByRole('button', { name: /Open the document/ }))
    const picture = await screen.findByRole('img', { name: "The run's document" })
    expect(picture).toHaveAttribute('src', 'blob:scan')
    expect(picture).toHaveClass('object-contain')
    expect(screen.queryByTitle("The run's document")).not.toBeInTheDocument()

    await user.click(screen.getAllByRole('button', { name: 'Close' })[0]!)
    type = 'application/pdf'
    await user.click(screen.getByRole('button', { name: /Open the document/ }))
    expect(await screen.findByTitle("The run's document")).toHaveAttribute('src', 'blob:scan')
    expect(screen.queryByRole('img', { name: "The run's document" })).not.toBeInTheDocument()

    // A TIFF (ADR 0068 addendum 1): browsers can't show it, so it is offered as a download.
    await user.click(screen.getAllByRole('button', { name: 'Close' })[0]!)
    type = 'image/tiff'
    await user.click(screen.getByRole('button', { name: /Open the document/ }))
    const download = await screen.findByRole('link', { name: 'Download the scan' })
    expect(download).toHaveAttribute('href', 'blob:scan')
    expect(download).toHaveAttribute('download', 'document.tif')
    expect(screen.getByText(/TIFF scan, which browsers can’t show/)).toBeInTheDocument()
    expect(screen.queryByRole('img', { name: "The run's document" })).not.toBeInTheDocument()
    expect(screen.queryByTitle("The run's document")).not.toBeInTheDocument()
  })

  it('reviews a list of rows as a table whose cells are corrected one by one (ADR 0067)', async () => {
    const api = stubApi(
      execution('AwaitingApproval', [
        step('review', 'human-review', 'Waiting', {
          title: 'Check the statement',
          result: {
            reviewer: 'operator', field: 'extracted',
            values: { iban: 'CY17', lines: [{ description: 'Account fee', amount: 12.5 }, { description: 'Wire transfer', amount: null }] },
          } as never,
        }),
      ]),
      [],
    )
    open()
    const user = userEvent.setup()

    const panel = await screen.findByTestId('review-panel')
    const table = within(panel).getByRole('table', { name: 'lines' })
    expect(within(table).getAllByRole('columnheader').map((h) => h.textContent)).toEqual(['', 'description', 'amount'])
    expect(within(table).getByLabelText('lines row 1 description')).toHaveValue('Account fee')

    await user.type(within(table).getByLabelText('lines row 2 amount'), 'x')
    expect(within(panel).getByText('A number, such as 1250.50')).toBeInTheDocument()
    expect(within(panel).getByRole('button', { name: /Approve values/ })).toBeDisabled()
    await user.clear(within(table).getByLabelText('lines row 2 amount'))
    await user.type(within(table).getByLabelText('lines row 2 amount'), '24')
    await user.click(within(panel).getByRole('button', { name: /Approve values/ }))

    await waitFor(() => expect(api.decisions).toHaveLength(1))
    expect(api.decisions[0]!.body).toEqual({
      decision: 'approved',
      values: { iban: 'CY17', lines: [{ description: 'Account fee', amount: 12.5 }, { description: 'Wire transfer', amount: 24 }] },
      iteration: 0,
    })
  })

  it('shows a list an Extract fields step kept as a table of rows (ADR 0067)', async () => {
    stubApi(
      execution('Succeeded', [
        step('extract', 'ai-extract', 'Succeeded', {
          title: 'Extract fields',
          outputPort: 'extracted',
          result: { model: 'm1', fields: { iban: 'CY17', lines: [{ description: 'Account fee', amount: 12.5 }, { description: 'Wire transfer', amount: null }] }, issues: [] } as never,
        }),
      ]),
      [],
    )
    open()

    const table = await screen.findByRole('table', { name: 'lines' })
    expect(within(table).getAllByRole('row').map((r) => r.textContent)).toEqual(['descriptionamount', 'Account fee12.5', 'Wire transfer—'])
  })

  it('marks the values only the model read, from a picture of the page (ADR 0090)', async () => {
    const values = { iban: 'CY17', total: 1300, lines: [{ what: 'Fee', amount: 12.5 }] }
    stubApi(
      execution('AwaitingApproval', [
        step('extract', 'ai-extract', 'Succeeded', {
          title: 'Extract fields',
          outputPort: 'needs-review',
          result: { model: 'm1', fields: values, issues: [], ocr: { pages: 2, skipped: 0, leftOut: 0, meanConfidence: 0.9, lowestConfidence: 0.9 }, pictures: { sent: 2, leftOut: 1 } } as never,
        }),
        step('review', 'human-review', 'Waiting', { title: 'Check', result: { reviewer: 'operator', field: 'extracted', document: true, values, fromPicture: ['total', 'lines[0].amount'] } as never }),
      ]),
      [],
    )
    open()

    const panel = within(await screen.findByTestId('review-panel'))
    expect(panel.getByText(/It can be wrong in a way that looks right/)).toBeInTheDocument()
    expect(panel.getByLabelText('total')).toHaveAccessibleDescription('From picture: compare with the document')
    expect(panel.getByLabelText('iban')).not.toHaveAccessibleDescription()
    expect(panel.getAllByText('From picture')).toHaveLength(1)
    expect(screen.getByText('The model also got pictures of 2 pages; 1 more left out')).toBeInTheDocument()
  })

  it('says when an AI step read a scanned document through OCR, and how sure OCR was (ADR 0068)', async () => {
    stubApi(
      execution('Rejected', [
        step('extract', 'ai-extract', 'Succeeded', {
          title: 'Extract fields',
          outputPort: 'needs-review',
          result: { model: 'm1', fields: { iban: 'CY17' }, issues: [], ocr: { pages: 2, skipped: 1, leftOut: 0, meanConfidence: 0.912, lowestConfidence: 0.8 } } as never,
        }),
        step('classify', 'ai-classify', 'Succeeded', {
          title: 'Classify document',
          outputPort: 'unsure',
          result: { category: 'unsure', pages: 1, ocr: { pages: 1, skipped: 0, leftOut: 0, meanConfidence: 0.42, lowestConfidence: 0.42 } } as never,
        }),
        step('plain', 'ai-classify', 'Succeeded', { title: 'Classify digital', outputPort: 'invoice', result: { category: 'invoice', model: 'm1' } as never }),
      ]),
      [],
    )
    open()

    expect(await screen.findByText('Scanned document: 2 pages read through OCR, confidence 91% (lowest 80%), 1 skipped')).toBeInTheDocument()
    expect(screen.getByText('Scanned document: 1 page read through OCR, confidence 42%')).toBeInTheDocument()
    expect(screen.getAllByText(/Scanned document:/)).toHaveLength(2) // nothing for the digital document
  })

  it("shows a Call SOAP service step's fault code, and nothing for an answer without a fault", async () => {
    stubApi(
      execution('Failed', [
        step('lookup', 'call-soap', 'Succeeded', { title: 'Find customer', outputPort: 'done', result: { httpStatus: 200 } as never }),
        step('store', 'call-soap', 'Succeeded', { title: 'Store document', outputPort: 'fault', result: { httpStatus: 500, faultCode: 'Client.Rejected' } as never }),
      ]),
      [],
    )
    open()

    expect(await screen.findByText('Client.Rejected')).toBeInTheDocument()
    expect(screen.getAllByText(/SOAP fault:/)).toHaveLength(1)
  })

  it("shows a Draft text step's draft and gives a long draft a multi-line box in the review", async () => {
    const draft = 'Dear Kestrel Logistics Ltd, invoice INV-1001 for EUR 1,250.00 is attached and is due on 30 December 2026.'
    stubApi(
      execution('AwaitingApproval', [
        step('draft', 'ai-draft', 'Succeeded', { title: 'Draft the note', outputPort: 'drafted', result: { model: 'qwen2.5:1.5b', words: 17, truncated: false, text: draft } as never }),
        step('review', 'human-review', 'Waiting', { title: 'Read the note', result: { reviewer: 'operator', field: 'draft', values: { text: draft } } as never }),
      ]),
      [],
    )
    open()

    expect(await screen.findByText(/to be reviewed by a person/)).toBeInTheDocument()
    expect(screen.getAllByText(draft)[0]).toBeInTheDocument()
    const box = within(screen.getByTestId('review-panel')).getByLabelText('text')
    expect(box.tagName).toBe('TEXTAREA')
    expect(box).toHaveValue(draft)
  })
  it('says what Redact data hid, in kinds and counts, and never calls it anonymous (ADR 0094)', async () => {
    stubApi(
      execution('Succeeded', [
        step('redact', 'redact-data', 'Succeeded', {
          title: 'Mask the complaint', outputPort: 'done',
          result: { model: 'm1', hidden: [{ kind: 'iban', count: 1 }, { kind: 'name', count: 3 }], unused: ['customer.address'], notFound: 2, issues: [] } as never,
        }),
      ]),
      [],
    )
    open()
    expect(await screen.findByText(/Hidden: iban \(1\), name \(3\)\./)).toHaveTextContent('treat the copy as personal data')
    expect(screen.getByText('customer.address')).toBeInTheDocument()
    expect(screen.getByText(/named 2 more/)).toBeInTheDocument()
    expect(screen.queryByText(/anonym/i)).not.toBeInTheDocument()
  })
  it('shows what Check data with AI found, above the review and at its values (ADR 0091)', async () => {
    const findings = [
      { field: 'invoice.dueDate', otherField: 'invoice.date', kind: 'inconsistent', source: 'rule', explanation: 'Does not hold: invoice.dueDate >= invoice.date (rule line 2)', fieldKnown: true },
      { field: 'invoice.lines[0].unit', otherField: null, kind: 'implausible', source: 'model', explanation: 'Electricity is not sold by the month.', fieldKnown: true },
      { field: 'payer', otherField: null, kind: 'missing', source: 'model', explanation: 'No payer.', fieldKnown: false },
    ]
    stubApi(
      execution('AwaitingApproval', [
        step('first', 'ai-check', 'Succeeded', { title: 'First check', outputPort: 'clean', result: { model: 'm1', count: 0, findings: [], issues: [] } as never }),
        step('check', 'ai-check', 'Succeeded', { title: 'Check data', outputPort: 'issues', result: { model: 'm1', count: 3, findings, issues: [] } as never }),
        step('review', 'human-review', 'Waiting', {
          title: 'Decide',
          result: { reviewer: 'operator', field: 'invoice', values: { date: '2026-11-02', dueDate: '2026-10-02', number: 'INV-1', lines: [{ unit: 'month' }] }, findings } as never,
        }),
      ]),
      [],
    )
    open()

    expect(await screen.findByText(/No problems found\. This doesn.t prove/)).toBeInTheDocument()
    expect(within(screen.getByRole('list', { name: 'Problems found by Check data' })).getAllByRole('listitem')).toHaveLength(3)
    const panel = within(screen.getByTestId('review-panel'))
    const items = within(panel.getByRole('list', { name: 'Problems found in the data' })).getAllByRole('listitem').map((i) => i.textContent)
    expect(items[0]).toContain('Exact rule')
    expect(items[1]).toMatch(/lines row 1 unit.*Suggested by AI: may be wrong/)
    expect(items[2]).toContain('(not a field of the data)')
    expect(panel.getByLabelText('dueDate')).toHaveAccessibleDescription('Inconsistent')
    expect(panel.getByLabelText('date')).toHaveAccessibleDescription('Inconsistent')
    expect(panel.getByLabelText('lines row 1 unit')).toHaveAccessibleDescription('Looks wrong (AI, may be wrong)')
    expect(panel.getByLabelText('number')).not.toHaveAccessibleDescription()
  })
  it('shows the answer of a Run AI prompt step', async () => {
    stubApi(
      execution('Succeeded', [
        step('ask', 'ai-prompt', 'Succeeded', { title: 'Rate the message', outputPort: 'needs-review', result: { model: 'qwen2.5:3b', fields: { urgency: 'high', amount: null }, issues: [] } as never }),
      ]),
      [],
    )
    open()

    const answer = await screen.findByLabelText('Answer')
    expect(within(answer).getByText('high')).toBeInTheDocument()
    expect(within(answer).getByText('no answer')).toBeInTheDocument()
    expect(screen.getByText('Answered by qwen2.5:3b')).toBeInTheDocument()
  })
  it('shows who decided a Human review and which values were corrected', async () => {
    stubApi(
      execution('Succeeded', [
        step('review', 'human-review', 'Succeeded', {
          title: 'Check the invoice',
          outputPort: 'approved',
          result: { reviewer: 'operator', field: 'extracted', values: { total: 1300 }, original: { total: null }, changed: ['total'], decision: 'approved', decidedByName: 'Dev Operator', decidedAt: '2026-12-03T10:00:00Z' } as never,
        }),
      ]),
      [],
    )
    open()

    const decided = await screen.findByTestId('review-decided')
    expect(decided).toHaveTextContent('Approved by Dev Operator')
    expect(decided).toHaveTextContent('Corrected: total')
  })
  it('asks for a decision while an approval waits, and sends it with the comment', async () => {
    const api = stubApi(
      execution('AwaitingApproval', [
        step('trigger', 'api-trigger', 'Succeeded', { outputPort: 'out' }),
        step('approve', 'approval', 'Waiting', { title: 'Manual review', result: { approver: 'operator', dueAt: '2099-01-01T00:00:00Z' } }),
        step('pdf', 'generate-pdf', 'Pending'),
      ]),
      [],
    )
    open()
    const user = userEvent.setup()

    const panel = await screen.findByTestId('approval-panel')
    expect(panel).toHaveTextContent('Waiting for operators')
    await user.type(within(panel).getByLabelText(/Comment/), 'Checked the totals')
    await user.click(within(panel).getByRole('button', { name: 'Approve' }))

    await waitFor(() => expect(api.decisions).toHaveLength(1))
    expect(api.decisions[0]!.url).toBe('/api/v1/executions/x1/approvals/approve')
    expect(api.decisions[0]!.body).toEqual({ decision: 'approved', comment: 'Checked the totals', iteration: 0 })
  })

  it('shows who decided an approval, without buttons', async () => {
    stubApi(
      execution('Succeeded', [
        step('approve', 'approval', 'Succeeded', {
          title: 'Manual review',
          outputPort: 'approved',
          result: { approver: 'operator', decision: 'approved', decidedByName: 'Omar Operator', decidedAt: '2026-11-12T10:00:00Z', comment: 'Fine' },
        }),
      ]),
      [],
    )
    open()

    expect(await screen.findByText(/Approved by Omar Operator/)).toHaveTextContent('“Fine”')
    expect(screen.queryByTestId('approval-panel')).not.toBeInTheDocument()
  })

  it('says which event a waiting run waits for, and until when', async () => {
    stubApi(
      execution('AwaitingApproval', [
        step('wait', 'wait-event', 'Waiting', {
          title: 'Wait for signature',
          result: { mode: 'real', event: 'signature.completed', timeout: '7d', requestedAt: '2026-12-06T10:00:00Z', dueAt: '2099-01-01T00:00:00Z' },
        }),
      ]),
      [],
    )
    open()

    const panel = await screen.findByTestId('event-wait-panel')
    expect(panel).toHaveTextContent('Waiting for the event signature.completed')
    expect(panel).toHaveTextContent('Times out')
    expect(within(panel).queryByRole('button')).not.toBeInTheDocument()
  })

  it('says when the event came, or that the wait timed out', async () => {
    stubApi(
      execution('Rejected', [
        step('wait', 'wait-event', 'Succeeded', {
          title: 'Wait for signature',
          outputPort: 'received',
          result: { mode: 'real', event: 'signature.completed', receivedAt: '2026-12-06T11:00:00Z', data: { status: 'completed' } },
        }),
        step('wait2', 'wait-event', 'Succeeded', {
          title: 'Wait for payment',
          outputPort: 'timeout',
          result: { mode: 'real', event: 'payment.received', timedOutAt: '2026-12-13T10:00:00Z' },
        }),
      ]),
      [],
    )
    open()

    const outcomes = await screen.findAllByTestId('event-wait-outcome')
    expect(outcomes[0]).toHaveTextContent(/signature\.completed received on/)
    expect(outcomes[1]).toHaveTextContent(/No payment\.received event came: timed out on/)
    expect(screen.queryByTestId('event-wait-panel')).not.toBeInTheDocument()
  })

  it('shows a sent envelope while the run waits for the signers, without names or addresses', async () => {
    stubApi(
      execution('AwaitingApproval', [
        step('sign', 'request-signature', 'Waiting', {
          title: 'Request e-signature',
          result: { connection: 'docusign', envelopeId: '4f1c2a9e-0b7d-4e55-9a31-2c6f0e8d1b42', signers: 2, order: 'sequential', dueAt: '2099-01-01T00:00:00Z', requestKey: 'verso-' + '0'.repeat(32) },
        }),
      ]),
      [],
    )
    open()

    const panel = await screen.findByTestId('signature-wait-panel')
    expect(panel).toHaveTextContent('Sent to 2 signers through DocuSign')
    expect(panel).toHaveTextContent('4f1c2a9e-0b7d-4e55-9a31-2c6f0e8d1b42')
    expect(panel).toHaveTextContent('The run stops waiting on')
    expect(within(panel).queryByRole('button')).not.toBeInTheDocument()
  })

  it('shows how the envelope ended and the signed document', async () => {
    stubApi(
      execution('Succeeded', [
        step('sign', 'request-signature', 'Succeeded', {
          title: 'Request e-signature',
          outputPort: 'signed',
          result: {
            envelopeId: '4f1c2a9e-0b7d-4e55-9a31-2c6f0e8d1b42', signers: 1, envelopeStatus: 'completed', resolvedAt: '2026-12-13T12:00:00Z',
            signedDocument: { fileName: 'INV-1-signed.pdf', sizeBytes: 2048 },
          },
        }),
      ]),
      [],
    )
    open()

    const outcome = await screen.findByTestId('signature-outcome')
    expect(outcome).toHaveTextContent('Signed by everyone')
    expect(outcome).toHaveTextContent('Signed document: INV-1-signed.pdf')
    expect(screen.queryByTestId('signature-wait-panel')).not.toBeInTheDocument()
  })

  it('shows a print job while the run waits for it, and that the printer needs someone', async () => {
    const job = { connection: 'office', jobName: 'verso-' + '0'.repeat(32), printerJobId: 41, optionsChanged: false, waitFor: 'completed', state: 'accepted', dueAt: '2099-01-01T00:00:00Z', needsAttention: true }
    stubApi(execution('AwaitingApproval', [step('print', 'print-document', 'Waiting', { title: 'Print document', result: job })]), [])
    open()

    const panel = await screen.findByTestId('print-wait-panel')
    expect(panel).toHaveTextContent('needs attention')
    expect(panel).toHaveTextContent(`job 41 ${job.jobName} on office`)
    expect(panel).toHaveTextContent('The run stops waiting on')
  })

  it('shows how a print job ended and that the printer changed its options', async () => {
    const job = { connection: 'office', jobName: 'verso-' + '0'.repeat(32), printerJobId: 41, optionsChanged: true, state: 'cancelled', message: 'The job was cancelled at the printer.', endedAt: '2026-12-27T12:00:00Z' }
    stubApi(execution('Succeeded', [step('print', 'print-document', 'Succeeded', { title: 'Print document', outputPort: 'failed', result: job })]), [])
    open()

    const outcome = await screen.findByTestId('print-outcome')
    expect(outcome).toHaveTextContent('The job was cancelled at the printer · ')
    expect(outcome).toHaveTextContent('The printer changed or ignored some of the step')
  })

  it('shows the certificate a document was sealed with, and nothing for a test run', async () => {
    const result = { certificate: 'Synthetic Bank Seal', certificateExpires: '2030-01-01T00:00:00Z', level: 'PAdES B-T', timestampedAt: '2026-12-27T12:00:00Z' }
    stubApi(execution('Succeeded', [step('seal', 'seal-pdf', 'Succeeded', { title: 'Seal PDF', outputPort: 'success', result }), step('again', 'seal-pdf', 'Succeeded', { title: 'Seal again', outputPort: 'success', result: { simulated: true, test: true } })]), [])
    open()

    const outcome = await screen.findByTestId('seal-outcome') // one only
    expect(outcome).toHaveTextContent('Sealed with Synthetic Bank Seal (PAdES B-T, timestamp ')
    expect(outcome).toHaveTextContent('The certificate is valid until ')
  })

  it('names the document a Return document step gives back', async () => {
    stubApi(execution('Succeeded', [step('return', 'return-document', 'Succeeded', { title: 'Return document', outputPort: 'success', result: { documentId: 'd1', fileName: 'INV-1.pdf', sizeBytes: 10, sha256: 'a' } })]), [])
    open()

    expect(await screen.findByTestId('returned-document')).toHaveTextContent('INV-1.pdf')
  })

  it('says so when the execution does not exist', async () => {
    vi.stubGlobal('fetch', vi.fn(async (url: string) => (url === '/api/health' ? json({ status: 'Healthy', totalDurationMs: 1, checks: [] }) : json({ code: 'execution.not_found' }, 404))))
    open()

    expect(await screen.findByText('This execution was not found.')).toBeInTheDocument()
  })
})
