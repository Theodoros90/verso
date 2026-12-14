/** E-signature connection endpoints (docs/api.md#e-signature-connections, ADR 0042). Administrators only. The private key is write-only: no response has it. */
import { request } from './client'
import type { SaveSignatureConnectionRequest, SignatureConnectionDto, SignatureConnectionOptionDto, SignatureConnectionTestDto } from './generated'

const base = '/api/v1/signature-connections'

export type SignatureConnectionInput = Partial<SaveSignatureConnectionRequest>

export const signatureConnectionsApi = {
  list: (includeInactive = true, signal?: AbortSignal) =>
    request<SignatureConnectionDto[]>(`${base}?includeInactive=${includeInactive}`, { signal }).then((r) => r.body),

  /** Key, name and sending switch of the active connections, for the Request e-signature step (workflow authors and administrators). */
  listOptions: (signal?: AbortSignal) => request<SignatureConnectionOptionDto[]>('/api/v1/signature-connection-options', { signal }).then((r) => r.body),

  create: (body: SignatureConnectionInput) => request<SignatureConnectionDto>(base, { method: 'POST', body }).then((r) => r.body),

  update: (id: string, body: SignatureConnectionInput) => request<SignatureConnectionDto>(`${base}/${id}`, { method: 'PUT', body }).then((r) => r.body),

  deactivate: (id: string) => request<SignatureConnectionDto>(`${base}/${id}/deactivate`, { method: 'POST' }).then((r) => r.body),

  activate: (id: string) => request<SignatureConnectionDto>(`${base}/${id}/activate`, { method: 'POST' }).then((r) => r.body),

  /** Queues "Test connection": the Worker signs in to DocuSign and reads the account (nothing is sent). */
  requestTest: (id: string) => request<SignatureConnectionTestDto>(`${base}/${id}/tests`, { method: 'POST' }).then((r) => r.body),

  getTest: (testId: string, signal?: AbortSignal) => request<SignatureConnectionTestDto>(`${base}/tests/${testId}`, { signal }).then((r) => r.body),
}
