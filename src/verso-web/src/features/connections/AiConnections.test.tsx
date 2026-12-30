import { fireEvent, screen, waitFor, within } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { describe, expect, it } from 'vitest'

import type { AiConnectionDto } from '@/lib/api/generated'
import { json, openConfiguration } from '@/test/configuration'

import { aiBody, blankAi, outsideEu, toAiForm, validateAi } from './AiFields'

const connection = (over: Partial<AiConnectionDto> = {}): AiConnectionDto => ({
  id: 'a-1', key: 'azure-eu', name: 'Azure EU', provider: 'azure-openai', address: 'bank-ai.openai.azure.com', authType: 'api-key', tenantId: '', clientId: '', hasSecret: true,
  models: [{ name: 'gpt-main', label: 'Main', kind: 'standard' }, { name: 'gpt-think', label: '', kind: 'reasoning' }], processingLocation: 'EU Data Zone', allWorkflows: false, workflows: [],
  allowMappings: false, allowAssistant: false, isActive: true, updatedAt: '2026-12-28T10:00:00Z', updatedBy: 'dev.admin', requestTemplate: '', answerPath: '', allowPrompts: false, allowPictures: false, allowChecks: false, allowTemplateText: false, ...over,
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
    expect(body).toMatchObject({ name: 'Azure', secret: null, allWorkflows: null, workflowIds: null, allowMappings: null, allowAssistant: null, allowPrompts: null, allowPictures: null, allowChecks: null, allowTemplateText: null, tenantId: null })
  })

  it('never says all workflows for a scope that was switched off', () => {
    expect(aiBody({ ...blankAi, scope: 'none', permissionsTouched: true }, 'n')).toMatchObject({ allWorkflows: false, workflowIds: [] })
    expect(aiBody({ ...blankAi, scope: 'chosen', workflowIds: ['w-1'], permissionsTouched: true }, 'n')).toMatchObject({ allWorkflows: false, workflowIds: ['w-1'] })
  })

  it('asks to confirm processing outside the EU, and sends each provider only what it needs', () => {
    const model = [{ name: 'm', label: '', kind: 'reasoning', largeForms: true }]
    const claude = { ...blankAi, key: 'claude', provider: 'anthropic' as const, address: 'us', authType: 'api-key' as const, secret: 's', models: model, scope: 'none' as const }
    expect(Object.keys(validateAi(claude, 'n', null))).toEqual(['outsideEu'])
    expect(validateAi({ ...claude, outsideEuConfirmed: true }, 'n', null)).toEqual({})
    expect(aiBody(claude, 'n')).toMatchObject({ provider: 'anthropic', address: 'us', tenantId: null, clientId: null, processingLocation: null, models: model })

    const aws = { ...claude, provider: 'aws-bedrock' as const, address: 'eu-central-1', authType: 'access-key' as const, clientId: 'AKIAIOSFODNN7EXAMPLE' }
    expect(validateAi(aws, 'n', null)).toEqual({})
    expect(outsideEu({ ...aws, models: [{ ...model[0]!, name: 'global.x' }] })).toBe(true)
    expect(outsideEu({ ...aws, address: 'eu-west-2' })).toBe(true) // London
    // An AWS secret key belongs to its access key id.
    const saved = connection({ provider: 'aws-bedrock', address: 'eu-central-1', authType: 'access-key', clientId: 'AKIAIOSFODNN7EXAMPLE' })
    expect(validateAi(toAiForm(saved), 'n', saved)).toEqual({})
    expect(Object.keys(validateAi({ ...toAiForm(saved), clientId: 'AKIAIOSFODNN7ANOTHER' }, 'n', saved))).toEqual(['secret'])

    const google = { ...claude, provider: 'google-gemini' as const, address: 'eu', authType: 'service-account' as const, tenantId: 'bank-ai-prod' }
    expect(validateAi(google, 'n', null)).toEqual({})
    expect(aiBody(google, 'n')).toMatchObject({ tenantId: 'bank-ai-prod', clientId: null, models: [{ name: 'm', label: '', kind: 'reasoning' }] })
    expect(aiBody(google, 'n').models[0]).not.toHaveProperty('largeForms')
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

  it('starts from the empty AI models group, lists the providers in two groups and names the chosen one', async () => {
    const api = aiApi([])
    const drawer = await openConfiguration('Connections', api.handler)
    await userEvent.click(await within(within(drawer).getByRole('region', { name: 'AI models' })).findByRole('button', { name: 'Add AI provider' }))
    const dialog = within(screen.getByRole('dialog', { name: 'New connection' }))
    expect(within(dialog.getByRole('group', { name: 'Cloud' })).getAllByRole('option').map((o) => o.textContent)).toEqual(
      ['Azure OpenAI', 'OpenAI (GPT)', 'Anthropic (Claude)', 'Google Gemini', 'AWS Bedrock'],
    )
    expect(within(dialog.getByRole('group', { name: 'Local & Self-Hosted AI' })).getAllByRole('option').map((o) => o.textContent)).toEqual(
      ['Ollama', 'vLLM', 'Custom OpenAI-compatible API', 'Custom REST AI endpoint'],
    )
    await userEvent.selectOptions(dialog.getByLabelText('Provider'), 'anthropic')
    expect(dialog.getByText('AiConnections:CloudProviders')).toBeInTheDocument()
    expect(dialog.getByLabelText('Model 1 kind')).toHaveValue('reasoning')
    expect(dialog.getByLabelText('Model 1 accepts large forms')).not.toBeChecked()
    await userEvent.click(dialog.getByRole('switch', { name: 'Allow Suggest mappings' }))
    expect(dialog.getByText(/will go to Anthropic \(Claude\)/)).toBeInTheDocument()
    await userEvent.type(dialog.getByLabelText('Name'), 'Claude')
    await userEvent.type(dialog.getByLabelText('API key'), 'key-not-real')
    await userEvent.type(dialog.getByLabelText('Connection key'), 'claude')
    await userEvent.type(dialog.getByLabelText('Model 1 name'), 'claude-sonnet-5-6')
    await userEvent.selectOptions(dialog.getByLabelText('Where data is processed'), 'us')
    await userEvent.click(dialog.getByRole('button', { name: 'Create connection' }))
    expect(dialog.getByText(/Confirm that the bank allows this/)).toBeInTheDocument()
    expect(api.bodies).toHaveLength(0)
    await userEvent.click(dialog.getByRole('checkbox', { name: /allows processing outside the EU/ }))
    await userEvent.click(dialog.getByRole('button', { name: 'Create connection' }))
    await waitFor(() => expect(api.bodies).toHaveLength(1))
    expect(api.bodies[0]).toMatchObject({ provider: 'anthropic', address: 'us', models: [{ name: 'claude-sonnet-5-6', label: '', kind: 'reasoning', largeForms: false }] })
  }, 20000)

  it('creates a custom REST endpoint with its own request, answer path and key header, as a server of the bank', async () => {
    const api = aiApi([])
    const drawer = await openConfiguration('Connections', api.handler)
    await userEvent.click(await within(drawer).findByRole('button', { name: 'Add AI provider' }))
    const dialog = within(screen.getByRole('dialog', { name: 'New connection' }))
    expect(dialog.queryByLabelText('Request (JSON)')).not.toBeInTheDocument()
    await userEvent.selectOptions(dialog.getByLabelText('Provider'), 'custom-rest')
    expect(dialog.queryByText('AiConnections:CloudProviders')).not.toBeInTheDocument()
    expect(dialog.getByRole('switch', { name: 'Allow the Assistant' })).toBeChecked()
    await userEvent.type(dialog.getByLabelText('Name'), 'Own API')
    await userEvent.type(dialog.getByLabelText('Endpoint address'), 'https://ai.bank.internal/ask')
    await userEvent.selectOptions(dialog.getByLabelText('Sign-in'), 'api-key')
    await userEvent.type(dialog.getByLabelText('API key'), 'key-not-real')
    await userEvent.type(dialog.getByLabelText('Header name'), 'X-API-Key')
    await userEvent.type(dialog.getByLabelText('Connection key'), 'own-api')
    await userEvent.type(dialog.getByLabelText('Model 1 name'), 'm')
    const example = (dialog.getByLabelText<HTMLTextAreaElement>('Request (JSON)')).value
    fireEvent.change(dialog.getByLabelText('Request (JSON)'), { target: { value: '{ "q": {{prompt}} }' } })
    await userEvent.click(dialog.getByRole('button', { name: 'Create connection' }))
    expect(dialog.getByText(/Write one JSON object/)).toBeInTheDocument()
    expect(api.bodies).toHaveLength(0)
    fireEvent.change(dialog.getByLabelText('Request (JSON)'), { target: { value: example } })
    await userEvent.click(dialog.getByRole('button', { name: 'Create connection' }))
    await waitFor(() => expect(api.bodies).toHaveLength(1))
    expect(api.bodies[0]).toMatchObject({ provider: 'custom-rest', address: 'https://ai.bank.internal/ask', clientId: 'X-API-Key', requestTemplate: example, answerPath: 'response', allWorkflows: null })
  }, 20000)

  it('sends the request and answer path only for a custom REST endpoint', () => {
    expect(aiBody({ ...blankAi, provider: 'ollama' }, 'n')).toMatchObject({ provider: 'ollama', clientId: null, requestTemplate: null, answerPath: null })
  })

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

  it('asks separately before prompts may send any field to a cloud provider', async () => {
    const api = aiApi([connection({ workflows: [{ id: 'w-1', key: 'k', name: 'Invoices' }] })])
    const drawer = await openConfiguration('Connections', api.handler)
    await userEvent.click(await within(drawer).findByRole('button', { name: 'Configure Azure EU' }))
    const dialog = within(screen.getByRole('dialog', { name: 'Azure EU' }))
    expect(dialog.getByRole('switch', { name: 'Allow Run AI prompt in those workflows' })).not.toBeChecked()
    await userEvent.click(dialog.getByRole('switch', { name: 'Allow Run AI prompt in those workflows' }))
    const confirm = within(dialog.getByRole('group', { name: 'Confirm Run AI prompt' }))
    expect(confirm.getByText(/any field of the run's data/)).toBeInTheDocument()
    await userEvent.click(confirm.getByRole('button', { name: 'Allow Run AI prompt' }))
    await userEvent.click(dialog.getByRole('button', { name: 'Save settings' }))
    await waitFor(() => expect(api.bodies).toHaveLength(1))
    expect(api.bodies[0]).toMatchObject({ workflowIds: ['w-1'], allowPrompts: true, allowMappings: false })
  }, 15000)

  it('asks separately before whole records may be checked by a cloud provider (ADR 0091)', async () => {
    const api = aiApi([connection({ workflows: [{ id: 'w-1', key: 'k', name: 'Invoices' }] })])
    const drawer = await openConfiguration('Connections', api.handler)
    await userEvent.click(await within(drawer).findByRole('button', { name: 'Configure Azure EU' }))
    const dialog = within(screen.getByRole('dialog', { name: 'Azure EU' }))
    await userEvent.click(dialog.getByRole('switch', { name: 'Allow Check data with AI in those workflows' }))
    const confirm = within(dialog.getByRole('group', { name: 'Confirm Check data with AI' }))
    expect(confirm.getByText(/often the whole record/)).toBeInTheDocument()
    await userEvent.click(confirm.getByRole('button', { name: 'Allow Check data with AI' }))
    await userEvent.click(dialog.getByRole('button', { name: 'Save settings' }))
    await waitFor(() => expect(api.bodies).toHaveLength(1))
    expect(api.bodies[0]).toMatchObject({ allowChecks: true, allowPrompts: false, allowPictures: false })
  }, 15000)

  it('asks separately before page pictures may go to a cloud provider, and marks the models that read them (ADR 0090)', async () => {
    const api = aiApi([connection({ workflows: [{ id: 'w-1', key: 'k', name: 'Invoices' }] })])
    const drawer = await openConfiguration('Connections', api.handler)
    await userEvent.click(await within(drawer).findByRole('button', { name: 'Configure Azure EU' }))
    const dialog = within(screen.getByRole('dialog', { name: 'Azure EU' }))
    await userEvent.click(dialog.getByRole('checkbox', { name: 'Model 2 reads pictures' }))
    await userEvent.click(dialog.getByRole('switch', { name: 'Allow page pictures in those workflows' }))
    const confirm = within(dialog.getByRole('group', { name: 'Confirm page pictures' }))
    expect(confirm.getByText(/every signature, photo and note/)).toBeInTheDocument()
    await userEvent.click(confirm.getByRole('button', { name: 'Allow page pictures' }))
    await userEvent.click(dialog.getByRole('button', { name: 'Save settings' }))
    await waitFor(() => expect(api.bodies).toHaveLength(1))
    expect(api.bodies[0]).toMatchObject({ allowPictures: true, allowPrompts: false, models: [{ name: 'gpt-main', pictures: false }, { name: 'gpt-think', pictures: true }] })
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
