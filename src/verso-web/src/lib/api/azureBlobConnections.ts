/** Azure Blob connection endpoints (docs/api.md#azure-blob-connections, ADR 0098). Administrators only. The client secret is write-only: no response has it. */
import { request } from './client'
import type { SaveAzureBlobConnectionRequest, AzureBlobConnectionDto, AzureBlobConnectionOptionDto, AzureBlobConnectionTestDto } from './generated'

const base = '/api/v1/azure-blob-connections'

export type AzureBlobConnectionInput = Partial<SaveAzureBlobConnectionRequest>

export const azureBlobConnectionsApi = {
  list: (includeInactive = true, signal?: AbortSignal) =>
    request<AzureBlobConnectionDto[]>(`${base}?includeInactive=${includeInactive}`, { signal }).then((r) => r.body),

  /** Key, name, reading switch and containers of the active connections, for the Azure Blob input (workflow authors and administrators). */
  listOptions: (signal?: AbortSignal) => request<AzureBlobConnectionOptionDto[]>('/api/v1/azure-blob-connection-options', { signal }).then((r) => r.body),

  create: (body: AzureBlobConnectionInput) => request<AzureBlobConnectionDto>(base, { method: 'POST', body }).then((r) => r.body),

  update: (id: string, body: AzureBlobConnectionInput) => request<AzureBlobConnectionDto>(`${base}/${id}`, { method: 'PUT', body }).then((r) => r.body),

  deactivate: (id: string) => request<AzureBlobConnectionDto>(`${base}/${id}/deactivate`, { method: 'POST' }).then((r) => r.body),

  activate: (id: string) => request<AzureBlobConnectionDto>(`${base}/${id}/activate`, { method: 'POST' }).then((r) => r.body),

  /** Queues "Test connection": the Worker signs in and asks each container for a listing of one entry (no file is read). */
  requestTest: (id: string) => request<AzureBlobConnectionTestDto>(`${base}/${id}/tests`, { method: 'POST' }).then((r) => r.body),

  getTest: (testId: string, signal?: AbortSignal) => request<AzureBlobConnectionTestDto>(`${base}/tests/${testId}`, { signal }).then((r) => r.body),
}
