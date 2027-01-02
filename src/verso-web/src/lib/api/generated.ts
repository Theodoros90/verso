// GENERATED from docs/openapi/v1.json by scripts/generate-api-types.mjs. Do not edit; run `npm run gen:api`.
/* eslint-disable */

export interface AiConnectionDto {
  id: string
  key: string
  name: string
  provider: string
  address: string
  authType: string
  tenantId: string
  clientId: string
  hasSecret: boolean
  models: AiModelDto[]
  processingLocation: string
  allWorkflows: boolean
  workflows: AiConnectionWorkflowDto[]
  allowMappings: boolean
  allowAssistant: boolean
  isActive: boolean
  updatedAt: string
  updatedBy: string
  requestTemplate: string
  answerPath: string
  allowPrompts: boolean
  allowPictures: boolean
  allowChecks: boolean
  allowTemplateText: boolean
}

export interface AiConnectionOptionDto {
  key: string
  name: string
  provider: string
  models: AiModelDto[]
  allWorkflows: boolean
  workflowIds: string[]
  allowsMappings: boolean
  allowsPrompts: boolean
  allowsPictures: boolean
  allowsChecks: boolean
}

export interface AiConnectionTestDto {
  id: string
  connectionKey: string
  model: string
  status: string
  code: string | null
  message: string | null
  elapsedMs: number | null
  requestedAt: string
  completedAt: string | null
}

export interface AiConnectionWorkflowDto {
  id: string
  key: string
  name: string
}

export interface AiModelDto {
  name: string
  label: string
  kind: string
  largeForms?: boolean
  pictures?: boolean
}

export interface ApiConnectionDto {
  id: string
  key: string
  name: string
  baseUrl: string
  testPath: string
  authType: string
  authName: string
  tokenUrl: string
  scope: string
  timeoutSeconds: number
  isActive: boolean
  hasSecret: boolean
  updatedAt: string
  updatedBy: string
  allowSending: boolean
  allowModifying: boolean
  certificateId: string
  allowReading: boolean
}

export interface ApiConnectionOptionDto {
  key: string
  name: string
  host: string
  allowsSending: boolean
  allowsModifying: boolean
  allowsReading: boolean
}

export interface ApiConnectionTestDto {
  id: string
  connectionKey: string
  status: string
  code: string | null
  message: string | null
  httpStatus: number | null
  elapsedMs: number | null
  contentType: string | null
  responseBytes: number | null
  requestedAt: string
  completedAt: string | null
}

export interface ArchiveDto {
  archivedAt: string
  folderPath: string
  retention: string
  retentionUntil: string | null
  metadata: Record<string, string>
}

export interface ArchivedDocumentDto {
  id: string
  executionId: string
  nodeId: string
  templateVersionId: string | null
  fileName: string
  contentType: string
  sizeBytes: number
  sha256: string
  status: string
  createdAt: string
  archivedAt: string
  folderPath: string
  retention: string
  retentionUntil: string | null
  metadata: Record<string, string>
  categoryId: string | null
  categoryName: string | null
  supersededAt?: string | null
  supersededByDocumentId?: string | null
}

export interface AskAssistantRequest {
  conversationId: string | null
  question: string | null
}

export interface AssistantActionDto {
  kind: string
  id: string
  label: string
}

export interface AssistantDto {
  enabled: boolean
  model: string | null
  provider: string | null
  seen: AssistantSeenDto
  conversation: AssistantMessageDto[]
}

export interface AssistantMessageDto {
  id: string
  conversationId: string
  question: string
  status: string
  answer: string | null
  actions: AssistantActionDto[]
  dropped: number | null
  code: string | null
  message: string | null
  durationMs: number | null
  askedAt: string
  completedAt: string | null
}

export interface AssistantSeenDto {
  templates: number
  workflows: number
  runs24h: number
  problems24h: number
  archived30d: number
  runData: boolean
}

export interface AuditEntryDto {
  id: string
  sequence: number
  occurredAt: string
  actorId: string
  actorName: string
  action: string
  entityType: string
  entityId: string
  details: null | JsonElement
  traceId: string | null
}

export interface AuthConfigDto {
  mode: string
  entra: null | EntraConfigDto
  devUsers: DevUserDto[] | null
}

export interface AzureBlobConnectionDto {
  id: string
  key: string
  name: string
  tenantId: string
  clientId: string
  account: string
  containers: string[]
  timeoutSeconds: number
  isActive: boolean
  hasClientSecret: boolean
  allowReading: boolean
  updatedAt: string
  updatedBy: string
}

export interface AzureBlobConnectionOptionDto {
  key: string
  name: string
  allowsReading: boolean
  containers: string[]
}

