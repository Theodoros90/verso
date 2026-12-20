import { waitFor, within } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { describe, expect, it } from 'vitest'

import { setSession } from '@/lib/auth'

import { keyFromFileName, nameFromFileName } from './SharedImagesPanel'
import { json, openConfiguration } from '@/test/configuration'

const PNG = 'data:image/png;base64,iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNk+M9QDwADhgGAWjR9awAAAABJRU5ErkJggg=='

const logo = {
  key: 'logo',
  name: 'Company logo',
  revision: 2,
  revisionId: 'rev-2',
  contentType: 'image/png',
  sizeBytes: 2048,
  updatedAt: '2026-12-15T10:00:00Z',
  updatedBy: 'dev.admin',
  templates: 3,
  outdated: 2,
}

/** A tiny in-memory shared images API that records the requests it receives. */
function imagesApi() {
  const calls: { method: string; url: string; body?: Record<string, unknown> }[] = []
  let items = [logo]
  const handler = (url: string, init?: RequestInit) => {
    if (!url.startsWith('/api/v1/shared-images')) return undefined
    const method = init?.method ?? 'GET'
    const body = init?.body ? (JSON.parse(String(init.body)) as Record<string, unknown>) : undefined
    calls.push({ method, url, body })
    if (method === 'GET' && url === '/api/v1/shared-images') return json(items)
    if (method === 'GET') return json({ ...logo, dataUri: PNG })
    if (method === 'POST' && url === '/api/v1/shared-images') {
      items = [...items, { ...logo, key: String(body!.key), name: String(body!.name), revision: 1, templates: 0, outdated: 0 }]
      return json({ ...logo, key: body!.key, dataUri: PNG }, 201)
    }
    if (method === 'PUT') return json({ ...logo, revision: 3, dataUri: PNG })
    if (url.endsWith('/republish')) {
      items = [{ ...logo, outdated: 0 }]
      return json({ key: 'logo', revision: 2, templates: [{ templateId: 't1', key: 'INV', name: 'Invoice', versionNumber: 4 }] })
    }
    return undefined
  }
  return { handler, calls }
}

const pngFile = (name = 'logo.png') => new File([Uint8Array.from(atob(PNG.split(',')[1]!), (c) => c.charCodeAt(0))], name, { type: 'image/png' })

