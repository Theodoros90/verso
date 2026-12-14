/** Assistant endpoints (docs/api.md#assistant, ADR 0045). Every Verso role; a person reads only their own messages, kept 24 hours. */
import { request } from './client'
import type { AskAssistantRequest, AssistantDto, AssistantMessageDto } from './generated'

const base = '/api/v1/assistant'

export const assistantApi = {
  /** Whether it is set up, what it can see for this person, and their latest conversation. */
  get: (signal?: AbortSignal) => request<AssistantDto>(base, { signal }).then((r) => r.body),

  /** Queues the Worker's model call; answers Queued. */
  ask: (body: AskAssistantRequest) => request<AssistantMessageDto>(`${base}/messages`, { method: 'POST', body }).then((r) => r.body),

  message: (id: string, signal?: AbortSignal) => request<AssistantMessageDto>(`${base}/messages/${id}`, { signal }).then((r) => r.body),
}
