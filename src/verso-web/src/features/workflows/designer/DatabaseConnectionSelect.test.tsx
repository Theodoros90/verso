import { render, screen, waitFor } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { describe, expect, it, vi } from 'vitest'

import { json } from '@/test/configuration'

import { DatabaseConnectionSelect } from './DatabaseConnectionSelect'

function stubOptions(options: unknown, status = 200) {
  const fetchMock = vi.fn(async (url: RequestInfo | URL) => (String(url) === '/api/v1/database-connection-options' ? json(options, status) : json({}, 404)))
  vi.stubGlobal('fetch', fetchMock)
  return fetchMock
}

describe('DatabaseConnectionSelect', () => {
  it('lists the active connections with the display name of their provider and reports the chosen key', async () => {
    // The API sends the stored provider value (SqlServer, PostgreSql, MySql, Oracle); the dropdown shows its display name.
    stubOptions([
      { key: 'core-db', name: 'Core DB', provider: 'SqlServer' },
      { key: 'reports', name: 'Reports', provider: 'PostgreSql' },
      { key: 'shop', name: 'Shop', provider: 'MySql' },
      { key: 'ledger', name: 'Ledger', provider: 'Oracle' },
    ])
    const onChange = vi.fn()
    render(<DatabaseConnectionSelect aria-label="Database connection" value="" onChange={onChange} />)

    await waitFor(() => expect(screen.getByRole('option', { name: 'Core DB (SQL Server)' })).toBeInTheDocument())
    expect(screen.getByRole('option', { name: 'Reports (PostgreSQL)' })).toBeInTheDocument()
    expect(screen.getByRole('option', { name: 'Shop (MySQL / MariaDB)' })).toBeInTheDocument()
    expect(screen.getByRole('option', { name: 'Ledger (Oracle)' })).toBeInTheDocument()
    expect(screen.queryByRole('option', { name: 'Core DB (SqlServer)' })).not.toBeInTheDocument()
    await userEvent.selectOptions(screen.getByRole('combobox', { name: 'Database connection' }), 'reports')
    expect(onChange).toHaveBeenCalledWith('reports')
  })

  it('says so when there are no connections yet', async () => {
    stubOptions([])
    render(<DatabaseConnectionSelect aria-label="Database connection" value="" onChange={() => {}} />)
    expect(await screen.findByRole('option', { name: 'No connections yet. Create one in Configuration, Connections.' })).toBeInTheDocument()
  })

  it('keeps a saved key that is not in the list, shown as an unknown connection', async () => {
    stubOptions([{ key: 'core-db', name: 'Core DB', provider: 'SqlServer' }])
    render(<DatabaseConnectionSelect aria-label="Database connection" value="old-db" onChange={() => {}} />)
    await waitFor(() => expect(screen.getByRole('option', { name: 'Unknown connection (old-db)' })).toBeInTheDocument())
    expect(screen.getByRole('combobox', { name: 'Database connection' })).toHaveValue('old-db')
  })

  describe('when the step changes data (requiresWrites)', () => {
    const options = [
      { key: 'core-db', name: 'Core DB', provider: 'SqlServer', allowsWrites: false },
      { key: 'ledger', name: 'Ledger', provider: 'Oracle', allowsWrites: true },
    ]
    const warning = 'Writes are switched off for this connection. An administrator can switch them on in Configuration, Connections.'

    it('warns under the select when the chosen connection does not allow writes, and keeps the saved key', async () => {
      stubOptions(options)
      render(<DatabaseConnectionSelect aria-label="Database connection" requiresWrites value="core-db" onChange={() => {}} />)
      expect(await screen.findByText(warning)).toBeInTheDocument()
      expect(screen.getByRole('combobox', { name: 'Database connection' })).toHaveValue('core-db')
      expect(screen.getByRole('combobox', { name: 'Database connection' })).toHaveAccessibleDescription(warning)
    })

    it('shows no warning for a connection that allows writes', async () => {
      stubOptions(options)
      render(<DatabaseConnectionSelect aria-label="Database connection" requiresWrites value="ledger" onChange={() => {}} />)
      await screen.findByRole('option', { name: 'Ledger (Oracle)' })
      expect(screen.queryByText(warning)).not.toBeInTheDocument()
    })

    it('marks the connections that do not allow writes in the list', async () => {
      stubOptions(options)
      render(<DatabaseConnectionSelect aria-label="Database connection" requiresWrites value="" onChange={() => {}} />)
      expect(await screen.findByRole('option', { name: 'Core DB (SQL Server), writes off' })).toBeInTheDocument()
      expect(screen.getByRole('option', { name: 'Ledger (Oracle)' })).toBeInTheDocument()
    })

    it('does not change a saved key that is unknown', async () => {
      stubOptions(options)
      render(<DatabaseConnectionSelect aria-label="Database connection" requiresWrites value="old-db" onChange={() => {}} />)
      await waitFor(() => expect(screen.getByRole('option', { name: 'Unknown connection (old-db)' })).toBeInTheDocument())
      expect(screen.queryByText(warning)).not.toBeInTheDocument()
    })
  })

  describe('when the step calls a stored procedure (requiresProcedures, ADR 0039)', () => {
    const options = [
      { key: 'core-db', name: 'Core DB', provider: 'SqlServer', allowsWrites: false, allowsProcedures: false },
      { key: 'shop', name: 'Shop', provider: 'MySql', allowsWrites: true, allowsProcedures: true },
      { key: 'reports', name: 'Reports', provider: 'PostgreSql', allowsWrites: true, allowsProcedures: false },
    ]

    it('marks connections with procedures off, and those whose type is not supported', async () => {
      stubOptions(options)
      render(<DatabaseConnectionSelect aria-label="Database connection" requiresProcedures value="" onChange={() => {}} />)
      expect(await screen.findByRole('option', { name: 'Core DB (SQL Server), procedures off' })).toBeInTheDocument()
      expect(screen.getByRole('option', { name: 'Shop (MySQL / MariaDB)' })).toBeInTheDocument()
      expect(screen.getByRole('option', { name: 'Reports (PostgreSQL), procedures not supported' })).toBeInTheDocument()
    })

    it('a procedure that changes data also needs writes: both are named', async () => {
      stubOptions(options)
      render(<DatabaseConnectionSelect aria-label="Database connection" requiresProcedures requiresWrites value="core-db" onChange={() => {}} />)
      expect(await screen.findByRole('option', { name: 'Core DB (SQL Server), procedures off, writes off' })).toBeInTheDocument()
      expect(screen.getByRole('alert')).toHaveTextContent('Stored procedures and writes are switched off for this connection.')
    })

    it('warns about the chosen connection, and says a PostgreSQL one cannot be used', async () => {
      stubOptions(options)
      const { unmount } = render(<DatabaseConnectionSelect aria-label="Database connection" requiresProcedures value="core-db" onChange={() => {}} />)
      expect(await screen.findByText('Stored procedures are switched off for this connection. An administrator can switch them on in Configuration, Connections.')).toBeInTheDocument()
      unmount()
      render(<DatabaseConnectionSelect aria-label="Database connection" requiresProcedures value="reports" onChange={() => {}} />)
      expect(await screen.findByText(/does not call stored procedures on PostgreSQL or Oracle yet/)).toBeInTheDocument()
    })

    it('no warning for a connection that allows procedures', async () => {
      stubOptions(options)
      render(<DatabaseConnectionSelect aria-label="Database connection" requiresProcedures value="shop" onChange={() => {}} />)
      await screen.findByRole('option', { name: 'Shop (MySQL / MariaDB)' })
      expect(screen.queryByRole('alert')).not.toBeInTheDocument()
    })
  })

  it('shows neither warning nor marker without the flag', async () => {
    stubOptions([{ key: 'core-db', name: 'Core DB', provider: 'SqlServer', allowsWrites: false }])
    render(<DatabaseConnectionSelect aria-label="Database connection" value="core-db" onChange={() => {}} />)
    expect(await screen.findByRole('option', { name: 'Core DB (SQL Server)' })).toBeInTheDocument()
    expect(screen.queryByText(/Writes are switched off/)).not.toBeInTheDocument()
  })

  describe('when None is a choice (allowNone, the Database query input)', () => {
    it('offers None (simulated) first, then the connections, and reports an empty key for None', async () => {
      stubOptions([{ key: 'core-db', name: 'Core DB', provider: 'SqlServer' }])
      const onChange = vi.fn()
      render(<DatabaseConnectionSelect aria-label="Database connection" allowNone value="core-db" onChange={onChange} />)
      await screen.findByRole('option', { name: 'Core DB (SQL Server)' })
      const options = screen.getAllByRole('option').map((o) => o.textContent)
      expect(options).toEqual(['None (simulated: runs are submitted to the API)', 'Core DB (SQL Server)'])
      await userEvent.selectOptions(screen.getByRole('combobox', { name: 'Database connection' }), '')
      expect(onChange).toHaveBeenCalledWith('')
    })

    it('keeps None selected when there are no connections, without the "choose" or "no connections" placeholders', async () => {
      const fetchMock = stubOptions([])
      render(<DatabaseConnectionSelect aria-label="Database connection" allowNone value="" onChange={() => {}} />)
      await waitFor(() => expect(fetchMock).toHaveBeenCalled())
      expect(screen.getByRole('combobox', { name: 'Database connection' })).toHaveValue('')
      expect(screen.getAllByRole('option').map((o) => o.textContent)).toEqual(['None (simulated: runs are submitted to the API)'])
    })
  })

  it('shows an error line and still keeps the saved key when the list cannot be loaded', async () => {
    stubOptions({ title: 'Forbidden' }, 403)
    render(<DatabaseConnectionSelect aria-label="Database connection" value="core-db" onChange={() => {}} />)
    const alert = await screen.findByRole('alert')
    expect(alert).toHaveTextContent('The connections could not be loaded.')
    expect(screen.getByRole('combobox', { name: 'Database connection' })).toHaveAccessibleDescription('The connections could not be loaded.')
    expect(screen.getByRole('combobox', { name: 'Database connection' })).toHaveValue('core-db')
  })
})