describe('Shared images tab', () => {
  it('lists the images, with how many templates are on an older picture', async () => {
    const drawer = await openConfiguration('Shared images', imagesApi().handler)

    const list = await within(drawer).findByRole('list', { name: 'Shared images' })
    expect(within(list).getByText('Company logo')).toBeInTheDocument()
    expect(within(list).getByText(/picture 2 · 2 KB · used by 3 templates/)).toBeInTheDocument()
    expect(within(list).getByText('2 templates on an older picture')).toBeInTheDocument()
    expect(await within(list).findByRole('img', { name: 'Company logo, picture 2' })).toHaveAttribute('src', PNG)
  })

  it('adds an image as a data URI', async () => {
    const api = imagesApi()
    const drawer = await openConfiguration('Shared images', api.handler)
    await within(drawer).findByRole('list', { name: 'Shared images' })

    await userEvent.type(within(drawer).getByLabelText('Key'), 'stamp')
    await userEvent.type(within(drawer).getByLabelText('Name'), 'Paid stamp')
    await userEvent.upload(within(drawer).getByLabelText('Pictures (PNG or JPEG, up to 500 KB each)'), pngFile('stamp.png'))
    await userEvent.click(within(drawer).getByRole('button', { name: 'Add image' }))

    await waitFor(() => expect(api.calls.some((c) => c.method === 'POST' && c.url === '/api/v1/shared-images')).toBe(true))
    const post = api.calls.find((c) => c.method === 'POST')!
    expect(post.body).toEqual({ key: 'stamp', name: 'Paid stamp', dataUri: PNG })
    expect(await within(drawer).findByText('Paid stamp')).toBeInTheDocument()
  })

  it('adds several images at once, each keyed and named after its file', async () => {
    const api = imagesApi()
    const drawer = await openConfiguration('Shared images', api.handler)
    await within(drawer).findByRole('list', { name: 'Shared images' })

    await userEvent.upload(within(drawer).getByLabelText('Pictures (PNG or JPEG, up to 500 KB each)'), [pngFile('Paid Stamp.png'), pngFile('logo.png'), pngFile('signature_cfo.png')])
    expect(within(drawer).getByLabelText('Key')).toBeDisabled()
    await userEvent.click(within(drawer).getByRole('button', { name: 'Add 3 images' }))

    expect(await within(drawer).findByText('Added 3 images.')).toBeInTheDocument()
    const posts = api.calls.filter((c) => c.method === 'POST' && c.url === '/api/v1/shared-images').map((c) => [c.body!.key, c.body!.name])
    // logo is taken by an existing image, so its file gets logo-2.
    expect(posts).toEqual([
      ['paid-stamp', 'Paid Stamp'],
      ['logo-2', 'logo'],
      ['signature-cfo', 'signature cfo'],
    ])
    expect(await within(drawer).findByText('signature cfo')).toBeInTheDocument()
  })

  it('fills in an empty key and name from the one file chosen', async () => {
    const drawer = await openConfiguration('Shared images', imagesApi().handler)
    await within(drawer).findByRole('list', { name: 'Shared images' })

    await userEvent.upload(within(drawer).getByLabelText('Pictures (PNG or JPEG, up to 500 KB each)'), pngFile('Bank Seal.png'))
    expect(within(drawer).getByLabelText('Key')).toHaveValue('bank-seal')
    expect(within(drawer).getByLabelText('Name')).toHaveValue('Bank Seal')
  })

  it('replaces the picture, keeping the name', async () => {
    const api = imagesApi()
    const drawer = await openConfiguration('Shared images', api.handler)
    await within(drawer).findByRole('list', { name: 'Shared images' })

    await userEvent.upload(within(drawer).getByLabelText('Replace the picture of Company logo'), pngFile())

    await waitFor(() => expect(api.calls.some((c) => c.method === 'PUT')).toBe(true))
    expect(api.calls.find((c) => c.method === 'PUT')).toMatchObject({ url: '/api/v1/shared-images/logo', body: { name: 'Company logo', dataUri: PNG } })
    expect(await within(drawer).findByRole('status')).toHaveTextContent('New picture saved')
  })

  it('publishes the templates on an older picture after a confirmation', async () => {
    const api = imagesApi()
    const drawer = await openConfiguration('Shared images', api.handler)
    await userEvent.click(await within(drawer).findByRole('button', { name: 'Publish 2 templates with the new picture' }))

    const dialog = await within(document.body).findByRole('dialog', { name: 'Publish with the new picture' })
    await userEvent.click(within(dialog).getByRole('button', { name: 'Publish' }))

    expect(await within(drawer).findByRole('status')).toHaveTextContent('Invoice (version 4)')
    expect(api.calls.some((c) => c.method === 'POST' && c.url === '/api/v1/shared-images/logo/republish')).toBe(true)
  })

  it('adds an image from pasted base64, as the bare base64 with spaces and line breaks', async () => {
    const api = imagesApi()
    const drawer = await openConfiguration('Shared images', api.handler)
    await within(drawer).findByRole('list', { name: 'Shared images' })

    const bare = PNG.split(',')[1]!
    await userEvent.type(within(drawer).getByLabelText('Key'), 'stamp')
    await userEvent.type(within(drawer).getByLabelText('Name'), 'Paid stamp')
    await userEvent.click(within(drawer).getByLabelText('Or paste base64'))
    await userEvent.paste(`${bare.slice(0, 30)}\n  ${bare.slice(30)}`)
    await userEvent.click(within(drawer).getByRole('button', { name: 'Add image' }))

    await waitFor(() => expect(api.calls.some((c) => c.method === 'POST' && c.url === '/api/v1/shared-images')).toBe(true))
    expect(api.calls.find((c) => c.method === 'POST')!.body).toEqual({ key: 'stamp', name: 'Paid stamp', dataUri: PNG })
  })

  it('replaces the picture from pasted base64, and shows a mistake in the dialog', async () => {
    const api = imagesApi()
    const drawer = await openConfiguration('Shared images', api.handler)
    await userEvent.click(await within(drawer).findByRole('button', { name: 'Paste base64 for Company logo' }))
    const dialog = await within(document.body).findByRole('dialog', { name: 'Paste base64' })

    await userEvent.click(within(dialog).getByLabelText('Base64'))
    await userEvent.paste('R0lGODlhAQABAAAAACw=') // a GIF
    await userEvent.click(within(dialog).getByRole('button', { name: 'Save picture' }))
    expect(await within(dialog).findByText('The base64 is not a PNG or JPEG picture.')).toBeInTheDocument()
    expect(api.calls.some((c) => c.method === 'PUT')).toBe(false)

    await userEvent.clear(within(dialog).getByLabelText('Base64'))
    await userEvent.paste(PNG)
    await userEvent.click(within(dialog).getByRole('button', { name: 'Save picture' }))

    await waitFor(() => expect(api.calls.find((c) => c.method === 'PUT')).toMatchObject({ body: { name: 'Company logo', dataUri: PNG } }))
    await waitFor(() => expect(within(document.body).queryByRole('dialog', { name: 'Paste base64' })).not.toBeInTheDocument())
  })

  it('is read-only for people who are not administrators', async () => {
    setSession({
      mode: 'Development',
      me: { id: 'dev.viewer', name: 'Vera Viewer', roles: ['Viewer'], permissions: { read: true, templateAuthoring: false, workflowAuthoring: false, operate: false, readPayload: false, readAudit: false, administer: false } },
      getToken: async () => 'dev:dev.viewer',
      signOut: () => undefined,
    })
    const drawer = await openConfiguration('Shared images', imagesApi().handler)

    await within(drawer).findByRole('list', { name: 'Shared images' })
    expect(within(drawer).queryByRole('form', { name: 'Add a shared image' })).not.toBeInTheDocument()
    expect(within(drawer).queryByRole('button', { name: /Publish/ })).not.toBeInTheDocument()
  })
})

describe('keys and names from file names', () => {
  it('makes a key the API accepts', () => {
    expect(keyFromFileName('Company Logo.PNG')).toBe('company-logo')
    expect(keyFromFileName('2026 header.jpg')).toBe('image-2026-header')
    expect(keyFromFileName('Café_stämp.png')).toBe('cafe-stamp')
    expect(keyFromFileName('---.png')).toBe('image')
    expect(keyFromFileName(`${'a'.repeat(60)}.png`)).toHaveLength(48)
    expect(nameFromFileName('company_logo-2026.png')).toBe('company logo 2026')
  })
})
