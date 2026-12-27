import { screen, waitFor, within } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { describe, expect, it } from 'vitest'

import type { PrinterConnectionDto } from '@/lib/api/generated'
import { json, openConfiguration } from '@/test/configuration'

import { blankPrinter, printerBody, validatePrinter } from './PrinterFields'

const PINNED = 'B'.repeat(64)
const OTHER = 'C'.repeat(64)
const offers = { acceptsPdf: true, acceptingJobs: true, papers: ['a4', 'letter'], trays: ['tray-1', 'tray-2'], sides: ['one-sided', 'long-edge'], colors: ['monochrome'], maxCopies: 99 }

const connection = (over: Partial<PrinterConnectionDto> = {}): PrinterConnectionDto => ({
  id: 'p-1', key: 'office', name: 'Office printer', host: 'printer.example.test', port: 631, path: '/ipp/print', certificateThumbprint: PINNED, authType: 'none', userName: '',
  timeoutSeconds: 20, isActive: true, hasPassword: false, allowPrinting: false, capabilities: null, updatedAt: '2026-12-27T10:00:00Z', updatedBy: 'dev.admin', ...over,
})

/** A tiny in-memory printer connections API that remembers what it was sent. */
function printerApi(initial: PrinterConnectionDto[], outcome: Record<string, unknown> = { status: 'Succeeded', capabilities: offers, presentedThumbprint: PINNED, certificateTrusted: false }) {
  const items = [...initial]
  const bodies: Record<string, unknown>[] = []
  const test = { id: 't1', connectionKey: 'office', requestedAt: '2026-12-27T10:00:00Z', code: null, message: null }
  const handler = (url: string, init?: RequestInit) => {
    if (!url.startsWith('/api/v1/printer-connections')) return undefined
    const method = init?.method ?? 'GET'
    if (method === 'GET' && url.includes('/tests/')) return json({ ...test, ...outcome })
    if (method === 'GET') return json(items)
    if (method === 'POST' && url.endsWith('/tests')) return json({ ...test, status: 'Queued' }, 202)
    const body = JSON.parse(String(init!.body)) as Record<string, unknown>
    bodies.push(body)
    if (method === 'POST') {
      items.push(connection({ id: 'p-9', key: String(body.key), name: String(body.name) }))
      return json(items[items.length - 1], 201)
    }
    return json(items.find((x) => url.includes(x.id))!)
  }
  return { handler, bodies }
}

describe('printerBody and validatePrinter', () => {
  it('fills in the usual port and path, drops the login when there is none and leaves the switch to the server when untouched', () => {
    const body = printerBody({ ...blankPrinter, key: 'p', host: ' printer.example.test ', userName: 'left over', password: 'left over', printingTouched: false }, ' Name ')
    expect(body).toMatchObject({ name: 'Name', host: 'printer.example.test', port: 631, path: '/ipp/print', authType: 'none', userName: '', password: null, allowPrinting: null })
  })

  it('checks host, path, login, thumbprint and port', () => {
    const bad = { ...blankPrinter, key: 'ok-key', host: 'ipp://host', path: '/ipp/%2E%2e/x', authType: 'basic' as const, certificateThumbprint: 'AB', port: '70000' }
    expect(Object.keys(validatePrinter(bad, 'n', false)).sort()).toEqual(['certificateThumbprint', 'host', 'path', 'port', 'userName'])
    expect(validatePrinter({ ...blankPrinter, key: 'ok-key', host: 'h.example', path: '/printers/HP%20Laser/.printer' }, 'n', false)).toEqual({})
  })
})