export interface AzureBlobConnectionTestDto {
  id: string
  connectionKey: string
  status: string
  code: string | null
  message: string | null
  containers: AzureBlobContainerResultDto[]
  requestedAt: string
  completedAt: string | null
}

export interface AzureBlobContainerResultDto {
  container: string
  ok: boolean
  code: string | null
  message: string | null
}

export interface ConfigurationExportRequest {
  templateIds: string[] | null
  workflowIds: string[] | null
  environment: string | null
}

export interface ConfigurationImportRequest {
  package: null | ConfigurationPackage
  includeWorkflows?: boolean
}

export interface ConfigurationImportResult {
  dryRun: boolean
  items: ImportItemResult[]
  warnings: string[]
}

export interface ConfigurationPackage {
  product: string | null
  schemaVersion: number
  environment: string | null
  exportedAt: string | null
  templates: PackageTemplate[] | null
  workflows: PackageWorkflow[] | null
}

export interface CreateCategoryRequest {
  name: string | null
}

export interface CreateExcelTemplateRequest {
  key: string | null
  name: string | null
  file: string | null
}

export interface CreateSharedImageRequest {
  key: string | null
  name: string | null
  dataUri: string | null
}

export interface CreateTemplateRequest {
  key: string | null
  name: string | null
  description: string | null
  documentType: string | null
  categoryId?: string | null
  kind?: string | null
}

export interface CreateWorkflowRequest {
  key: string | null
  name: string | null
  description: string | null
}

export interface DatabaseCommandDto {
  key: string
  name: string
  description: string
  connection: string
  kind: string
  text: string
  parameters: string[]
  maxRows: number
  timeoutSeconds: number
  isActive: boolean
  revision: number
  updatedAt: string
  updatedBy: string
  workflows: number
  outdated: number
}

export interface DatabaseCommandRepublishDto {
  revision: number
  workflows: RepublishedWorkflowDto[]
  skipped: SkippedWorkflowDto[]
}

export interface DatabaseConnectionDto {
  id: string
  key: string
  provider: string
  name: string
  server: string
  port: number
  database: string
  userName: string
  encrypt: boolean
  trustServerCertificate: boolean
  timeoutSeconds: number
  isActive: boolean
  hasPassword: boolean
  updatedAt: string
  updatedBy: string
  allowWrites: boolean
  allowProcedures: boolean
}

export interface DatabaseConnectionOptionDto {
  key: string
  name: string
  provider: string
  allowsWrites: boolean
  allowsProcedures: boolean
}

export interface DatabaseConnectionTestDto {
  id: string
  connectionKey: string
  status: string
  code: string | null
  message: string | null
  serverVersion: string | null
  requestedAt: string
  completedAt: string | null
}

export interface DecideApprovalRequest {
  decision: string | null
  comment: string | null
  iteration: number | null
}

export interface DecideReviewRequest {
  decision: string | null
  values: null | JsonElement
  comment: string | null
  iteration: number | null
}

export interface DevUserDto {
  id: string
  name: string
  roles: string[]
  token: string
}

export interface DocumentCategoryDto {
  id: string
  name: string
  isActive: boolean
  templateCount: number
}

export interface DuplicateWorkflowRequest {
  key: string | null
  name: string | null
}

export interface EmailRelayDto {
  id: string
  key: string
  name: string
  host: string
  port: number
  enableSsl: boolean
  userName: string
  fromAddress: string
  fromName: string
  timeoutSeconds: number
  allowedRecipientDomains: string[]
  isActive: boolean
  hasPassword: boolean
  updatedAt: string
  updatedBy: string
}

export interface EmailRelayOptionDto {
  key: string
  name: string
  isActive: boolean
}

export interface EmailRelayTestDto {
  id: string
  relayKey: string
  status: string
  code: string | null
  message: string | null
  requestedAt: string
  completedAt: string | null
}

export interface EmailRelayTestRequest {
  toAddress: string | null
}

export interface EntraConfigDto {
  authority: string
  clientId: string
  scope: string
}

export interface EventReceivedDto {
  matched: number
}

export interface ExcelTemplateDto {
  key: string
  name: string
  isActive: boolean
  revision: number
  sizeBytes: number
  sheets: ExcelTemplateSheet[]
  updatedAt: string
  updatedBy: string
  workflows: number
  outdated: number
}

export interface ExcelTemplateRepublishDto {
  revision: number
  workflows: RepublishedWorkflowDto[]
}

export interface ExcelTemplateSheet {
  name: string
  hidden: boolean
  hasNotes: boolean
  list: string | null
  placeholders: string[]
}

export interface ExecutionDocumentDto {
  id: string
  nodeId: string
  templateVersionId: string | null
  fileName: string
  contentType: string
  sizeBytes: number
  sha256: string
  status: string
  createdAt: string
  archive: null | ArchiveDto
  iteration: number
}

