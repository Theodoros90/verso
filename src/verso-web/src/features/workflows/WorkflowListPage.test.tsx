import { render, screen, waitFor, within } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { createMemoryRouter, RouterProvider } from 'react-router'
import { describe, expect, it, vi } from 'vitest'

import { routes } from '@/app/routes'
import { setSession } from '@/lib/auth'

const json = (body: unknown, status = 200) => new Response(JSON.stringify(body), { status, headers: { 'Content-Type': 'application/json' } })

const summary = (over: Record<string, unknown>) => ({
  id: 'w1', key: 'invoice-standard', name: 'Invoice standard', latestPublishedVersion: 1, hasDraft: false, updatedAt: '2026-11-09T08:00:00Z', isActive: true, manualRuns: [], forms: [], uploads: [], ...over,
})

/** A tiny in-memory API: the lists reflect the state changes the page makes. */
function stubApi(initial: Record<string, unknown>[]) {
  let workflows = initial.map((w) => ({ ...w }))
  const posts: string[] = []
  vi.stubGlobal(
    'fetch',
    vi.fn(async (url: string, init: RequestInit = {}) => {
      if (url === '/api/health') return json({ status: 'Healthy', totalDurationMs: 1, checks: [] })
      if (url.startsWith('/api/v1/workflows?')) {
        const inactive = url.includes('inactive=true')
        const items = workflows.filter((w) => w.isActive !== inactive)
        return json({ items, page: 1, pageSize: 100, total: items.length })
      }
      const match = /^\/api\/v1\/workflows\/([^/]+)\/(deactivate|activate)$/.exec(url)
      if (match && init.method === 'POST') {
        const [, id, action] = match
        posts.push(`${action} ${id}`)
        workflows = workflows.map((w) => (w.id === id ? { ...w, isActive: action === 'activate' } : w))
        return json({ id })
      }
      const one = /^\/api\/v1\/workflows\/([^/]+)$/.exec(url)
      if (one && init.method === 'DELETE') {
        const id = one[1]!
        const target = workflows.find((w) => w.id === id)
        if (target?.refuseDelete) return json({ title: 'Conflict', detail: target.refuseDelete, code: 'workflow.delete_has_runs' }, 409)
        posts.push(`delete ${id}`)
        workflows = workflows.filter((w) => w.id !== id)
        return new Response(null, { status: 204 })
      }
      return json({ title: 'Not found' }, 404)
    }),
  )
  return posts
}

function open() {
  render(<RouterProvider router={createMemoryRouter(routes, { initialEntries: ['/workflows'] })} />)
}

describe('Workflow list: deactivate', () => {
  it('asks before deactivating, moves the workflow to the deactivated list, and activates it from there', async () => {
    const posts = stubApi([summary({}), summary({ id: 'w2', key: 'other', name: 'Other flow' })])
    open()
    const user = userEvent.setup()

    await user.click(await screen.findByRole('button', { name: 'Actions for Invoice standard' }))
    await user.click(await screen.findByRole('menuitem', { name: /Deactivate/ }))
    const dialog = await screen.findByRole('dialog', { name: /Deactivate "Invoice standard"/ })
    expect(dialog).toHaveTextContent('Nothing is deleted')
    expect(posts).toEqual([]) // nothing happens until it is confirmed

    await user.click(within(dialog).getByRole('button', { name: 'Deactivate workflow' }))
    await waitFor(() => expect(screen.queryByRole('link', { name: /Invoice standard/ })).not.toBeInTheDocument())
    expect(posts).toEqual(['deactivate w1'])
    expect(screen.getByRole('link', { name: /Other flow/ })).toBeInTheDocument()
    expect(screen.getByRole('status')).toHaveTextContent('Show deactivated')

    await user.click(screen.getByRole('button', { name: 'Show deactivated' }))
    const card = await screen.findByRole('link', { name: /Invoice standard/ })
    expect(within(card).getByText('Inactive')).toBeInTheDocument()
    expect(screen.queryByRole('button', { name: /New workflow/ })).not.toBeInTheDocument()

    await user.click(screen.getByRole('button', { name: 'Actions for Invoice standard' }))
    await user.click(await screen.findByRole('menuitem', { name: 'Activate' }))
    await waitFor(() => expect(posts).toEqual(['deactivate w1', 'activate w1']))
    await waitFor(() => expect(screen.queryByRole('link', { name: /Invoice standard/ })).not.toBeInTheDocument()) // gone from the deactivated list

    await user.click(screen.getByRole('button', { name: 'Show active list' }))
    expect(await screen.findByRole('link', { name: /Invoice standard/ })).toBeInTheDocument()
  })

  it('does nothing when the deactivation is cancelled', async () => {
    const posts = stubApi([summary({})])
    open()
    const user = userEvent.setup()

    await user.click(await screen.findByRole('button', { name: 'Actions for Invoice standard' }))
    await user.click(await screen.findByRole('menuitem', { name: /Deactivate/ }))
    await user.click(within(await screen.findByRole('dialog')).getByRole('button', { name: 'Cancel' }))

    await waitFor(() => expect(screen.queryByRole('dialog')).not.toBeInTheDocument())
    expect(posts).toEqual([])
    expect(screen.getByRole('link', { name: /Invoice standard/ })).toBeInTheDocument()
  })
})

