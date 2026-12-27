/** Excel template endpoints (docs/api.md#excel-templates, ADR 0078). Everyone reads the list; only administrators change or download them. */
import { downloadFile, request } from './client'
import type { CreateExcelTemplateRequest, ExcelTemplateDto, ExcelTemplateRepublishDto, UpdateExcelTemplateRequest } from './generated'

const base = '/api/v1/excel-templates'

export const excelTemplatesApi = {
  list: (signal?: AbortSignal) => request<ExcelTemplateDto[]>(base, { signal }).then((r) => r.body),

  /** `file` is the workbook in base64. */
  create: (body: CreateExcelTemplateRequest) => request<ExcelTemplateDto>(base, { method: 'POST', body }).then((r) => r.body),

  /** A null `file` keeps the current one. `revision` is the one being changed: a save over someone else's answers 409 `excel_template.changed`. */
  update: (key: string, body: UpdateExcelTemplateRequest) => request<ExcelTemplateDto>(`${base}/${key}`, { method: 'PUT', body }).then((r) => r.body),

  download: (template: ExcelTemplateDto) => downloadFile(`${base}/${template.key}/file`, `${template.key}-${template.revision}.xlsx`),

  deactivate: (key: string) => request<ExcelTemplateDto>(`${base}/${key}/deactivate`, { method: 'POST' }).then((r) => r.body),

  activate: (key: string) => request<ExcelTemplateDto>(`${base}/${key}/activate`, { method: 'POST' }).then((r) => r.body),

  /** Publishes again the workflows whose latest version still has an older file. */
  republish: (key: string) => request<ExcelTemplateRepublishDto>(`${base}/${key}/republish`, { method: 'POST' }).then((r) => r.body),
}