export interface ExecutionDto {
  id: string
  status: string
  workflow: ExecutionWorkflowDto
  templateVersions: Record<string, string>
  idempotencyKey: string
  correlationId: string
  inputHash: string
  submittedAt: string
  submittedBy: string
  startedAt: string | null
  completedAt: string | null
  attempt: number
  failureCode: string | null
  failureMessage: string | null
  steps: ExecutionStepDto[]
  documents: ExecutionDocumentDto[]
  isTest?: boolean
}

export interface ExecutionEventDto {
  id: number
  executionId: string
  nodeId: string | null
  type: string
  occurredAt: string
  data: null | JsonElement
}

export interface ExecutionInputDto {
  executionId: string
  inputHash: string
  data: JsonElement
}

export interface ExecutionStepDto {
  nodeId: string
  type: string
  title: string
  sequence: number
  status: string
  outputPort: string | null
  attempt: number
  startedAt: string | null
  completedAt: string | null
  durationMs: number | null
  error: string | null
  result: null | JsonElement
  iteration: number
}

export interface ExecutionSummaryDto {
  id: string
  status: string
  workflowKey: string
  workflowVersion: number
  correlationId: string
  submittedAt: string
  completedAt: string | null
  attempt: number
  failureCode: string | null
  failureMessage: string | null
  isTest?: boolean
}

export interface ExecutionWorkflowDto {
  id: string
  key: string
  version: number
  versionId: string
}

export interface FolderAccessResultDto {
  role: string
  location: string
  subfolder: string
  ok: boolean
  checks: FolderCheckDto[]
}

export interface FolderAccessTargetDto {
  role: string
  location: string
  subfolder: string
}

export interface FolderAccessTargetRequest {
  role: string | null
  location: string | null
  subfolder: string | null
  path?: string | null
}

export interface FolderAccessTestDto {
  id: string
  status: string
  targets: FolderAccessTargetDto[]
  results: FolderAccessResultDto[]
  identity: string | null
  machine: string | null
  error: string | null
  requestedAt: string
  completedAt: string | null
}

export interface FolderAccessTestRequest {
  targets: FolderAccessTargetRequest[] | null
}

export interface FolderCheckDto {
  name: string
  ok: boolean
  message: string
}

export interface FolderFileDto {
  id: string
  fileName: string
  relativePath: string
  sizeBytes: number
  status: string
  outcome: string | null
  errorCode: string | null
  errorMessage: string | null
  executionId: string | null
  deliveredName: string | null
  deliveryError: string | null
  claimedAt: string
  completedAt: string | null
}

export interface FolderInputStatusDto {
  watch: null | FolderWatchDto
  files: FolderFileDto[]
}

export interface FolderLocationDto {
  key: string
  name: string
  input: boolean
  output: boolean
  enabled: boolean
  problem: string | null
  updatedAt: string
}

export interface FolderWatchDto {
  nodeId: string
  lastScanAt: string | null
  lastStatus: string | null
  lastError: string | null
  lastFilesFound: number
}

export interface FormFileDto {
  id: string
  fileName: string
  contentType: string
  size: number
  sha256: string
}

export interface FormRunDto {
  name: string
  fields: FormRunFieldDto[]
  start: string
}

export interface FormRunFieldDto {
  label: string
  path: string
  type: string
  required: boolean
  options: string[]
  section: string
  min: number
  max: number
  showField: string
  showOp: string
  showValue: string
  accept: string[]
  maxBytes: number
}

export interface FormatSetDto {
  key: string
  name: string
  isDefault: boolean
  isActive: boolean
  datePattern: string
  timePattern: string
  dateTimePattern: string
  decimalSeparator: string
  thousandsSeparator: string
  currencySymbol: string
  currencyPosition: string
  currencySpaced: boolean
  updatedAt: string
  updatedBy: string
}

export interface FormatSettingsDto {
  datePattern: string
  timePattern: string
  dateTimePattern: string
  decimalSeparator: string
  thousandsSeparator: string
  currencySymbol: string
  currencyPosition: string
  currencySpaced: boolean
  updatedAt: string | null
}

export interface FtpsConnectionDto {
  id: string
  key: string
  name: string
  host: string
  port: number
  userName: string
  encryption: string
  certificateThumbprint: string
  timeoutSeconds: number
  isActive: boolean
  hasPassword: boolean
  allowReading: boolean
  allowUploads: boolean
  updatedAt: string
  updatedBy: string
}

export interface FtpsConnectionOptionDto {
  key: string
  name: string
  allowsReading: boolean
  allowsUploads: boolean
}