describe('Workflow list: duplicate', () => {
  it('copies a workflow under a new key and opens the copy', async () => {
    const bodies: unknown[] = []
    vi.stubGlobal(
      'fetch',
      vi.fn(async (url: string, init: RequestInit = {}) => {
        if (url === '/api/health') return json({ status: 'Healthy', totalDurationMs: 1, checks: [] })
        if (url.startsWith('/api/v1/workflows?')) return json({ items: [summary({})], page: 1, pageSize: 100, total: 1 })
        if (url === '/api/v1/workflows/w1/duplicate' && init.method === 'POST') {
          bodies.push(JSON.parse(init.body as string))
          return json({ id: 'w9' }, 201)
        }
        return json({ title: 'Not found' }, 404)
      }),
    )
    open()
    const user = userEvent.setup()

    await user.click(await screen.findByRole('button', { name: 'Actions for Invoice standard' }))
    await user.click(await screen.findByRole('menuitem', { name: /Duplicate/ }))
    const dialog = await screen.findByRole('dialog', { name: /Duplicate "Invoice standard"/ })
    expect(within(dialog).getByLabelText('Key')).toHaveValue('invoice-standard-copy')
    expect(within(dialog).getByLabelText('Name')).toHaveValue('Copy of Invoice standard')

    await user.clear(within(dialog).getByLabelText('Key'))
    await user.type(within(dialog).getByLabelText('Key'), 'invoice-v2')
    await user.click(within(dialog).getByRole('button', { name: 'Duplicate' }))

    await waitFor(() => expect(bodies).toEqual([{ key: 'invoice-v2', name: 'Copy of Invoice standard' }]))
    await waitFor(() => expect(screen.queryByRole('dialog')).not.toBeInTheDocument())
  })

  it('shows a taken key next to the field', async () => {
    vi.stubGlobal(
      'fetch',
      vi.fn(async (url: string, init: RequestInit = {}) => {
        if (url === '/api/health') return json({ status: 'Healthy', totalDurationMs: 1, checks: [] })
        if (url.startsWith('/api/v1/workflows?')) return json({ items: [summary({})], page: 1, pageSize: 100, total: 1 })
        if (url.endsWith('/duplicate') && init.method === 'POST') return json({ title: 'Conflict', status: 409, code: 'workflow.key_taken' }, 409)
        return json({ title: 'Not found' }, 404)
      }),
    )
    open()
    const user = userEvent.setup()

    await user.click(await screen.findByRole('button', { name: 'Actions for Invoice standard' }))
    await user.click(await screen.findByRole('menuitem', { name: /Duplicate/ }))
    await user.click(within(await screen.findByRole('dialog')).getByRole('button', { name: 'Duplicate' }))

    expect(await screen.findByText('A workflow with this key already exists.')).toBeInTheDocument()
  })
})

