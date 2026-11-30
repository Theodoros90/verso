import { render, screen, waitFor } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { describe, expect, it, vi } from 'vitest'

import { json } from '@/test/configuration'

import { MailboxConnectionSelect } from './MailboxConnectionSelect'

const OPTIONS_URL = '/api/v1/mailbox-connection-options'

function stubOptions(options: unknown, status = 200) {
  const fetchMock = vi.fn(async (url: RequestInfo | URL) => (String(url) === OPTIONS_URL ? json(options, status) : json({}, 404)))
  vi.stubGlobal('fetch', fetchMock)
  return fetchMock
}

const options = [
  { key: 'accounts', name: 'Accounts inbox', provider: 'microsoft-365', allowsReading: true },
  { key: 'sales', name: 'Sales inbox', provider: 'imap', allowsReading: false },
]

describe('MailboxConnectionSelect', () => {
  it('lists the active connections with their type, offers None (simulated), and reports the chosen key', async () => {
    stubOptions(options)
    const onChange = vi.fn()
    render(<MailboxConnectionSelect aria-label="Mailbox connection" value="" onChange={onChange} />)

    const select = screen.getByRole('combobox', { name: 'Mailbox connection' })
    await waitFor(() => expect(screen.getByRole('option', { name: 'Accounts inbox (Microsoft 365)' })).toBeInTheDocument())
    expect(screen.getByRole('option', { name: 'Sales inbox (IMAP), reading off' })).toBeInTheDocument()
    expect(select).toHaveValue('')
    expect(screen.getByRole('option', { name: /None \(simulated/ })).toBeInTheDocument()

    await userEvent.selectOptions(select, 'accounts')
    expect(onChange).toHaveBeenCalledWith('accounts')
  })

  it('warns when reading is switched off for the chosen mailbox', async () => {
    stubOptions(options)
    render(<MailboxConnectionSelect aria-label="Mailbox connection" value="sales" onChange={() => {}} />)

    expect(await screen.findByRole('alert')).toHaveTextContent('Reading is switched off for this mailbox.')
  })

  it('keeps a saved key that is no longer listed, marked as unknown', async () => {
    stubOptions(options)
    render(<MailboxConnectionSelect aria-label="Mailbox connection" value="gone" onChange={() => {}} />)

    expect(await screen.findByRole('option', { name: 'Unknown connection (gone)' })).toBeInTheDocument()
    expect(screen.getByRole('combobox', { name: 'Mailbox connection' })).toHaveValue('gone')
  })

  it('says when the connections could not be loaded', async () => {
    stubOptions({}, 500)
    render(<MailboxConnectionSelect aria-label="Mailbox connection" value="" onChange={() => {}} />)

    expect(await screen.findByRole('alert')).toHaveTextContent('The connections could not be loaded.')
  })
})