export interface FtpsConnectionTestDto {
  id: string
  connectionKey: string
  status: string
  code: string | null
  message: string | null
  presentedThumbprint: string | null
  certificateTrusted: boolean | null
  entryCount: number | null
  requestedAt: string
  completedAt: string | null
}

export interface HealthCheckEntry {
  name: string
  status: string
  description: string | null
  durationMs: number
  data: Record<string, unknown> | null
}

export interface HealthResponse {
  status: string
  totalDurationMs: number
  checks: HealthCheckEntry[]
}

export interface HtmlPreviewDto {
  html: string
  issues: RenderIssueDto[]
}

export interface HttpValidationProblemDetails {
  type?: string | null
  title?: string | null
  status?: number | null
  detail?: string | null
  instance?: string | null
  errors?: Record<string, string[]>
}

export interface ImportItemResult {
  kind: string
  key: string
  name: string
  outcome: string
  message: string | null
}

export type JsonElement = unknown

export interface MailboxConnectionDto {
  id: string
  key: string
  provider: string
  name: string
  address: string
  server: string
  port: number
  security: string
  userName: string
  tenantId: string
  clientId: string
  timeoutSeconds: number
  isActive: boolean
  hasSecret: boolean
  allowReading: boolean
  updatedAt: string
  updatedBy: string
}

export interface MailboxConnectionOptionDto {
  key: string
  name: string
  provider: string
  allowsReading: boolean
}

export interface MailboxConnectionTestDto {
  id: string
  connectionKey: string
  status: string
  code: string | null
  message: string | null
  folderCount: number | null
  requestedAt: string
  completedAt: string | null
}

export interface ManualRunDto {
  ask: string | null
  field: string
  start: string
  title: string
}

export interface MappingSuggestionDto {
  id: string
  connection: string
  model: string
  status: string
  code: string | null
  message: string | null
  suggestions: MappingSuggestionRowDto[]
  dropped: number | null
  durationMs: number | null
  requestedAt: string
  completedAt: string | null
}

export interface MappingSuggestionRowDto {
  from: string
  to: string
  transform: string
}

export interface MappingTargetNamesDto {
  names: string[]
}

export interface MarginsDto {
  top: number
  right: number
  bottom: number
  left: number
}

export interface MeDto {
  id: string
  name: string
  roles: string[]
  permissions: PermissionsDto
}

export interface NodeTypeDto {
  type: string
  label: string
  category: string
  description: string
  inputs: PortDto[]
  outputs: PortDto[]
  configSchema: JsonElement
  defaults: JsonElement
}

export interface PackageTemplate {
  key: string | null
  name: string | null
  description: string | null
  documentType: string | null
  published: boolean
  pageSettings: null | PageSettingsDto
  layout: null | JsonElement
  dataSchema: null | JsonElement
  sampleData: null | JsonElement
  kind?: string | null
}

export interface PackageWorkflow {
  key: string | null
  name: string | null
  description: string | null
  definition: null | JsonElement
}

export interface PageResultOfArchivedDocumentDto {
  items: ArchivedDocumentDto[]
  page: number
  pageSize: number
  total: number
}

export interface PageResultOfAuditEntryDto {
  items: AuditEntryDto[]
  page: number
  pageSize: number
  total: number
}

export interface PageResultOfExecutionSummaryDto {
  items: ExecutionSummaryDto[]
  page: number
  pageSize: number
  total: number
}

export interface PageResultOfTemplateSummaryDto {
  items: TemplateSummaryDto[]
  page: number
  pageSize: number
  total: number
}

export interface PageResultOfWebhookDeliveryDto {
  items: WebhookDeliveryDto[]
  page: number
  pageSize: number
  total: number
}

export interface PageResultOfWorkflowSummaryDto {
  items: WorkflowSummaryDto[]
  page: number
  pageSize: number
  total: number
}

export interface PageSettingsDto {
  size: string | null
  orientation: string | null
  marginsMm: null | MarginsDto
}

export interface PdfPreviewDto {
  previewId: string
  templateId: string
  status: string
  issues: RenderIssueDto[]
  error: string | null
  sizeBytes: number | null
  createdAt: string
  completedAt: string | null
}

export interface PermissionsDto {
  read: boolean
  templateAuthoring: boolean
  workflowAuthoring: boolean
  operate: boolean
  readPayload: boolean
  readAudit: boolean
  administer: boolean
}

export interface PortDto {
  id: string
  label: string
  required: boolean
}

export interface PreviewRequest {
  data: null | JsonElement
}

export interface PrinterCapabilitiesDto {
  acceptsPdf: boolean
  acceptingJobs: boolean
  papers: string[]
  trays: string[]
  sides: string[]
  colors: string[]
  maxCopies: number
}

