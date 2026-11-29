/** Mailbox connection endpoints (docs/api.md#mailbox-connections, ADR 0024). Administrators only. The secret is write-only: no response has it. */
import { request } from './client'
import type { MailboxConnectionDto, MailboxConnectionOptionDto, MailboxConnectionTestDto, SaveMailboxConnectionRequest } from './generated'

const base = '/api/v1/mailbox-connections'

export type MailboxConnectionInput = Partial<SaveMailboxConnectionRequest>

export const mailboxConnectionsApi = {
  list: (includeInactive = true, signal?: AbortSignal) =>
    request<MailboxConnectionDto[]>(`${base}?includeInactive=${includeInactive}`, { signal }).then((r) => r.body),

  /** Key, name, type and reading switch of the active connections, for the Email inbox step (workflow authors and administrators). */
  listOptions: (signal?: AbortSignal) => request<MailboxConnectionOptionDto[]>('/api/v1/mailbox-connection-options', { signal }).then((r) => r.body),

  create: (body: MailboxConnectionInput) => request<MailboxConnectionDto>(base, { method: 'POST', body }).then((r) => r.body),

  update: (id: string, body: MailboxConnectionInput) => request<MailboxConnectionDto>(`${base}/${id}`, { method: 'PUT', body }).then((r) => r.body),

  deactivate: (id: string) => request<MailboxConnectionDto>(`${base}/${id}/deactivate`, { method: 'POST' }).then((r) => r.body),

  activate: (id: string) => request<MailboxConnectionDto>(`${base}/${id}/activate`, { method: 'POST' }).then((r) => r.body),

  /** Queues "Test connection": the Worker signs in and lists the folders (nothing else). */
  requestTest: (id: string) => request<MailboxConnectionTestDto>(`${base}/${id}/tests`, { method: 'POST' }).then((r) => r.body),

  getTest: (testId: string, signal?: AbortSignal) => request<MailboxConnectionTestDto>(`${base}/tests/${testId}`, { signal }).then((r) => r.body),
}