describe('Workflow list: ready-made starters', () => {
  const nodeType = (type: string, inputs: string[], outputs: string[]) => ({
    type, label: type, category: 'x', description: '', defaults: {},
    inputs: inputs.map((id) => ({ id, label: id, required: true })),
    outputs: outputs.map((id) => ({ id, label: id, required: true })),
  })
  const catalog = [
    nodeType('manual-trigger', [], ['out']), nodeType('validate', ['in'], ['valid', 'invalid']), nodeType('generate-pdf', ['in'], ['success']),
    nodeType('approval', ['in'], ['approved', 'declined']), nodeType('archive', ['in'], ['success']),
  ]

  it('creates a workflow from a starter and saves its connected steps as the draft', async () => {
    const created: unknown[] = []
    const saved: { definition: { nodes: { type: string }[]; edges: { source: string; sourcePort: string; target: string }[] } }[] = []
    vi.stubGlobal(
      'fetch',
      vi.fn(async (url: string, init: RequestInit = {}) => {
        if (url === '/api/health') return json({ status: 'Healthy', totalDurationMs: 1, checks: [] })
        if (url.startsWith('/api/v1/workflows?')) return json({ items: [], page: 1, pageSize: 100, total: 0 })
        if (url === '/api/v1/node-types') return json(catalog)
        if (url === '/api/v1/workflows' && init.method === 'POST') {
          created.push(JSON.parse(init.body as string))
          return json({ id: 'w5' }, 201)
        }
        if (url === '/api/v1/workflows/w5/draft' && init.method === 'PUT') {
          saved.push(JSON.parse(init.body as string))
          return json({ id: 'v1' })
        }
        if (url === '/api/v1/workflows/w5/draft') return new Response(JSON.stringify({ id: 'v1' }), { status: 200, headers: { 'Content-Type': 'application/json', ETag: '"1"' } })
        return json({ title: 'Not found' }, 404)
      }),
    )
    open()
    const user = userEvent.setup()

    await user.click(await screen.findByRole('button', { name: 'Browse ready-made' }))
    const gallery = await screen.findByRole('dialog', { name: 'Choose a ready-made workflow' })
    expect(within(gallery).getByRole('button', { name: 'Continue' })).toBeDisabled()
    await user.click(within(gallery).getAllByRole('button', { name: 'Preview & select' }).at(-1)!) // Document review & approval
    await user.click(within(gallery).getByRole('button', { name: 'Continue' }))

    const form = await screen.findByRole('dialog', { name: /New workflow from/ })
    expect(within(form).getByLabelText('Name')).toHaveValue('Document review & approval')
    await user.click(within(form).getByRole('button', { name: 'Create' }))

    await waitFor(() => expect(saved).toHaveLength(1))
    expect(created).toEqual([{ key: 'review', name: 'Document review & approval', description: 'Generate a draft and route it for a human decision before archiving.' }])
    expect(saved[0]!.definition.nodes.map((n) => n.type)).toEqual(['manual-trigger', 'validate', 'generate-pdf', 'approval', 'archive'])
    expect(saved[0]!.definition.edges.map((e) => `${e.source}.${e.sourcePort}>${e.target}`)).toEqual([
      'manual-trigger.out>validate', 'validate.valid>generate-pdf', 'generate-pdf.success>approval', 'approval.approved>archive',
    ])
  })
})

const roleSession = (id: string, permissions: Record<string, boolean>) =>
  setSession({
    mode: 'Development',
    me: { id, name: id, roles: [], permissions: { read: true, templateAuthoring: false, workflowAuthoring: false, operate: false, readPayload: false, readAudit: false, administer: false, ...permissions } },
    getToken: async () => `dev:${id}`,
    signOut: () => undefined,
  })

