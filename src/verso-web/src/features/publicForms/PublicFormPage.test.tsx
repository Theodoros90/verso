import { cleanup, render, screen } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { createMemoryRouter, RouterProvider } from 'react-router'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'

import { formField } from '../workflows/form/formModel'

import { PublicFormPage } from './PublicFormPage'

const json = (body: unknown, status = 200) => new Response(JSON.stringify(body), { status, headers: { 'Content-Type': 'application/json' } })
const token = 'A'.repeat(43)
const form = {
  name: 'Confirm your details',
  expiresAt: '2026-12-31T00:00:00Z',
  challenge: '1766534400.0123456789abcdef.tag',
  bits: 4,
  fields: [formField({ label: 'Name', path: 'name', type: 'text', required: true }), formField({ label: 'Contact by', path: 'contact', type: 'choice', options: ['Email', 'Phone'] })],
}

let fetchMock: ReturnType<typeof vi.fn>

function openPage() {
  const router = createMemoryRouter([{ path: '/f/:token', element: <PublicFormPage /> }], { initialEntries: [`/f/${token}`] })
  render(<RouterProvider router={router} />)
}

beforeEach(() => {
  fetchMock = vi.fn(async (_url: string, init?: RequestInit) => (init?.method === 'POST' ? new Response(JSON.stringify({ received: true }), { status: 202 }) : json(form)))
  vi.stubGlobal('fetch', fetchMock)
})

afterEach(() => {
  cleanup()
  vi.unstubAllGlobals()
})

describe('PublicFormPage', () => {
  it('shows the form without signing in, solves the check and thanks the customer', async () => {
    openPage()
    const user = userEvent.setup()
    await user.type(await screen.findByLabelText('Name *'), 'Ann')
    await user.click(screen.getByRole('button', { name: 'Send' }))

    expect(await screen.findByRole('status')).toHaveTextContent('Thank you')
    const [url, init] = fetchMock.mock.calls.at(-1) as [string, RequestInit]
    expect(url).toBe(`/api/v1/public/forms/${token}`)
    const body = JSON.parse(init.body as string) as { answers: unknown; challenge: string; nonce: string; website: unknown }
    expect(body.answers).toEqual({ name: 'Ann' })
    expect(body.challenge).toBe(form.challenge)
    expect(body.website).toBeNull()
    expect(new Headers(init.headers).get('Authorization')).toBeNull() // never a token
  })

  it('says only that the link is no longer valid when the server does not know it', async () => {
    fetchMock.mockResolvedValue(json({ code: 'form.link_invalid', title: 'Not Found' }, 404))
    openPage()

    expect(await screen.findByText(/This link is no longer valid/)).toBeInTheDocument()
  })

  it('shows the answers the server refused next to their fields', async () => {
    fetchMock.mockImplementation(async (_url: string, init?: RequestInit) =>
      init?.method === 'POST' ? json({ detail: 'Some answers need attention.', errors: { 'answers.name': ["'Name' (name) must be text."] } }, 400) : json(form),
    )
    openPage()
    const user = userEvent.setup()
    await user.type(await screen.findByLabelText('Name *'), 'Ann')
    await user.click(screen.getByRole('button', { name: 'Send' }))

    expect(await screen.findByText("'Name' (name) must be text.")).toBeInTheDocument()
    expect(screen.getByRole('alert')).toHaveTextContent('Some answers need attention.')
  })
})
