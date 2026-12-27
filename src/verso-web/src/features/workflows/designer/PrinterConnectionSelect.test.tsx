import { render, screen, waitFor } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { beforeEach, describe, expect, it, vi } from 'vitest'

import { json } from '@/test/configuration'

import { PrinterConnectionSelect, PrinterTrayInput } from './PrinterConnectionSelect'

const capabilities = { acceptsPdf: true, acceptingJobs: true, papers: ['a4'], trays: ['tray-1', 'tray-2'], sides: ['one-sided'], colors: [], maxCopies: 1 }
const options = [
  { key: 'office', name: 'Office printer', allowsPrinting: true, capabilities },
  { key: 'desk', name: 'Front desk', allowsPrinting: false, capabilities: null },
]
const stub = (body: unknown, status = 200) => vi.stubGlobal('fetch', vi.fn(async (url: RequestInfo | URL) => (String(url) === '/api/v1/printer-connection-options' ? json(body, status) : json({}, 404))))

beforeEach(() => stub(options))

describe('PrinterConnectionSelect', () => {
  it('lists the active printers without a simulated choice and reports the chosen key', async () => {
    const onChange = vi.fn()
    render(<PrinterConnectionSelect aria-label="Printer" value="" onChange={onChange} />)
    await waitFor(() => expect(screen.getByRole('option', { name: 'Office printer' })).toBeInTheDocument())
    expect(screen.getByRole('option', { name: 'Front desk, printing off' })).toBeInTheDocument()
    expect(screen.queryByRole('option', { name: /simulated/ })).not.toBeInTheDocument()
    await userEvent.selectOptions(screen.getByRole('combobox', { name: 'Printer' }), 'office')
    expect(onChange).toHaveBeenCalledWith('office')
  })

  it('warns when printing is off, and keeps a saved key that is no longer listed', async () => {
    const { rerender } = render(<PrinterConnectionSelect aria-label="Printer" value="desk" onChange={() => {}} />)
    expect(await screen.findByRole('alert')).toHaveTextContent('Printing is switched off for this printer.')
    rerender(<PrinterConnectionSelect aria-label="Printer" value="gone" onChange={() => {}} />)
    expect(screen.getByRole('option', { name: 'Unknown printer (gone)' })).toBeInTheDocument()
  })

  it('says when the printers could not be loaded', async () => {
    stub({}, 500)
    render(<PrinterConnectionSelect aria-label="Printer" value="" onChange={() => {}} />)
    expect(await screen.findByRole('alert')).toHaveTextContent('The printers could not be loaded.')
  })
})

describe('PrinterTrayInput', () => {
  it('offers the trays of the chosen printer and points out one it did not list', async () => {
    const { container, rerender } = render(<PrinterTrayInput aria-label="Tray" connection="office" value="tray-9" onChange={() => {}} />)
    expect(await screen.findByText(/did not list this tray/)).toHaveTextContent('tray-1, tray-2')
    expect([...container.querySelectorAll('datalist option')].map((o) => o.getAttribute('value'))).toEqual(['tray-1', 'tray-2'])
    rerender(<PrinterTrayInput aria-label="Tray" connection="desk" value="tray-9" onChange={() => {}} />)
    expect(screen.getByText("Test connection fills in this printer's trays.")).toBeInTheDocument()
  })
})