describe('Workflow list: delete (ADR 0057)', () => {
  const showDeactivated = async (user: ReturnType<typeof userEvent.setup>) => {
    await user.click(await screen.findByRole('button', { name: 'Show deactivated' }))
    await screen.findByRole('link', { name: /Invoice standard/ })
  }

  it('offers Delete only on a deactivated workflow, and only after the key is typed', async () => {
    const posts = stubApi([summary({ isActive: false }), summary({ id: 'w2', key: 'other', name: 'Other flow' })])
    open()
    const user = userEvent.setup()

    await user.click(await screen.findByRole('button', { name: 'Actions for Other flow' }))
    await screen.findByRole('menuitem', { name: /Deactivate/ })
    expect(screen.queryByRole('menuitem', { name: /Delete/ })).not.toBeInTheDocument()
    await user.keyboard('{Escape}')

    await showDeactivated(user)
    await user.click(screen.getByRole('button', { name: 'Actions for Invoice standard' }))
    await user.click(await screen.findByRole('menuitem', { name: /Delete/ }))
    const dialog = await screen.findByRole('dialog', { name: /Delete "Invoice standard"/ })
    expect(dialog).toHaveTextContent('can’t be undone')
    const confirm = within(dialog).getByRole('button', { name: 'Delete workflow' })
    expect(confirm).toBeDisabled()

    await user.type(within(dialog).getByLabelText(/Type the key/), 'invoice-standar')
    expect(confirm).toBeDisabled()
    await user.type(within(dialog).getByLabelText(/Type the key/), 'd')
    expect(posts).toEqual([])
    await user.click(confirm)

    await waitFor(() => expect(posts).toEqual(['delete w1']))
    await waitFor(() => expect(screen.queryByRole('link', { name: /Invoice standard/ })).not.toBeInTheDocument())
    expect(screen.getByRole('status')).toHaveTextContent('“Invoice standard” was deleted.')
  })

  it('shows why the API refused and keeps the workflow', async () => {
    const posts = stubApi([summary({ isActive: false, refuseDelete: 'This workflow has runs (test runs included), so it can’t be deleted.' })])
    open()
    const user = userEvent.setup()
    await showDeactivated(user)

    await user.click(screen.getByRole('button', { name: 'Actions for Invoice standard' }))
    await user.click(await screen.findByRole('menuitem', { name: /Delete/ }))
    const dialog = await screen.findByRole('dialog')
    await user.type(within(dialog).getByLabelText(/Type the key/), 'invoice-standard')
    await user.click(within(dialog).getByRole('button', { name: 'Delete workflow' }))

    expect(await within(dialog).findByRole('alert')).toHaveTextContent('has runs')
    expect(posts).toEqual([])
    await user.click(within(dialog).getByRole('button', { name: 'Cancel' }))
    await waitFor(() => expect(screen.queryByRole('dialog')).not.toBeInTheDocument())
    expect(screen.getByRole('link', { name: /Invoice standard/ })).toBeInTheDocument()
  })

  it('hides Delete from a workflow author who is not an administrator', async () => {
    roleSession('dev.workflow-author', { workflowAuthoring: true })
    stubApi([summary({ isActive: false })])
    open()
    const user = userEvent.setup()
    await showDeactivated(user)

    await user.click(screen.getByRole('button', { name: 'Actions for Invoice standard' }))
    await screen.findByRole('menuitem', { name: 'Activate' })
    expect(screen.queryByRole('menuitem', { name: /Delete/ })).not.toBeInTheDocument()
  })
})

describe('Workflow list: upload action', () => {
  it('shows_upload_action_only_for_workflows_that_accept_uploads_and_hides_it_for_viewers', async () => {
    stubApi([summary({ uploads: [{ title: 'File upload', start: 'upload' }] }), summary({ id: 'w2', key: 'other', name: 'Other flow', uploads: [] })])
    open()
    const user = userEvent.setup()
    await user.click(await screen.findByRole('button', { name: 'Actions for Invoice standard' }))
    expect(await screen.findByRole('menuitem', { name: /Upload file/ })).toBeInTheDocument()
    await user.keyboard('{Escape}')
    await user.click(screen.getByRole('button', { name: 'Actions for Other flow' }))
    await screen.findByRole('menuitem', { name: /Duplicate/ })
    expect(screen.queryByRole('menuitem', { name: /Upload file/ })).not.toBeInTheDocument()
  })

  it('hides the upload action from a viewer', async () => {
    roleSession('dev.viewer', {})
    stubApi([summary({ uploads: [{ title: 'File upload', start: 'upload' }] })])
    open()
    await screen.findByRole('link', { name: /Invoice standard/ })
    expect(screen.queryByRole('button', { name: /Actions for/ })).not.toBeInTheDocument()
  })

  it('gives an operator the upload action and nothing that changes the workflow', async () => {
    roleSession('dev.operator', { operate: true })
    stubApi([summary({ uploads: [{ title: 'File upload', start: 'upload' }] })])
    open()
    const user = userEvent.setup()
    await user.click(await screen.findByRole('button', { name: 'Actions for Invoice standard' }))
    expect(await screen.findByRole('menuitem', { name: /Upload file/ })).toBeInTheDocument()
    expect(screen.queryByRole('menuitem', { name: /Duplicate/ })).not.toBeInTheDocument()
    expect(screen.queryByRole('menuitem', { name: /Deactivate/ })).not.toBeInTheDocument()
  })
})