export interface PrinterConnectionDto {
  id: string
  key: string
  name: string
  host: string
  port: number
  path: string
  certificateThumbprint: string
  authType: string
  userName: string
  timeoutSeconds: number
  isActive: boolean
  hasPassword: boolean
  allowPrinting: boolean
  capabilities: null | PrinterCapabilitiesDto
  updatedAt: string
  updatedBy: string
}

export interface PrinterConnectionOptionDto {
  key: string
  name: string
  allowsPrinting: boolean
  capabilities: null | PrinterCapabilitiesDto
}

export interface PrinterConnectionTestDto {
  id: string
  connectionKey: string
  status: string
  code: string | null
  message: string | null
  presentedThumbprint: string | null
  certificateTrusted: boolean | null
  capabilities: null | PrinterCapabilitiesDto
  requestedAt: string
  completedAt: string | null
}

export interface ProblemDetails {
  type?: string | null
  title?: string | null
  status?: number | null
  detail?: string | null
  instance?: string | null
}

export interface PublicFormAnswersRequest {
  answers: JsonElement
  challenge: string | null
  nonce: string | null
  website: string | null
}

export interface PublicFormDto {
  name: string
  fields: FormRunFieldDto[]
  expiresAt: string
  challenge: string
  bits: number
}

export interface PublicFormReceivedDto {
  received: boolean
}

export interface ReceiveEventRequest {
  event: string | null
  key: null | JsonElement
  data: null | JsonElement
}

export interface RenameCategoryRequest {
  name: string | null
}

export interface RenderIssueDto {
  severity: string
  code: string
  message: string
  elementId: string
  path: string | null
}

export interface RepublishedTemplateDto {
  templateId: string
  key: string
  name: string
  versionNumber: number
}

export interface RepublishedWorkflowDto {
  workflowId: string
  key: string
  name: string
  versionNumber: number
}

export interface RequestAiConnectionTestRequest {
  model: string | null
}

export interface RequestMappingSuggestionsRequest {
  connection: string | null
  model: string | null
  sourceFields: string[] | null
  targetFields: string[] | null
  target?: string | null
}

export interface RequestSmsConnectionTest {
  recipient: string | null
}

export interface RequestTemplateTextRequest {
  templateId: string
  connection: string | null
  model: string | null
  language: string | null
  tone: string | null
  length: string | null
  description: string | null
  fields: TemplateTextFieldDto[] | null
}

export interface S3BucketResultDto {
  bucket: string
  ok: boolean
  code: string | null
  message: string | null
}

export interface S3ConnectionDto {
  id: string
  key: string
  name: string
  accessKeyId: string
  region: string
  buckets: string[]
  timeoutSeconds: number
  isActive: boolean
  hasSecretAccessKey: boolean
  allowReading: boolean
  updatedAt: string
  updatedBy: string
}

export interface S3ConnectionOptionDto {
  key: string
  name: string
  allowsReading: boolean
  buckets: string[]
}

export interface S3ConnectionTestDto {
  id: string
  connectionKey: string
  status: string
  code: string | null
  message: string | null
  buckets: S3BucketResultDto[]
  requestedAt: string
  completedAt: string | null
}

export interface SaveAiConnectionRequest {
  key: string | null
  name: string | null
  provider: string | null
  address: string | null
  authType: string | null
  tenantId: string | null
  clientId: string | null
  secret: string | null
  clearSecret: boolean | null
  models: AiModelDto[] | null
  processingLocation: string | null
  allWorkflows: boolean | null
  workflowIds: string[] | null
  allowMappings: boolean | null
  allowAssistant: boolean | null
  requestTemplate?: string | null
  answerPath?: string | null
  allowPrompts?: boolean | null
  allowPictures?: boolean | null
  allowChecks?: boolean | null
  allowTemplateText?: boolean | null
}

export interface SaveApiConnectionRequest {
  key: string | null
  name: string | null
  baseUrl: string | null
  testPath: string | null
  authType: string | null
  authName: string | null
  tokenUrl: string | null
  scope: string | null
  timeoutSeconds: number | null
  secret: string | null
  clearSecret: boolean | null
  allowSending?: boolean | null
  allowModifying?: boolean | null
  certificateId?: string | null
  allowReading?: boolean | null
}

export interface SaveAzureBlobConnectionRequest {
  key: string | null
  name: string | null
  tenantId: string | null
  clientId: string | null
  account: string | null
  containers: string[] | null
  timeoutSeconds: number | null
  clientSecret: string | null
  clearClientSecret: boolean | null
  allowReading: boolean | null
}

