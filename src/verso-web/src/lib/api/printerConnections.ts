/** FTPS connection endpoints (docs/api.md#printer-connections, ADR 0064). Administrators only. The password is write-only: no response has it. */
import { request } from './client'
import type { PrinterConnectionDto, PrinterConnectionOptionDto, PrinterConnectionTestDto, SavePrinterConnectionRequest } from './generated'

const base = '/api/v1/printer-connections'

export type PrinterConnectionInput = Partial<SavePrinterConnectionRequest>

export const printerConnectionsApi = {
  list: (includeInactive = true, signal?: AbortSignal) =>
    request<PrinterConnectionDto[]>(`${base}?includeInactive=${includeInactive}`, { signal }).then((r) => r.body),

  /** Key, name, printing switch and what each active printer offers, for the Print document step (workflow authors and administrators). */
  listOptions: (signal?: AbortSignal) => request<PrinterConnectionOptionDto[]>('/api/v1/printer-connection-options', { signal }).then((r) => r.body),

  create: (body: PrinterConnectionInput) => request<PrinterConnectionDto>(base, { method: 'POST', body }).then((r) => r.body),

  update: (id: string, body: PrinterConnectionInput) => request<PrinterConnectionDto>(`${base}/${id}`, { method: 'PUT', body }).then((r) => r.body),

  deactivate: (id: string) => request<PrinterConnectionDto>(`${base}/${id}/deactivate`, { method: 'POST' }).then((r) => r.body),

  activate: (id: string) => request<PrinterConnectionDto>(`${base}/${id}/activate`, { method: 'POST' }).then((r) => r.body),

  /** Queues "Test connection": the Worker connects over TLS, checks the certificate and asks the printer what it offers (nothing is printed). */
  requestTest: (id: string) => request<PrinterConnectionTestDto>(`${base}/${id}/tests`, { method: 'POST' }).then((r) => r.body),

  getTest: (testId: string, signal?: AbortSignal) => request<PrinterConnectionTestDto>(`${base}/tests/${testId}`, { signal }).then((r) => r.body),
}
