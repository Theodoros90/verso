import { render, screen, waitFor, within } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { createMemoryRouter, RouterProvider } from 'react-router'
import { describe, expect, it, vi } from 'vitest'

import { routes } from '@/app/routes'
import { setSession } from '@/lib/auth'

const json = (body: unknown, status = 200) => new Response(JSON.stringify(body), { status, headers: { 'Content-Type': 'application/json' } })

const cats = [
  { id: 'c1', name: 'Invoices', isActive: true, templateCount: 1 },
  { id: 'c2', name: 'Old <b>stuff</b>', isActive: false, templateCount: 1 },
]
const item = (over: object = {}) => ({ id: 'a1', key: 'INV-STD', name: 'Commercial invoice', documentType: 'Invoice', latestPublishedVersion: 2, hasDraft: true, updatedAt: '2026-11-09T08:00:00+00:00', categoryId: null, categoryName: null, ...over })

function stubApi(onCreate: (body: unknown) => Response, opts: { categoriesFail?: boolean; items?: object[] } = {}) {
  const fetchMock = vi.fn(async (url: string, init: RequestInit = {}) => {
    if (url === '/api/health') return json({ status: 'Healthy', totalDurationMs: 1, checks: [] })
    if (url.startsWith('/api/v1/document-categories')) {
      if (opts.categoriesFail) return json({ title: 'Boom' }, 500)
      return json(url.includes('includeInactive=true') ? cats : cats.filter((c) => c.isActive))
    }
    if (url.startsWith('/api/v1/templates?'))
      return json({
        items: opts.items ?? [item()],
        page: 1,
        pageSize: 100,
        total: 1,
      })
    if (url === '/api/v1/templates' && init.method === 'POST') return onCreate(JSON.parse(String(init.body)))
    return json({ title: 'Not found' }, 404)
  })
  vi.stubGlobal('fetch', fetchMock)
  return fetchMock
}