export interface SaveDatabaseCommandRequest {
  key: string | null
  name: string | null
  description: string | null
  connection: string | null
  kind: string | null
  text: string | null
  parameters: string[] | null
  maxRows: number | null
  timeoutSeconds: number | null
  revision: number | null
}

export interface SaveDatabaseConnectionRequest {
  key: string | null
  provider: string | null
  name: string | null
  server: string | null
  port: number | null
  database: string | null
  userName: string | null
  encrypt: boolean | null
  trustServerCertificate: boolean | null
  timeoutSeconds: number | null
  password: string | null
  clearPassword: boolean | null
  allowWrites: boolean | null
  allowProcedures?: boolean | null
}

export interface SaveDraftRequest {
  pageSettings: null | PageSettingsDto
  layout: null | JsonElement
  dataSchema: null | JsonElement
  sampleData: null | JsonElement
}

export interface SaveEmailRelayRequest {
  key: string | null
  name: string | null
  host: string | null
  port: number | null
  enableSsl: boolean | null
  userName: string | null
  fromAddress: string | null
  fromName: string | null
  timeoutSeconds: number | null
  allowedRecipientDomains: string[] | null
  password: string | null
  clearPassword: boolean | null
}

export interface SaveFormatSetRequest {
  key: string | null
  name: string | null
  datePattern: string | null
  timePattern: string | null
  dateTimePattern: string | null
  decimalSeparator: string | null
  thousandsSeparator: string | null
  currencySymbol: string | null
  currencyPosition: string | null
  currencySpaced: boolean | null
}

export interface SaveFtpsConnectionRequest {
  key: string | null
  name: string | null
  host: string | null
  port: number | null
  userName: string | null
  encryption: string | null
  certificateThumbprint: string | null
  timeoutSeconds: number | null
  password: string | null
  clearPassword: boolean | null
  allowReading: boolean | null
  allowUploads?: boolean | null
}

export interface SaveMailboxConnectionRequest {
  key: string | null
  provider: string | null
  name: string | null
  address: string | null
  server: string | null
  port: number | null
  security: string | null
  userName: string | null
  tenantId: string | null
  clientId: string | null
  timeoutSeconds: number | null
  secret: string | null
  clearSecret: boolean | null
  allowReading: boolean | null
}

export interface SavePrinterConnectionRequest {
  key: string | null
  name: string | null
  host: string | null
  port: number | null
  path: string | null
  certificateThumbprint: string | null
  authType: string | null
  userName: string | null
  timeoutSeconds: number | null
  password: string | null
  clearPassword: boolean | null
  allowPrinting: boolean | null
}

export interface SaveS3ConnectionRequest {
  key: string | null
  name: string | null
  accessKeyId: string | null
  region: string | null
  buckets: string[] | null
  timeoutSeconds: number | null
  secretAccessKey: string | null
  clearSecretAccessKey: boolean | null
  allowReading: boolean | null
}

export interface SaveSftpConnectionRequest {
  key: string | null
  name: string | null
  host: string | null
  port: number | null
  userName: string | null
  authMethod: string | null
  hostKeyFingerprint: string | null
  timeoutSeconds: number | null
  secret: string | null
  clearSecret: boolean | null
  passphrase: string | null
  clearPassphrase: boolean | null
  allowUploads: boolean | null
  allowReading?: boolean | null
}

export interface SaveSharePointConnectionRequest {
  key: string | null
  name: string | null
  tenantId: string | null
  clientId: string | null
  sites: string[] | null
  timeoutSeconds: number | null
  clientSecret: string | null
  clearClientSecret: boolean | null
  allowReading: boolean | null
}

export interface SaveSignatureConnectionRequest {
  key: string | null
  name: string | null
  environment: string | null
  integrationKey: string | null
  userId: string | null
  accountId: string | null
  timeoutSeconds: number | null
  privateKey: string | null
  clearPrivateKey: boolean | null
  allowSending: boolean | null
}

export interface SaveSmsConnectionRequest {
  key: string | null
  name: string | null
  provider: string | null
  baseUrl: string | null
  sender: string | null
  messageType: string | null
  unicodeEnabled: boolean | null
  organisationPrefix: string | null
  timeoutSeconds: number | null
  description: string | null
  secret: string | null
  allowSending?: boolean | null
  allowedCountryPrefixes?: string | null
}

export interface SaveWebhookRequest {
  key: string | null
  name: string | null
  connection: string | null
  path: string | null
  events: string[] | null
  workflowIds: string[] | null
}

export interface SaveWorkflowDraftRequest {
  definition: null | JsonElement
}

export interface ScriptFileDto {
  name: string
  script: string
}

export interface ScriptLibraryDto {
  files: ScriptFileDto[]
  revision: number
  updatedAt: string | null
  updatedBy: string | null
  workflows: number
  outdated: number
}

