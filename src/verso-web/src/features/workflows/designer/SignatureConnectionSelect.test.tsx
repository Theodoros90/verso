import { render, screen, waitFor } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { describe, expect, it, vi } from 'vitest'

import { json } from '@/test/configuration'

import { SignatureConnectionSelect } from './SignatureConnectionSelect'

const OPTIONS_URL = '/api/v1/signature-connection-options'

function stubOptions(options: unknown, status = 200) {
  const fetchMock = vi.fn(async (url: RequestInfo | URL) => (String(url) === OPTIONS_URL ? json(options, status) : json({}, 404)))
  vi.stubGlobal('fetch', fetchMock)
  return fetchMock
}

const options = [
  { key: 'docusign', name: 'DocuSign sandbox', allowsSending: true },
  { key: 'prod', name: 'DocuSign prod', allowsSending: false },
]

describe('SignatureConnectionSelect', () => {
  it('lists the active connections, offers None (simulated), and reports the chosen key', async () => {
    stubOptions(options)
    const onChange = vi.fn()
    render(<SignatureConnectionSelect aria-label="E-signature connection" value="" onChange={onChange} />)

    const select = screen.getByRole('combobox', { name: 'E-signature connection' })
    await waitFor(() => expect(screen.getByRole('option', { name: 'DocuSign sandbox' })).toBeInTheDocument())
    expect(screen.getByRole('option', { name: 'DocuSign prod, sending off' })).toBeInTheDocument()
    expect(screen.getByRole('option', { name: /None \(simulated/ })).toBeInTheDocument()

    await userEvent.selectOptions(select, 'docusign')
    expect(onChange).toHaveBeenCalledWith('docusign')
  })

  it('warns when sending is switched off for the chosen connection', async () => {
    stubOptions(options)
    render(<SignatureConnectionSelect aria-label="E-signature connection" value="prod" onChange={() => {}} />)

    expect(await screen.findByRole('alert')).toHaveTextContent('Sending is switched off for this connection.')
  })

  it('keeps a saved key that is no longer listed, marked as unknown', async () => {
    stubOptions(options)
    render(<SignatureConnectionSelect aria-label="E-signature connection" value="gone" onChange={() => {}} />)

    expect(await screen.findByRole('option', { name: 'Unknown connection (gone)' })).toBeInTheDocument()
  })

  it('says when the connections could not be loaded', async () => {
    stubOptions({}, 500)
    render(<SignatureConnectionSelect aria-label="E-signature connection" value="" onChange={() => {}} />)

    expect(await screen.findByRole('alert')).toHaveTextContent('The connections could not be loaded.')
  })
})