describe('Template list', () => {
  it('lists templates with their published version and draft status', async () => {
    stubApi(() => json({}, 500))
    render(<RouterProvider router={createMemoryRouter(routes, { initialEntries: ['/templates'] })} />)

    const list = await screen.findByRole('list', { name: 'Templates' })
    const link = within(list).getByRole('link', { name: /Commercial invoice/ })
    expect(link).toHaveAttribute('href', '/templates/a1')
    expect(within(link).getByText('v2')).toBeInTheDocument()
    expect(within(link).getByText('Draft')).toBeInTheDocument()
  })

  it('creates a template and opens it in the designer; a taken key is shown on the field', async () => {
    let attempt = 0
    const fetchMock = stubApi(() => (++attempt === 1 ? json({ code: 'template.key_taken', title: 'Key taken' }, 409) : json({ id: 'new-id' }, 201)))
    const router = createMemoryRouter(routes, { initialEntries: ['/templates'] })
    render(<RouterProvider router={router} />)
    const user = userEvent.setup()

    await user.click(await screen.findByRole('button', { name: /New template/ }))
    await user.type(screen.getByLabelText('Key'), 'inv-new')
    await user.type(screen.getByLabelText('Name'), 'New invoice')
    await user.click(screen.getByRole('button', { name: 'Create' }))
    expect(await screen.findByText('A template with this key already exists.')).toBeInTheDocument()

    await user.click(screen.getByRole('button', { name: 'Create' }))
    await waitFor(() => expect(router.state.location.pathname).toBe('/templates/new-id'))
    const post = fetchMock.mock.calls.find(([, init]) => (init as RequestInit | undefined)?.method === 'POST')!
    expect(JSON.parse(String((post[1] as RequestInit).body))).toEqual({ key: 'INV-NEW', name: 'New invoice', description: null, documentType: 'Invoice' })
  })
  it('new template dialog has an optional Category select defaulting to None', async () => {
    stubApi(() => json({}, 500))
    render(<RouterProvider router={createMemoryRouter(routes, { initialEntries: ['/templates'] })} />)
    const user = userEvent.setup()
    await user.click(await screen.findByRole('button', { name: /New template/ }))
    const select = screen.getByLabelText('Category (optional)') as HTMLSelectElement
    expect(select.value).toBe('')
    expect(select.selectedOptions[0]).toHaveTextContent('None')
    await waitFor(() => expect(within(select).getByRole('option', { name: 'Invoices' })).toBeInTheDocument())
  })

  it('deactivated categories are not offered', async () => {
    stubApi(() => json({}, 500))
    render(<RouterProvider router={createMemoryRouter(routes, { initialEntries: ['/templates'] })} />)
    const user = userEvent.setup()
    await user.click(await screen.findByRole('button', { name: /New template/ }))
    const select = screen.getByLabelText('Category (optional)')
    await waitFor(() => expect(within(select).getByRole('option', { name: 'Invoices' })).toBeInTheDocument())
    expect(within(select).queryByRole('option', { name: /Old/ })).toBeNull()
    expect(within(screen.getByLabelText('Filter by category')).queryByRole('option', { name: /Old/ })).toBeNull()
  })

  it('creates with the chosen category', async () => {
    const fetchMock = stubApi(() => json({ id: 'new-id' }, 201))
    const router = createMemoryRouter(routes, { initialEntries: ['/templates'] })
    render(<RouterProvider router={router} />)
    const user = userEvent.setup()
    await user.click(await screen.findByRole('button', { name: /New template/ }))
    await user.type(screen.getByLabelText('Key'), 'inv-new')
    await user.type(screen.getByLabelText('Name'), 'New invoice')
    const select = screen.getByLabelText('Category (optional)')
    await waitFor(() => expect(within(select).getByRole('option', { name: 'Invoices' })).toBeInTheDocument())
    await user.selectOptions(select, 'Invoices')
    await user.click(screen.getByRole('button', { name: 'Create' }))
    await waitFor(() => expect(router.state.location.pathname).toBe('/templates/new-id'))
    const post = fetchMock.mock.calls.find(([, init]) => (init as RequestInit | undefined)?.method === 'POST')!
    expect(JSON.parse(String((post[1] as RequestInit).body))).toMatchObject({ key: 'INV-NEW', categoryId: 'c1' })
  })

  it('shows a category chip on the card, as text', async () => {
    stubApi(() => json({}, 500), { items: [item({ categoryId: 'c2', categoryName: 'Old <b>stuff</b>' })] })
    render(<RouterProvider router={createMemoryRouter(routes, { initialEntries: ['/templates'] })} />)
    const link = within(await screen.findByRole('list', { name: 'Templates' })).getByRole('link', { name: /Commercial invoice/ })
    expect(within(link).getByText('Old <b>stuff</b>')).toBeInTheDocument()
    expect(link.querySelector('b')).toBeNull()
  })

  it('filter by category and Uncategorized', async () => {
    const fetchMock = stubApi(() => json({}, 500))
    const router = createMemoryRouter(routes, { initialEntries: ['/templates'] })
    render(<RouterProvider router={router} />)
    const user = userEvent.setup()
    const filter = await screen.findByLabelText('Filter by category')
    await waitFor(() => expect(within(filter).getByRole('option', { name: 'Invoices' })).toBeInTheDocument())
    await user.selectOptions(filter, 'Invoices')
    await waitFor(() => expect(fetchMock.mock.calls.some(([u]) => String(u).includes('categoryId=c1'))).toBe(true))
    expect(router.state.location.search).toBe('?category=c1')
    await user.selectOptions(screen.getByLabelText('Filter by category'), 'Uncategorized')
    await waitFor(() => expect(fetchMock.mock.calls.some(([u]) => String(u).includes('categoryId=none'))).toBe(true))
  })

  it('still lists templates and creates without a category when the categories request fails', async () => {
    stubApi(() => json({}, 500), { categoriesFail: true })
    render(<RouterProvider router={createMemoryRouter(routes, { initialEntries: ['/templates'] })} />)
    const user = userEvent.setup()
    expect(await screen.findByRole('link', { name: /Commercial invoice/ })).toBeInTheDocument()
    await user.click(screen.getByRole('button', { name: /New template/ }))
    expect(screen.getByLabelText('Category (optional)')).toBeInTheDocument()
  })
})

