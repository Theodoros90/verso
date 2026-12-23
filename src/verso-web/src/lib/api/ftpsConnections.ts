/** FTPS connection endpoints (docs/api.md#ftps-connections, ADR 0064). Administrators only. The password is write-only: no response has it. */
import { request } from './client'
import type { FtpsConnectionDto, FtpsConnectionOptionDto, FtpsConnectionTestDto, SaveFtpsConnectionRequest } from './generated'

const base = '/api/v1/ftps-connections'

export type FtpsConnectionInput = Partial<SaveFtpsConnectionRequest>

export const ftpsConnectionsApi = {
  list: (includeInactive = true, signal?: AbortSignal) =>
    request<FtpsConnectionDto[]>(`${base}?includeInactive=${includeInactive}`, { signal }).then((r) => r.body),

  /** Key, name and reading switch of the active connections, for the FTPS folder input (workflow authors and administrators). */
  listOptions: (signal?: AbortSignal) => request<FtpsConnectionOptionDto[]>('/api/v1/ftps-connection-options', { signal }).then((r) => r.body),

  create: (body: FtpsConnectionInput) => request<FtpsConnectionDto>(base, { method: 'POST', body }).then((r) => r.body),

  update: (id: string, body: FtpsConnectionInput) => request<FtpsConnectionDto>(`${base}/${id}`, { method: 'PUT', body }).then((r) => r.body),

  deactivate: (id: string) => request<FtpsConnectionDto>(`${base}/${id}/deactivate`, { method: 'POST' }).then((r) => r.body),

  activate: (id: string) => request<FtpsConnectionDto>(`${base}/${id}/activate`, { method: 'POST' }).then((r) => r.body),

  /** Queues "Test connection": the Worker connects over TLS, checks the certificate, signs in and counts the folder's entries (nothing is written). */
  requestTest: (id: string) => request<FtpsConnectionTestDto>(`${base}/${id}/tests`, { method: 'POST' }).then((r) => r.body),

  getTest: (testId: string, signal?: AbortSignal) => request<FtpsConnectionTestDto>(`${base}/tests/${testId}`, { signal }).then((r) => r.body),
}