describe('Workflow list: run action', () => {
  it('gives an operator Run… only on workflows that start with a Manual trigger, and opens the run dialog', async () => {
    roleSession('dev.operator', { operate: true })
    stubApi([
      summary({ manualRuns: [{ ask: 'Invoice number', field: 'invoice.number', start: 'manual', title: 'By hand' }] }),
      summary({ id: 'w2', key: 'other', name: 'Other flow', manualRuns: [], uploads: [{ title: 'File upload', start: 'upload' }] }),
    ])
    open()
    const user = userEvent.setup()
    await user.click(await screen.findByRole('button', { name: 'Actions for Invoice standard' }))
    await user.click(await screen.findByRole('menuitem', { name: 'Run…' }))
    expect(await screen.findByRole('dialog', { name: /Run “Invoice standard”/ })).toBeInTheDocument()
    expect(screen.getByLabelText('Invoice number')).toBeInTheDocument()
    await user.click(screen.getByRole('button', { name: 'Cancel' }))

    await user.click(screen.getByRole('button', { name: 'Actions for Other flow' }))
    await screen.findByRole('menuitem', { name: /Upload file/ })
    expect(screen.queryByRole('menuitem', { name: 'Run…' })).not.toBeInTheDocument()
  })

  it('gives an operator Fill in form… only on workflows that start with a form, and opens the form', async () => {
    roleSession('dev.operator', { operate: true })
    stubApi([
      summary({ forms: [{ name: 'Invoice request', start: 'form', fields: [{ label: 'Invoice number', path: 'invoice.number', type: 'text', required: true, options: [] }] }] }),
      summary({ id: 'w2', key: 'other', name: 'Other flow', forms: [], uploads: [{ title: 'File upload', start: 'upload' }] }),
    ])
    open()
    const user = userEvent.setup()
    await user.click(await screen.findByRole('button', { name: 'Actions for Invoice standard' }))
    await user.click(await screen.findByRole('menuitem', { name: 'Fill in form…' }))
    expect(await screen.findByRole('dialog', { name: 'Invoice request' })).toBeInTheDocument()
    expect(screen.getByLabelText('Invoice number *')).toBeInTheDocument()
    await user.click(screen.getByRole('button', { name: 'Cancel' }))

    await user.click(screen.getByRole('button', { name: 'Actions for Other flow' }))
    await screen.findByRole('menuitem', { name: /Upload file/ })
    expect(screen.queryByRole('menuitem', { name: 'Fill in form…' })).not.toBeInTheDocument()
  })

  it('names each step when a workflow has several of one kind (ADR 0095)', async () => {
    roleSession('dev.operator', { operate: true })
    stubApi([
      summary({
        manualRuns: [
          { ask: 'Invoice number', field: 'invoice.number', start: 'one', title: 'By invoice' },
          { ask: 'Customer number', field: 'customer.id', start: 'two', title: 'By customer' },
        ],
        uploads: [{ title: 'File upload', start: 'upload' }],
      }),
    ])
    open()
    const user = userEvent.setup()
    await user.click(await screen.findByRole('button', { name: 'Actions for Invoice standard' }))
    expect(await screen.findByRole('menuitem', { name: 'Run: By invoice…' })).toBeInTheDocument()
    expect(screen.getByRole('menuitem', { name: 'Upload file…' })).toBeInTheDocument() // the only one of its kind keeps the short name
    await user.click(screen.getByRole('menuitem', { name: 'Run: By customer…' }))
    expect(await screen.findByLabelText('Customer number')).toBeInTheDocument()
  })

  it('hides Run… from a viewer', async () => {
    roleSession('dev.viewer', {})
    stubApi([summary({ manualRuns: [{ ask: null, field: 'input', start: 'manual', title: 'By hand' }] })])
    open()
    await screen.findByRole('link', { name: /Invoice standard/ })
    expect(screen.queryByRole('button', { name: /Actions for/ })).not.toBeInTheDocument()
  })
})
