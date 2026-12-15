import { waitFor, within } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { describe, expect, it } from 'vitest'

import { declaredFunctions } from '@/lib/api/scriptLibrary'
import { setSession } from '@/lib/auth'
import { json, openConfiguration } from '@/test/configuration'

const SCRIPT = 'function riskBand(amount) {\n  return amount > 1000 ? "High" : "Low";\n}'

const library = { script: SCRIPT, revision: 2, updatedAt: '2026-12-15T10:00:00Z', updatedBy: 'dev.admin', workflows: 3, outdated: 2 }

/** A tiny in-memory script library API that records the requests it receives. */
function libraryApi(conflict = false) {
  const calls: { method: string; url: string; body?: Record<string, unknown> }[] = []
  let current = { ...library }
  const handler = (url: string, init?: RequestInit) => {
    if (!url.startsWith('/api/v1/script-library')) return undefined
    const method = init?.method ?? 'GET'
    const body = init?.body ? (JSON.parse(String(init.body)) as Record<string, unknown>) : undefined
    calls.push({ method, url, body })
    if (method === 'GET') return json(current)
    if (method === 'PUT') {
      if (conflict)
        return json({ status: 409, title: 'Conflict', code: 'script_library.changed', detail: 'The shared functions were changed by someone else. Reload them, make your change again and save.' }, 409)
      current = { ...current, script: String(body!.script), revision: current.revision + 1 }
      return json(current)
    }
    if (url.endsWith('/republish')) {
      current = { ...current, outdated: 0 }
      return json({ revision: 2, workflows: [{ workflowId: 'w1', key: 'invoice', name: 'Invoice run', versionNumber: 5 }] })
    }
    return undefined
  }
  return { handler, calls }
}

describe('JavaScript functions tab', () => {
  it('shows the functions, their revision and how many workflows use another revision', async () => {
    const drawer = await openConfiguration('JavaScript functions', libraryApi().handler)

    expect(await within(drawer).findByRole('textbox', { name: 'JavaScript functions' })).toHaveValue(SCRIPT)
    expect(within(drawer).getByText(/Revision 2, saved by dev.admin/)).toBeInTheDocument()
    expect(within(drawer).getByText('Functions: riskBand(amount)')).toBeInTheDocument()
    expect(within(drawer).getByText('3 workflows with a Run JavaScript rule; 2 on another revision.')).toBeInTheDocument()
  })

  it('saves a change with the revision it replaces', async () => {
    const api = libraryApi()
    const drawer = await openConfiguration('JavaScript functions', api.handler)
    const box = await within(drawer).findByRole('textbox', { name: 'JavaScript functions' })

    await userEvent.type(box, '\nfunction twice(x) {{ return x * 2; }')
    await userEvent.click(within(drawer).getByRole('button', { name: 'Save functions' }))

    await waitFor(() => expect(api.calls.some((c) => c.method === 'PUT')).toBe(true))
    const put = api.calls.find((c) => c.method === 'PUT')!
    expect(put.body).toEqual({ script: `${SCRIPT}\nfunction twice(x) { return x * 2; }`, revision: 2 })
    expect(await within(drawer).findByRole('status')).toHaveTextContent('Saved as revision 3.')
  })

  it('says so when someone else saved first', async () => {
    const drawer = await openConfiguration('JavaScript functions', libraryApi(true).handler)
    await userEvent.type(await within(drawer).findByRole('textbox', { name: 'JavaScript functions' }), ' ')
    await userEvent.click(within(drawer).getByRole('button', { name: 'Save functions' }))

    expect(await within(drawer).findByRole('alert')).toHaveTextContent('changed by someone else')
  })

  it('publishes the workflows on another revision after a confirmation', async () => {
    const api = libraryApi()
    const drawer = await openConfiguration('JavaScript functions', api.handler)
    await userEvent.click(await within(drawer).findByRole('button', { name: 'Publish 2 workflows with these functions' }))

    const dialog = await within(document.body).findByRole('dialog', { name: 'Publish with these functions' })
    await userEvent.click(within(dialog).getByRole('button', { name: 'Publish' }))

    expect(await within(drawer).findByRole('status')).toHaveTextContent('Invoice run (version 5)')
    expect(api.calls.some((c) => c.method === 'POST' && c.url === '/api/v1/script-library/republish')).toBe(true)
  })

  it('is read-only for people who are not administrators', async () => {
    setSession({
      mode: 'Development',
      me: { id: 'dev.viewer', name: 'Vera Viewer', roles: ['Viewer'], permissions: { read: true, templateAuthoring: false, workflowAuthoring: false, operate: false, readPayload: false, readAudit: false, administer: false } },
      getToken: async () => 'dev:dev.viewer',
      signOut: () => undefined,
    })
    const drawer = await openConfiguration('JavaScript functions', libraryApi().handler)

    expect(await within(drawer).findByRole('textbox', { name: 'JavaScript functions' })).toHaveAttribute('readonly')
    expect(within(drawer).queryByRole('button', { name: 'Save functions' })).not.toBeInTheDocument()
    expect(within(drawer).queryByRole('button', { name: /Publish/ })).not.toBeInTheDocument()
    expect(within(drawer).getByText('Only administrators can change the JavaScript functions.')).toBeInTheDocument()
  })
})

describe('declaredFunctions', () => {
  it('finds function declarations and arrow functions with their parameters', () => {
    const script = `function a(x, y) {}\nasync function b() {}\nconst c = (n) => n\nlet d = v => v\nvar e = function (p, q) {}\nconst NOT_A_FUNCTION = 3`
    expect(declaredFunctions(script)).toEqual(['a(x, y)', 'b()', 'c(n)', 'd(v)', 'e(p, q)'])
  })
})
