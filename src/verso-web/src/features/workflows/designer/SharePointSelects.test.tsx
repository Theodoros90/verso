import { render, screen } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { beforeEach, describe, expect, it, vi } from 'vitest'

import { json } from '@/test/configuration'

import { SharePointConnectionSelect, SharePointSiteSelect } from './SharePointSelects'

const LOANS = 'https://bank.sharepoint.com/sites/Loans'
const CARDS = 'https://bank.sharepoint.com/sites/Cards'

const stub = (options: unknown, status = 200) =>
  vi.stubGlobal('fetch', vi.fn(async (url: RequestInfo | URL) => (String(url) === '/api/v1/sharepoint-connection-options' ? json(options, status) : json({}, 404))))

beforeEach(() =>
  stub([
    { key: 'bank', name: 'Bank files', allowsReading: true, sites: [LOANS, CARDS] },
    { key: 'old', name: 'Old files', allowsReading: false, sites: [CARDS] },
  ]),
)

describe('SharePointConnectionSelect', () => {
  it('lists the active connections, has no simulated choice, and reports the chosen key', async () => {
    const onChange = vi.fn()
    render(<SharePointConnectionSelect aria-label="Connection" value="" onChange={onChange} />)
    expect(await screen.findByRole('option', { name: 'Old files, reading off' })).toBeInTheDocument()
    expect(screen.queryByRole('option', { name: /simulated/ })).not.toBeInTheDocument()
    await userEvent.selectOptions(screen.getByRole('combobox'), 'bank')
    expect(onChange).toHaveBeenCalledWith('bank')
  })

  it('warns when reading is off, and keeps a key that is no longer listed', async () => {
    const { rerender } = render(<SharePointConnectionSelect aria-label="Connection" value="old" onChange={() => {}} />)
    expect(await screen.findByRole('alert')).toHaveTextContent('Reading is switched off for this connection.')
    rerender(<SharePointConnectionSelect aria-label="Connection" value="gone" onChange={() => {}} />)
    expect(screen.getByRole('option', { name: 'Unknown connection (gone)' })).toBeInTheDocument()
  })

  it('says when the connections could not be loaded', async () => {
    stub({}, 500)
    render(<SharePointConnectionSelect aria-label="Connection" value="" onChange={() => {}} />)
    expect(await screen.findByRole('alert')).toHaveTextContent('The connections could not be loaded.')
  })
})

describe('SharePointSiteSelect', () => {
  it('offers only the sites of the chosen connection', async () => {
    const onChange = vi.fn()
    render(<SharePointSiteSelect aria-label="Site" connection="bank" value="" onChange={onChange} />)
    await screen.findByRole('option', { name: LOANS })
    await userEvent.selectOptions(screen.getByRole('combobox'), CARDS)
    expect(onChange).toHaveBeenCalledWith(CARDS)
  })

  it('asks for a connection first', () => {
    render(<SharePointSiteSelect aria-label="Site" connection="" value="" onChange={() => {}} />)
    expect(screen.getByRole('option', { name: 'Choose a connection first' })).toBeInTheDocument()
  })

  it('keeps and marks a saved site that is not in the list of the connection', async () => {
    render(<SharePointSiteSelect aria-label="Site" connection="old" value={LOANS} onChange={() => {}} />)
    expect(await screen.findByRole('alert')).toHaveTextContent('This site is not in the connection')
    expect(screen.getByRole('combobox')).toHaveValue(LOANS)
  })
})
