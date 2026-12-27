import { render, screen, waitFor } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { describe, expect, it, vi } from 'vitest'

import { json } from '@/test/configuration'

import { FtpsConnectionSelect } from './FtpsConnectionSelect'

const OPTIONS_URL = '/api/v1/ftps-connection-options'

function stubOptions(options: unknown, status = 200) {
  const fetchMock = vi.fn(async (url: RequestInfo | URL) => (String(url) === OPTIONS_URL ? json(options, status) : json({}, 404)))
  vi.stubGlobal('fetch', fetchMock)
  return fetchMock
}

const options = [
  { key: 'partner', name: 'Partner FTPS', allowsReading: true, allowsUploads: false },
  { key: 'archive', name: 'Archive FTPS', allowsReading: false, allowsUploads: true },
]

describe('FtpsConnectionSelect', () => {
  it('lists the active connections, has no simulated choice, and reports the chosen key', async () => {
    stubOptions(options)
    const onChange = vi.fn()
    render(<FtpsConnectionSelect aria-label="FTPS connection" value="" onChange={onChange} />)

    const select = screen.getByRole('combobox', { name: 'FTPS connection' })
    await waitFor(() => expect(screen.getByRole('option', { name: 'Partner FTPS' })).toBeInTheDocument())
    expect(screen.getByRole('option', { name: 'Archive FTPS, reading off' })).toBeInTheDocument()
    expect(screen.queryByRole('option', { name: /simulated/ })).not.toBeInTheDocument()

    await userEvent.selectOptions(select, 'partner')
    expect(onChange).toHaveBeenCalledWith('partner')
  })

  it('warns when reading is switched off for the chosen connection', async () => {
    stubOptions(options)
    render(<FtpsConnectionSelect aria-label="FTPS connection" value="archive" onChange={() => {}} />)

    expect(await screen.findByRole('alert')).toHaveTextContent('Reading files is switched off for this connection.')
  })

  it('looks at the uploads switch for an upload step', async () => {
    stubOptions(options)
    render(<FtpsConnectionSelect aria-label="FTPS connection" value="partner" onChange={() => {}} requiresUploads />)

    expect(await screen.findByRole('alert')).toHaveTextContent('Uploads are switched off for this connection.')
    expect(screen.getByRole('option', { name: 'Partner FTPS, uploads off' })).toBeInTheDocument()
    expect(screen.getByRole('option', { name: 'Archive FTPS' })).toBeInTheDocument()
  })

  it('keeps a saved key that is no longer listed, marked as unknown', async () => {
    stubOptions(options)
    render(<FtpsConnectionSelect aria-label="FTPS connection" value="gone" onChange={() => {}} />)

    expect(await screen.findByRole('option', { name: 'Unknown connection (gone)' })).toBeInTheDocument()
  })

  it('says when the connections could not be loaded', async () => {
    stubOptions({}, 500)
    render(<FtpsConnectionSelect aria-label="FTPS connection" value="" onChange={() => {}} />)

    expect(await screen.findByRole('alert')).toHaveTextContent('The connections could not be loaded.')
  })
})