export interface ScriptLibraryRepublishDto {
  revision: number
  workflows: RepublishedWorkflowDto[]
}

export interface SetFormatRequest {
  formatKey: string | null
}

export interface SetTemplateCategoryRequest {
  categoryId: string | null
}

export interface SftpConnectionDto {
  id: string
  key: string
  name: string
  host: string
  port: number
  userName: string
  authMethod: string
  hostKeyFingerprint: string
  timeoutSeconds: number
  isActive: boolean
  hasSecret: boolean
  hasPassphrase: boolean
  allowUploads: boolean
  allowReading: boolean
  updatedAt: string
  updatedBy: string
}

export interface SftpConnectionOptionDto {
  key: string
  name: string
  allowsUploads: boolean
  allowsReading: boolean
}

export interface SftpConnectionTestDto {
  id: string
  connectionKey: string
  status: string
  code: string | null
  message: string | null
  presentedFingerprint: string | null
  entryCount: number | null
  requestedAt: string
  completedAt: string | null
}

export interface SharePointConnectionDto {
  id: string
  key: string
  name: string
  tenantId: string
  clientId: string
  sites: string[]
  timeoutSeconds: number
  isActive: boolean
  hasClientSecret: boolean
  allowReading: boolean
  updatedAt: string
  updatedBy: string
}

export interface SharePointConnectionOptionDto {
  key: string
  name: string
  allowsReading: boolean
  sites: string[]
}

export interface SharePointConnectionTestDto {
  id: string
  connectionKey: string
  status: string
  code: string | null
  message: string | null
  sites: SharePointSiteResultDto[]
  requestedAt: string
  completedAt: string | null
}

export interface SharePointSiteResultDto {
  site: string
  ok: boolean
  code: string | null
  message: string | null
  name: string | null
  libraries: number | null
  lists: number | null
}

export interface SharedImageDto {
  key: string
  name: string
  revision: number
  revisionId: string
  contentType: string
  sizeBytes: number
  dataUri: string
  updatedAt: string
  updatedBy: string
}

export interface SharedImageRepublishDto {
  key: string
  revision: number
  templates: RepublishedTemplateDto[]
}

export interface SharedImageSummaryDto {
  key: string
  name: string
  revision: number
  revisionId: string
  contentType: string
  sizeBytes: number
  updatedAt: string
  updatedBy: string
  templates: number
  outdated: number
}

export interface SignatureConnectionDto {
  id: string
  key: string
  name: string
  environment: string
  integrationKey: string
  userId: string
  accountId: string
  timeoutSeconds: number
  isActive: boolean
  hasPrivateKey: boolean
  allowSending: boolean
  updatedAt: string
  updatedBy: string
}

export interface SignatureConnectionOptionDto {
  key: string
  name: string
  allowsSending: boolean
}

export interface SignatureConnectionTestDto {
  id: string
  connectionKey: string
  status: string
  code: string | null
  message: string | null
  accountName: string | null
  requestedAt: string
  completedAt: string | null
}

export interface SkippedWorkflowDto {
  workflowId: string
  key: string
  name: string
}

export interface SmsConnectionDto {
  id: string
  key: string
  name: string
  provider: string
  baseUrl: string
  sender: string
  messageType: string
  unicodeEnabled: boolean
  organisationPrefix: string
  timeoutSeconds: number
  description: string
  isActive: boolean
  hasSecret: boolean
  updatedAt: string
  updatedBy: string
  allowSending: boolean
  allowedCountryPrefixes: string
}

export interface SmsConnectionOptionDto {
  key: string
  name: string
  messageType: string
  allowsSending: boolean
}

export interface SmsConnectionTestDto {
  id: string
  connectionKey: string
  status: string
  code: string | null
  message: string | null
  httpStatus: number | null
  elapsedMs: number | null
  messageId: string | null
  smsCount: number | null
  remainingCredits: number | null
  requestedAt: string
  completedAt: string | null
}

export interface SqlMappingTargetsRequest {
  sql: string | null
  writes?: boolean
}

export interface StartTestRunRequest {
  definition: null | JsonElement
  data: null | JsonElement
  start?: string | null
}

export interface SubmissionDto {
  executionId: string
  status: string
  workflowKey: string
  workflowVersion: number
  correlationId: string
}

export interface SubmitExecutionRequest {
  data: null | JsonElement
  start?: string | null
}

export interface TemplateDto {
  id: string
  key: string
  name: string
  description: string | null
  documentType: string
  createdAt: string
  createdBy: string
  latestPublishedVersion: number | null
  draftVersionId: string | null
  categoryId: string | null
  categoryName: string | null
  formatKey?: string | null
  kind?: string
}

