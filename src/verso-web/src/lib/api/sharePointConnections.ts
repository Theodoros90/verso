/** SharePoint connection endpoints (docs/api.md#sharepoint-connections, ADR 0097). Administrators only. The client secret is write-only: no response has it. */
import { request } from './client'
import type { SaveSharePointConnectionRequest, SharePointConnectionDto, SharePointConnectionOptionDto, SharePointConnectionTestDto } from './generated'

const base = '/api/v1/sharepoint-connections'

export type SharePointConnectionInput = Partial<SaveSharePointConnectionRequest>

export const sharePointConnectionsApi = {
  list: (includeInactive = true, signal?: AbortSignal) =>
    request<SharePointConnectionDto[]>(`${base}?includeInactive=${includeInactive}`, { signal }).then((r) => r.body),

  /** Key, name, reading switch and sites of the active connections, for the SharePoint folder input (workflow authors and administrators). */
  listOptions: (signal?: AbortSignal) => request<SharePointConnectionOptionDto[]>('/api/v1/sharepoint-connection-options', { signal }).then((r) => r.body),

  create: (body: SharePointConnectionInput) => request<SharePointConnectionDto>(base, { method: 'POST', body }).then((r) => r.body),

  update: (id: string, body: SharePointConnectionInput) => request<SharePointConnectionDto>(`${base}/${id}`, { method: 'PUT', body }).then((r) => r.body),

  deactivate: (id: string) => request<SharePointConnectionDto>(`${base}/${id}/deactivate`, { method: 'POST' }).then((r) => r.body),

  activate: (id: string) => request<SharePointConnectionDto>(`${base}/${id}/activate`, { method: 'POST' }).then((r) => r.body),

  /** Queues "Test connection": the Worker signs in and counts each site's libraries and lists (no file is read). */
  requestTest: (id: string) => request<SharePointConnectionTestDto>(`${base}/${id}/tests`, { method: 'POST' }).then((r) => r.body),

  getTest: (testId: string, signal?: AbortSignal) => request<SharePointConnectionTestDto>(`${base}/tests/${testId}`, { signal }).then((r) => r.body),
}
