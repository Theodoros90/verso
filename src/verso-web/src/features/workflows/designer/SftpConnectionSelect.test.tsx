import { render, screen, waitFor } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { describe, expect, it, vi } from 'vitest'

import { json } from '@/test/configuration'

import { SftpConnectionSelect } from './SftpConnectionSelect'

const OPTIONS_URL = '/api/v1/sftp-connection-options'

function stubOptions(options: unknown, status = 200) {
  const fetchMock = vi.fn(async (url: RequestInfo | URL) => (String(url) === OPTIONS_URL ? json(options, status) : json({}, 404)))
  vi.stubGlobal('fetch', fetchMock)
  return fetchMock
}

const options = [
  { key: 'partner', name: 'Partner SFTP', allowsUploads: true, allowsReading: false },
  { key: 'archive', name: 'Archive SFTP', allowsUploads: false, allowsReading: true },
]

describe('SftpConnectionSelect', () => {
  it('lists the active connections, offers None (simulated), and reports the chosen key', async () => {
    stubOptions(options)
    const onChange = vi.fn()
    render(<SftpConnectionSelect aria-label="SFTP connection" value="" onChange={onChange} />)

    const select = screen.getByRole('combobox', { name: 'SFTP connection' })
    await waitFor(() => expect(screen.getByRole('option', { name: 'Partner SFTP' })).toBeInTheDocument())
    expect(screen.getByRole('option', { name: 'Archive SFTP, uploads off' })).toBeInTheDocument()
    expect(screen.getByRole('option', { name: /None \(simulated/ })).toBeInTheDocument()

    await userEvent.selectOptions(select, 'partner')
    expect(onChange).toHaveBeenCalledWith('partner')
  })

  it('warns when uploads are switched off for the chosen connection', async () => {
    stubOptions(options)
    render(<SftpConnectionSelect aria-label="SFTP connection" value="archive" onChange={() => {}} />)

    expect(await screen.findByRole('alert')).toHaveTextContent('Uploads are switched off for this connection.')
  })

  it('for a folder input, marks and warns about the reading switch instead of uploads', async () => {
    stubOptions(options)
    render(<SftpConnectionSelect aria-label="SFTP connection" requiresReading value="partner" onChange={() => {}} />)

    expect(await screen.findByRole('option', { name: 'Partner SFTP, reading off' })).toBeInTheDocument()
    expect(screen.getByRole('option', { name: 'Archive SFTP' })).toBeInTheDocument()
    expect(screen.getByRole('option', { name: 'None (simulated: nothing is read)' })).toBeInTheDocument()
    expect(screen.getByRole('alert')).toHaveTextContent('Reading files is switched off for this connection.')
  })

  it('keeps a saved key that is no longer listed, marked as unknown', async () => {
    stubOptions(options)
    render(<SftpConnectionSelect aria-label="SFTP connection" value="gone" onChange={() => {}} />)

    expect(await screen.findByRole('option', { name: 'Unknown connection (gone)' })).toBeInTheDocument()
  })

  it('says when the connections could not be loaded', async () => {
    stubOptions({}, 500)
    render(<SftpConnectionSelect aria-label="SFTP connection" value="" onChange={() => {}} />)

    expect(await screen.findByRole('alert')).toHaveTextContent('The connections could not be loaded.')
  })
})
