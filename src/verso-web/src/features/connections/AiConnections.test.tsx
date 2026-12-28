import { screen, waitFor, within } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { describe, expect, it } from 'vitest'

import type { AiConnectionDto } from '@/lib/api/generated'
import { json, openConfiguration } from '@/test/configuration'

import { aiBody, blankAi, toAiForm, validateAi } from './AiFields'

const connection = (over: Partial<AiConnectionDto> = {}): AiConnectionDto => ({
  id: 'a-1', key: 'azure-eu', name: 'Azure EU', provider: 'azure-openai', address: 'bank-ai.openai.azure.com', authType: 'api-key', tenantId: '', clientId: '', hasSecret: true,
  models: [{ name: 'gpt-main', label: 'Main', kind: 'standard' }, { name: 'gpt-think', label: '', kind: 'reasoning' }], processingLocation: 'EU Data Zone', allWorkflows: false, workflows: [],
  allowMappings: false, allowAssistant: false, isActive: true, updatedAt: '2026-12-28T10:00:00Z', updatedBy: 'dev.admin', ...over,
})

/** A tiny in-memory AI connections API that remembers what it was sent. */
function aiApi(initial: AiConnectionDto[], outcome: Record<string, unknown> = { status: 'Succeeded', elapsedMs: 1500 }) {
  const items = [...initial]
  const bodies: Record<string, unknown>[] = []
  const test = { id: 't1', connectionKey: 'azure-eu', model: 'gpt-main', requestedAt: '2026-12-28T10:00:00Z', code: null, message: null, elapsedMs: null, completedAt: null }
  const handler = (url: string, init?: RequestInit) => {
    if (url.startsWith('/api/v1/workflows?')) return json({ items: [{ id: 'w-1', name: 'Invoices' }, { id: 'w-2', name: 'Letters' }], page: 1, pageSize: 100, total: 2 })
    if (!url.startsWith('/api/v1/ai-connections')) return undefined
    const method = init?.method ?? 'GET'
    if (method === 'GET' && url.includes('/tests/')) return json({ ...test, ...outcome })
    if (method === 'GET') return json(items)
    bodies.push(JSON.parse(String(init!.body)) as Record<string, unknown>)
    if (url.endsWith('/tests')) return json({ ...test, status: 'Queued' }, 202)
    if (method === 'POST') {
      items.push(connection({ id: 'a-9', name: String(bodies.at(-1)!.name) }))
      return json(items.at(-1), 201)
    }
    return json(items[0])
  }
  return { handler, bodies }
}

describe('aiBody and validateAi', () => {
  it('leaves untouched permissions and an empty secret to the server', () => {
    const body = aiBody(toAiForm(connection({ workflows: [{ id: 'w-1', key: 'k', name: 'Invoices' }] })), ' Azure ')
    expect(body).toMatchObject({ name: 'Azure', secret: null, allWorkflows: null, workflowIds: null, allowMappings: null, allowAssistant: null, tenantId: null })
  })

  it('never says all workflows for a scope that was switched off', () => {
    expect(aiBody({ ...blankAi, scope: 'none', permissionsTouched: true }, 'n')).toMatchObject({ allWorkflows: false, workflowIds: [] })
    expect(aiBody({ ...blankAi, scope: 'chosen', workflowIds: ['w-1'], permissionsTouched: true }, 'n')).toMatchObject({ allWorkflows: false, workflowIds: ['w-1'] })
  })

  it('names what is missing', () => {
    expect(Object.keys(validateAi({ ...blankAi, provider: 'azure-openai', address: 'https://x.openai.azure.com', authType: 'entra', scope: 'chosen' }, '', null)).sort()).toEqual(
      ['address', 'clientId', 'key', 'models', 'name', 'processingLocation', 'secret', 'tenantId', 'workflowIds'],
    )
    // A saved key belongs to its sign-in type.
    const saved = connection()
    expect(validateAi(toAiForm(saved), 'n', saved)).toEqual({})
    expect(Object.keys(validateAi({ ...toAiForm(saved), authType: 'entra' }, 'n', saved))).toContain('secret')
  })
})