export interface TemplateSummaryDto {
  id: string
  key: string
  name: string
  documentType: string
  latestPublishedVersion: number | null
  hasDraft: boolean
  updatedAt: string
  categoryId: string | null
  categoryName: string | null
  kind?: string
}

export interface TemplateTextDto {
  id: string
  templateId: string
  connection: string
  model: string
  status: string
  code: string | null
  message: string | null
  subject: string | null
  previewText: string | null
  parts: TemplateTextPartDto[]
  durationMs: number | null
  requestedAt: string
  completedAt: string | null
}

export interface TemplateTextFieldDto {
  path: string
  type: string
}

export interface TemplateTextOptionDto {
  key: string
  name: string
  provider: string
  models: AiModelDto[]
}

export interface TemplateTextPartDto {
  kind: string
  text: string
}

export interface TemplateVersionDto {
  versionId: string
  templateId: string
  versionNumber: number | null
  status: string
  pageSettings: PageSettingsDto
  layout: JsonElement
  dataSchema: JsonElement
  sampleData: JsonElement
  contentHash: string | null
  createdAt: string
  createdBy: string
  updatedAt: string
  updatedBy: string
  publishedAt: string | null
  publishedBy: string | null
  images?: Record<string, string> | null
}

export interface TemplateVersionSummaryDto {
  versionId: string
  versionNumber: number | null
  status: string
  contentHash: string | null
  updatedAt: string
  updatedBy: string
  publishedAt: string | null
  publishedBy: string | null
}

export interface UpdateExcelTemplateRequest {
  name: string | null
  file: string | null
  revision: number | null
}

export interface UpdateFormatSettingsRequest {
  datePattern: string | null
  timePattern: string | null
  dateTimePattern: string | null
  decimalSeparator: string | null
  thousandsSeparator: string | null
  currencySymbol: string | null
  currencyPosition: string | null
  currencySpaced: boolean | null
}

export interface UpdateScriptLibraryRequest {
  files: ScriptFileDto[] | null
  revision: number | null
}

export interface UpdateSharedImageRequest {
  name: string | null
  dataUri: string | null
}

export interface UploadInputDto {
  title: string
  start: string
}

export interface UploadSettingsDto {
  accept: string[]
  maxBytes: number
}

export interface ValidateWorkflowRequest {
  definition: null | JsonElement
}

export interface WebhookDeliveryDto {
  id: string
  event: string
  executionId: string | null
  workflowKey: string
  state: string
  attempts: number
  createdAt: string
  nextAttemptAt: string | null
  completedAt: string | null
  httpStatus: number | null
  code: string | null
  problem: string | null
  durationMs: number | null
}

export interface WebhookDto {
  key: string
  name: string
  connection: string
  path: string
  events: string[]
  allWorkflows: boolean
  workflows: WebhookWorkflowDto[]
  isActive: boolean
  previousSecretUntil: string | null
  lastDeliveredAt: string | null
  failuresInRow: number
  problem: string | null
  pending: number
  givenUp: number
  updatedAt: string
  updatedBy: string
}

export interface WebhookSecretDto {
  webhook: WebhookDto
  secret: string
}

export interface WebhookWorkflowDto {
  id: string
  key: string
  name: string
}

export interface WorkflowDto {
  id: string
  key: string
  name: string
  description: string | null
  createdAt: string
  createdBy: string
  latestPublishedVersion: number | null
  draftVersionId: string | null
  isActive: boolean
  formatKey?: string | null
}

export interface WorkflowIssueDto {
  severity: string
  code: string
  message: string
  nodeId?: string | null
  edgeId?: string | null
  port?: string | null
  field?: string | null
}

export interface WorkflowSummaryDto {
  id: string
  key: string
  name: string
  latestPublishedVersion: number | null
  hasDraft: boolean
  updatedAt: string
  isActive: boolean
  uploads: UploadInputDto[]
  manualRuns: ManualRunDto[]
  forms: FormRunDto[]
}

export interface WorkflowValidationDto {
  valid: boolean
  issues: WorkflowIssueDto[]
}

export interface WorkflowVersionDto {
  versionId: string
  workflowId: string
  versionNumber: number | null
  status: string
  definition: JsonElement
  contentHash: string | null
  createdAt: string
  createdBy: string
  updatedAt: string
  updatedBy: string
  publishedAt: string | null
  publishedBy: string | null
}

export interface WorkflowVersionSummaryDto {
  versionId: string
  versionNumber: number | null
  status: string
  contentHash: string | null
  updatedAt: string
  updatedBy: string
  publishedAt: string | null
  publishedBy: string | null
}

export interface ZipUploadDto {
  executions: SubmissionDto[]
  created: boolean
}
