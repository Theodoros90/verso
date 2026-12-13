/** SFTP connection endpoints (docs/api.md#sftp-connections, ADR 0040). Administrators only. The password, key and passphrase are write-only: no response has them. */
import { request } from './client'
import type { SaveSftpConnectionRequest, SftpConnectionDto, SftpConnectionOptionDto, SftpConnectionTestDto } from './generated'

const base = '/api/v1/sftp-connections'

export type SftpConnectionInput = Partial<SaveSftpConnectionRequest>

export const sftpConnectionsApi = {
  list: (includeInactive = true, signal?: AbortSignal) =>
    request<SftpConnectionDto[]>(`${base}?includeInactive=${includeInactive}`, { signal }).then((r) => r.body),

  /** Key, name and uploads switch of the active connections, for the Upload to SFTP step (workflow authors and administrators). */
  listOptions: (signal?: AbortSignal) => request<SftpConnectionOptionDto[]>('/api/v1/sftp-connection-options', { signal }).then((r) => r.body),

  create: (body: SftpConnectionInput) => request<SftpConnectionDto>(base, { method: 'POST', body }).then((r) => r.body),

  update: (id: string, body: SftpConnectionInput) => request<SftpConnectionDto>(`${base}/${id}`, { method: 'PUT', body }).then((r) => r.body),

  deactivate: (id: string) => request<SftpConnectionDto>(`${base}/${id}/deactivate`, { method: 'POST' }).then((r) => r.body),

  activate: (id: string) => request<SftpConnectionDto>(`${base}/${id}/activate`, { method: 'POST' }).then((r) => r.body),

  /** Queues "Test connection": the Worker connects, checks the host key, signs in and counts the root folder's entries (nothing is written). */
  requestTest: (id: string) => request<SftpConnectionTestDto>(`${base}/${id}/tests`, { method: 'POST' }).then((r) => r.body),

  getTest: (testId: string, signal?: AbortSignal) => request<SftpConnectionTestDto>(`${base}/tests/${testId}`, { signal }).then((r) => r.body),
}
