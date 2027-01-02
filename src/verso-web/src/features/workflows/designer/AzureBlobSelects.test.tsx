import { render, screen } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { beforeEach, describe, expect, it, vi } from 'vitest'

import { json } from '@/test/configuration'

import { AzureBlobConnectionSelect, AzureBlobContainerSelect } from './AzureBlobSelects'

const LOANS = 'loan-documents'
const CARDS = 'card-letters'

const stub = (options: unknown, status = 200) =>
  vi.stubGlobal('fetch', vi.fn(async (url: RequestInfo | URL) => (String(url) === '/api/v1/azure-blob-connection-options' ? json(options, status) : json({}, 404))))

beforeEach(() =>
  stub([
    { key: 'bank', name: 'Bank files', allowsReading: true, containers: [LOANS, CARDS] },
    { key: 'old', name: 'Old files', allowsReading: false, containers: [CARDS] },
  ]),
)

describe('AzureBlobConnectionSelect', () => {
  it('lists the active connections, has no simulated choice, and reports the chosen key', async () => {
    const onChange = vi.fn()
    render(<AzureBlobConnectionSelect aria-label="Connection" value="" onChange={onChange} />)
    expect(await screen.findByRole('option', { name: 'Old files, reading off' })).toBeInTheDocument()
    expect(screen.queryByRole('option', { name: /simulated/ })).not.toBeInTheDocument()
    await userEvent.selectOptions(screen.getByRole('combobox'), 'bank')
    expect(onChange).toHaveBeenCalledWith('bank')
  })

  it('warns when reading is off, and keeps a key that is no longer listed', async () => {
    const { rerender } = render(<AzureBlobConnectionSelect aria-label="Connection" value="old" onChange={() => {}} />)
    expect(await screen.findByRole('alert')).toHaveTextContent('Reading is switched off for this connection.')
    rerender(<AzureBlobConnectionSelect aria-label="Connection" value="gone" onChange={() => {}} />)
    expect(screen.getByRole('option', { name: 'Unknown connection (gone)' })).toBeInTheDocument()
  })

  it('says when the connections could not be loaded', async () => {
    stub({}, 500)
    render(<AzureBlobConnectionSelect aria-label="Connection" value="" onChange={() => {}} />)
    expect(await screen.findByRole('alert')).toHaveTextContent('The connections could not be loaded.')
  })
})

describe('AzureBlobContainerSelect', () => {
  it('offers only the containers of the chosen connection', async () => {
    const onChange = vi.fn()
    render(<AzureBlobContainerSelect aria-label="Container" connection="bank" value="" onChange={onChange} />)
    await screen.findByRole('option', { name: LOANS })
    await userEvent.selectOptions(screen.getByRole('combobox'), CARDS)
    expect(onChange).toHaveBeenCalledWith(CARDS)
  })

  it('asks for a connection first', () => {
    render(<AzureBlobContainerSelect aria-label="Container" connection="" value="" onChange={() => {}} />)
    expect(screen.getByRole('option', { name: 'Choose a connection first' })).toBeInTheDocument()
  })

  it('keeps and marks a saved container that is not in the list of the connection', async () => {
    render(<AzureBlobContainerSelect aria-label="Container" connection="old" value={LOANS} onChange={() => {}} />)
    expect(await screen.findByRole('alert')).toHaveTextContent('This container is not in the connection')
    expect(screen.getByRole('combobox')).toHaveValue(LOANS)
  })
})