describe('Template list: delete (ADR 0058)', () => {
  /** A list that answers DELETE: `refuse` makes the API say no. */
  function stubDelete(refuse?: string) {
    let items = [item(), item({ id: 'a2', key: 'INV-OLD', name: 'Old invoice' })]
    const deleted: string[] = []
    vi.stubGlobal(
      'fetch',
      vi.fn(async (url: string, init: RequestInit = {}) => {
        if (url === '/api/health') return json({ status: 'Healthy', totalDurationMs: 1, checks: [] })
        if (url.startsWith('/api/v1/document-categories')) return json([])
        if (url.startsWith('/api/v1/templates?')) return json({ items, page: 1, pageSize: 100, total: items.length })
        const one = /^\/api\/v1\/templates\/([^/]+)$/.exec(url)
        if (one && init.method === 'DELETE') {
          if (refuse) return json({ title: 'Conflict', detail: refuse, code: 'template.delete_in_workflow' }, 409)
          deleted.push(one[1]!)
          items = items.filter((t) => t.id !== one[1])
          return new Response(null, { status: 204 })
        }
        return json({ title: 'Not found' }, 404)
      }),
    )
    return deleted
  }

  const open = () => render(<RouterProvider router={createMemoryRouter(routes, { initialEntries: ['/templates'] })} />)

  it('asks for the key before deleting, then removes the template from the list', async () => {
    const deleted = stubDelete()
    open()
    const user = userEvent.setup()

    await user.click(await screen.findByRole('button', { name: 'Actions for Old invoice' }))
    await user.click(await screen.findByRole('menuitem', { name: /Delete/ }))
    const dialog = await screen.findByRole('dialog', { name: /Delete "Old invoice"/ })
    expect(dialog).toHaveTextContent('can’t be undone')
    const confirm = within(dialog).getByRole('button', { name: 'Delete template' })
    expect(confirm).toBeDisabled()
    await user.type(within(dialog).getByLabelText(/Type the key/), 'INV-OL')
    expect(confirm).toBeDisabled()
    await user.type(within(dialog).getByLabelText(/Type the key/), 'D')
    await user.click(confirm)

    await waitFor(() => expect(deleted).toEqual(['a2']))
    await waitFor(() => expect(screen.queryByRole('link', { name: /Old invoice/ })).not.toBeInTheDocument())
    expect(screen.getByRole('status')).toHaveTextContent('“Old invoice” was deleted.')
    expect(screen.getByRole('link', { name: /Commercial invoice/ })).toBeInTheDocument()
  })

  it('shows why the API refused and keeps the template', async () => {
    const deleted = stubDelete('A workflow names this template, in a draft or a published version.')
    open()
    const user = userEvent.setup()

    await user.click(await screen.findByRole('button', { name: 'Actions for Old invoice' }))
    await user.click(await screen.findByRole('menuitem', { name: /Delete/ }))
    const dialog = await screen.findByRole('dialog')
    await user.type(within(dialog).getByLabelText(/Type the key/), 'INV-OLD')
    await user.click(within(dialog).getByRole('button', { name: 'Delete template' }))

    expect(await within(dialog).findByRole('alert')).toHaveTextContent('A workflow names this template')
    expect(deleted).toEqual([])
    await user.click(within(dialog).getByRole('button', { name: 'Cancel' }))
    await waitFor(() => expect(screen.queryByRole('dialog')).not.toBeInTheDocument())
    expect(screen.getByRole('link', { name: /Old invoice/ })).toBeInTheDocument()
  })

  it('offers no Delete to a template author who is not an administrator', async () => {
    stubDelete()
    setSession({
      mode: 'Development',
      me: { id: 'dev.template-author', name: 'dev.template-author', roles: [], permissions: { read: true, templateAuthoring: true, workflowAuthoring: false, operate: false, readPayload: false, readAudit: false, administer: false } },
      getToken: async () => 'dev:dev.template-author',
      signOut: () => undefined,
    })
    open()

    await screen.findByRole('link', { name: /Old invoice/ })
    expect(screen.queryByRole('button', { name: /Actions for/ })).not.toBeInTheDocument()
  })

  it('marks email templates, filters by kind and creates one (ADR 0079)', async () => {
    const fetchMock = stubApi(() => json({ id: 'new-id' }, 201), { items: [item(), item({ id: 'a2', key: 'EML-INV', name: 'Invoice email', kind: 'email' })] })
    const router = createMemoryRouter(routes, { initialEntries: ['/templates'] })
    render(<RouterProvider router={router} />)
    const user = userEvent.setup()

    expect(within(await screen.findByRole('link', { name: /Invoice email/ })).getByText('Email')).toBeInTheDocument()
    expect(within(screen.getByRole('link', { name: /Commercial invoice/ })).queryByText('Email')).not.toBeInTheDocument()
    await user.selectOptions(screen.getByLabelText('Filter by kind'), 'email')
    await waitFor(() => expect(fetchMock.mock.calls.some(([url]) => String(url).includes('kind=email'))).toBe(true))

    await user.click(screen.getByRole('button', { name: /New template/ }))
    await user.selectOptions(screen.getByLabelText('Kind'), 'email')
    await user.type(screen.getByLabelText('Key'), 'eml-new')
    await user.type(screen.getByLabelText('Name'), 'New email')
    await user.click(screen.getByRole('button', { name: 'Create' }))
    await waitFor(() => expect(router.state.location.pathname).toBe('/templates/new-id'))
    const post = fetchMock.mock.calls.find(([, init]) => (init as RequestInit | undefined)?.method === 'POST')!
    expect(JSON.parse(String((post[1] as RequestInit).body))).toMatchObject({ key: 'EML-NEW', kind: 'email' })
  })
})