describe('AI connections (Connections tab)', () => {
  it('shows a cloud connection as outside the bank, with where data is processed and what may use it', async () => {
    const drawer = await openConfiguration('Connections', aiApi([connection()]).handler)
    const card = (await within(drawer).findByRole('heading', { name: 'Azure EU' })).closest('li')!
    expect(card.closest('section')).toHaveAccessibleName('AI models')
    expect(within(card).getByText('Outside the bank')).toBeInTheDocument()
    expect(within(card).getByText('EU Data Zone')).toBeInTheDocument()
    expect(within(card).getByText(/Used by nothing yet/)).toBeInTheDocument()
  })

  it('creates an Azure connection with nothing allowed and never shows the key again', async () => {
    const api = aiApi([])
    const drawer = await openConfiguration('Connections', api.handler)
    await userEvent.click(await within(drawer).findByRole('button', { name: 'New connection' }))
    const dialog = within(screen.getByRole('dialog', { name: 'New connection' }))
    await userEvent.selectOptions(dialog.getByLabelText('Authentication'), 'AI provider')
    expect(dialog.getByLabelText('Group')).toHaveValue('AI models')
    expect(dialog.getByRole('switch', { name: 'Allow the Assistant' })).toBeChecked() // the bank's own server
    await userEvent.selectOptions(dialog.getByLabelText('Provider'), 'azure-openai')
    for (const name of ['Allow chosen workflows', 'Allow Suggest mappings', 'Allow the Assistant']) expect(dialog.getByRole('switch', { name })).not.toBeChecked()
    await userEvent.type(dialog.getByLabelText('Name'), 'Azure')
    await userEvent.type(dialog.getByLabelText('Resource host name'), 'bank-ai.openai.azure.com')
    await userEvent.type(dialog.getByLabelText('API key'), 'key-not-real')
    await userEvent.type(dialog.getByLabelText('Where data is processed'), 'EU Data Zone')
    await userEvent.type(dialog.getByLabelText('Connection key'), 'azure')
    await userEvent.type(dialog.getByLabelText('Model 1 name'), 'gpt-main')
    await userEvent.click(dialog.getByRole('button', { name: 'Create connection' }))

    expect(await within(drawer).findByText(/AI connection “Azure” created/)).toBeInTheDocument()
    expect(api.bodies).toHaveLength(1)
    expect(api.bodies[0]).toMatchObject({
      key: 'azure', provider: 'azure-openai', authType: 'api-key', secret: 'key-not-real', models: [{ name: 'gpt-main', label: '', kind: 'standard' }], allWorkflows: null, workflowIds: null, allowAssistant: null,
    })
    expect(document.body.textContent).not.toContain('key-not-real')
  }, 20000)

  it('says what leaves the bank before a workflow is allowed, with the safe choice focused', async () => {
    const api = aiApi([connection()])
    const drawer = await openConfiguration('Connections', api.handler)
    await userEvent.click(await within(drawer).findByRole('button', { name: 'Configure Azure EU' }))
    const dialog = within(screen.getByRole('dialog', { name: 'Azure EU' }))
    expect(dialog.getByLabelText('Provider')).toBeDisabled()
    await userEvent.click(dialog.getByRole('switch', { name: 'Allow chosen workflows' }))
    const confirm = within(dialog.getByRole('group', { name: 'Confirm workflows' }))
    expect(confirm.getByText(/outside the bank. Names and account numbers are not masked/)).toBeInTheDocument()
    expect(confirm.getByRole('button', { name: 'Keep it off' })).toHaveFocus()
    await userEvent.click(confirm.getByRole('button', { name: 'Choose workflows' }))
    await userEvent.click(await dialog.findByRole('checkbox', { name: 'Letters' }))
    await userEvent.click(dialog.getByRole('button', { name: 'Save settings' }))
    await waitFor(() => expect(api.bodies).toHaveLength(1))
    expect(api.bodies[0]).toMatchObject({ allWorkflows: false, workflowIds: ['w-2'], allowMappings: false, allowAssistant: false, secret: null })
  }, 15000)

  it('tests the chosen model and shows the outcome', async () => {
    const api = aiApi([connection()], { status: 'Failed', code: 'ai.cloud_disabled', message: 'Sending to cloud AI providers is switched off on the Worker.' })
    const drawer = await openConfiguration('Connections', api.handler)
    await userEvent.click(await within(drawer).findByRole('button', { name: 'Configure Azure EU' }))
    const dialog = within(screen.getByRole('dialog', { name: 'Azure EU' }))
    await userEvent.selectOptions(dialog.getByLabelText('Model to test'), 'gpt-think')
    await userEvent.click(dialog.getByRole('button', { name: 'Test connection' }))
    expect(await dialog.findByText(/switched off on the Worker/, undefined, { timeout: 4000 })).toBeInTheDocument()
    expect(api.bodies[0]).toEqual({ model: 'gpt-think' })
  })
})
