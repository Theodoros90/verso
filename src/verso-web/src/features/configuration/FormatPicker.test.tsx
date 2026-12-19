import { render, screen, waitFor } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { afterEach, describe, expect, it, vi } from 'vitest'

import { FormatPicker } from './FormatPicker'

const set = (key: string, name: string, isDefault = false, isActive = true) => ({ key, name, isDefault, isActive })

function stubSets(items: ReturnType<typeof set>[]) {
  vi.stubGlobal('fetch', vi.fn(async () => new Response(JSON.stringify(items), { status: 200, headers: { 'Content-Type': 'application/json' } })))
}

afterEach(() => vi.unstubAllGlobals())

describe('FormatPicker', () => {
  it('offers the default and the active formats, and saves the choice', async () => {
    stubSets([set('default', 'English / EUR', true), set('greek', 'Greek / EUR'), set('old', 'Old', false, false)])
    const save = vi.fn(async (key: string | null) => key)
    render(<FormatPicker current={null} canEdit save={save} />)

    const select = await screen.findByRole('combobox', { name: 'Format' })
    await screen.findByRole('option', { name: 'Greek / EUR' })
    expect(screen.getAllByRole('option').map((o) => o.textContent)).toEqual(['Default format (English / EUR)', 'English / EUR', 'Greek / EUR'])
    expect(select).toHaveValue('')

    await userEvent.selectOptions(select, 'greek')
    await waitFor(() => expect(save).toHaveBeenCalledWith('greek'))
    expect(select).toHaveValue('greek')
  })

  it('still shows a deactivated format that is the current choice', async () => {
    stubSets([set('default', 'English / EUR', true), set('old', 'Old', false, false)])
    render(<FormatPicker current="old" canEdit save={async (k) => k} />)

    expect(await screen.findByRole('option', { name: 'Old (inactive)' })).toBeInTheDocument()
    expect(screen.getByRole('combobox', { name: 'Format' })).toHaveValue('old')
  })

  it('shows the error when the choice is refused and keeps the old one', async () => {
    stubSets([set('default', 'English / EUR', true), set('greek', 'Greek / EUR')])
    render(<FormatPicker current={null} canEdit save={async () => Promise.reject(new Error('This format is deactivated.'))} />)

    await screen.findByRole('option', { name: 'Greek / EUR' })
    await userEvent.selectOptions(screen.getByRole('combobox', { name: 'Format' }), 'greek')

    expect(await screen.findByRole('alert')).toHaveTextContent('This format is deactivated.')
    expect(screen.getByRole('combobox', { name: 'Format' })).toHaveValue('')
  })

  it('is plain text for people who cannot edit', async () => {
    stubSets([set('default', 'English / EUR', true), set('greek', 'Greek / EUR')])
    render(<FormatPicker current="greek" canEdit={false} save={async (k) => k} />)

    expect(await screen.findByLabelText('Format')).toHaveTextContent('Greek / EUR')
    expect(screen.queryByRole('combobox')).not.toBeInTheDocument()
  })
})