describe('Printer connections (Connections tab)', () => {
  it('shows printers in Delivery channels with their address and whether workflows may print', async () => {
    const drawer = await openConfiguration('Connections', printerApi([connection({ allowPrinting: true })]).handler)
    const card = (await within(drawer).findByRole('heading', { name: 'Office printer' })).closest('li')!
    expect(card.closest('section')).toHaveAccessibleName('Delivery channels')
    expect(within(card).getByText('printer.example.test/ipp/print')).toBeInTheDocument()
    expect(within(card).getByText('Certificate pinned')).toBeInTheDocument()
    expect(within(card).getByText('Printing on')).toBeInTheDocument()
  })

  it('creates a printer, sending the typed password once and never showing it again', async () => {
    const api = printerApi([])
    const drawer = await openConfiguration('Connections', api.handler)
    await userEvent.click(await within(drawer).findByRole('button', { name: 'New connection' }))
    const dialog = screen.getByRole('dialog', { name: 'New connection' })
    await userEvent.selectOptions(within(dialog).getByLabelText('Authentication'), 'Printer (IPP)')
    expect(within(dialog).getByLabelText('Group')).toHaveValue('Delivery channels')
    expect(within(dialog).queryByLabelText('Password')).not.toBeInTheDocument()
    await userEvent.type(within(dialog).getByLabelText('Name'), 'Front desk')
    await userEvent.type(within(dialog).getByLabelText('Printer or print server'), 'desk.example.test')
    await userEvent.selectOptions(within(dialog).getByLabelText('Sign-in'), 'basic')
    await userEvent.type(within(dialog).getByLabelText('User name'), 'print')
    await userEvent.type(within(dialog).getByLabelText('Password'), 'pw-not-real')
    await userEvent.type(within(dialog).getByLabelText('Connection key'), 'front-desk')
    await userEvent.click(within(dialog).getByRole('button', { name: 'Create connection' }))

    expect(await within(drawer).findByText(/Printer connection “Front desk” created/)).toBeInTheDocument()
    expect(api.bodies).toHaveLength(1)
    expect(api.bodies[0]).toMatchObject({ key: 'front-desk', authType: 'basic', userName: 'print', password: 'pw-not-real', allowPrinting: false })
    expect(document.body.textContent).not.toContain('pw-not-real')
  }, 15000)

  it('asks before allowing printing, with the safe choice focused', async () => {
    const api = printerApi([connection()])
    const drawer = await openConfiguration('Connections', api.handler)
    await userEvent.click(await within(drawer).findByRole('button', { name: 'Configure Office printer' }))
    const dialog = screen.getByRole('dialog', { name: 'Office printer' })
    await userEvent.click(within(dialog).getByRole('switch', { name: 'Allow workflows to print' }))
    const confirm = within(dialog).getByRole('group', { name: 'Confirm printing' })
    expect(within(confirm).getByRole('button', { name: 'Keep printing off' })).toHaveFocus()
    await userEvent.click(within(confirm).getByRole('button', { name: 'Allow printing' }))
    await userEvent.click(within(dialog).getByRole('button', { name: 'Save settings' }))
    await waitFor(() => expect(api.bodies).toHaveLength(1))
    expect(api.bodies[0]).toMatchObject({ allowPrinting: true })
  })

  it('tests a saved printer and says what it offers', async () => {
    const drawer = await openConfiguration('Connections', printerApi([connection()]).handler)
    await userEvent.click(await within(drawer).findByRole('button', { name: 'Configure Office printer' }))
    await userEvent.click(within(screen.getByRole('dialog', { name: 'Office printer' })).getByRole('button', { name: 'Test connection' }))
    expect(await screen.findByText(/accepts PDF · paper A4, Letter · trays tray-1, tray-2 · prints on both sides · black and white only · up to 99 copies/, undefined, { timeout: 4000 })).toBeInTheDocument()
  })

  it('warns about a changed certificate and copies its thumbprint on request', async () => {
    const drawer = await openConfiguration('Connections', printerApi([connection()], { status: 'Failed', code: 'print.certificate_mismatch', message: 'Mismatch.', presentedThumbprint: OTHER, certificateTrusted: false }).handler)
    await userEvent.click(await within(drawer).findByRole('button', { name: 'Configure Office printer' }))
    const dialog = screen.getByRole('dialog', { name: 'Office printer' })
    await userEvent.click(within(dialog).getByRole('button', { name: 'Test connection' }))
    expect(await within(dialog).findByText(/differs from the pinned thumbprint/, undefined, { timeout: 4000 })).toBeInTheDocument()
    await userEvent.click(within(dialog).getByRole('button', { name: 'Use this thumbprint' }))
    expect(within(dialog).getByLabelText('Certificate thumbprint (optional)')).toHaveValue(OTHER)
  })
})
