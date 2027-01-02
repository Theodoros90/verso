import { PlugZap } from 'lucide-react'
import { useEffect, useRef, useState } from 'react'

import { usePermissions } from '@/app/AuthGate'
import { Button } from '@/components/ui/button'
import { Dialog } from '@/components/ui/dialog'
import { Field, Input, Select, Textarea } from '@/components/ui/form'
import { apiConnectionsApi } from '@/lib/api/apiConnections'
import { databaseConnectionsApi } from '@/lib/api/databaseConnections'
import { emailRelaysApi } from '@/lib/api/emailRelays'
import { ftpsConnectionsApi } from '@/lib/api/ftpsConnections'
import { sharePointConnectionsApi } from '@/lib/api/sharePointConnections'
import { azureBlobConnectionsApi } from '@/lib/api/azureBlobConnections'
import { s3ConnectionsApi } from '@/lib/api/s3Connections'
import { mailboxConnectionsApi } from '@/lib/api/mailboxConnections'
import { aiConnectionsApi } from '@/lib/api/aiConnections'
import { printerConnectionsApi } from '@/lib/api/printerConnections'
import { sftpConnectionsApi } from '@/lib/api/sftpConnections'
import { signatureConnectionsApi } from '@/lib/api/signatureConnections'
import { smsConnectionsApi } from '@/lib/api/smsConnections'
import { cn } from '@/lib/utils'

import { AUTH_METHODS, CONNECTION_GROUPS, simulateTest, type Connection, type ConnectionGroup, type SimulatedTest } from './connections'
import { API_AUTH, apiBody, apiErrorsOf, ApiFields, blankApi, validateApi, type ApiErrors } from './ApiFields'
import { blankFtps, FTPS_AUTH, FtpsFields, ftpsBody, ftpsErrorsOf, validateFtps, type FtpsErrors } from './FtpsFields'
import { blankSharePoint, SHAREPOINT_AUTH, sharePointBody, sharePointErrorsOf, SharePointFields, validateSharePoint, type SharePointErrors } from './SharePointFields'
import { blankAzureBlob, AZURE_BLOB_AUTH, azureBlobBody, azureBlobErrorsOf, AzureBlobFields, validateAzureBlob, type AzureBlobErrors } from './AzureBlobFields'
import { blankS3, S3_AUTH, s3Body, s3ErrorsOf, S3Fields, validateS3, type S3Errors } from './S3Fields'
import { blankDb, dbBody, dbErrorsOf, DbFields, SQL_AUTH, validateDb, type DbErrors } from './DbFields'
import { blankRelay, relayBody, relayErrorsOf, RelayFields, SMTP_AUTH, validateRelay, type RelayErrors } from './RelayFields'
import { blankMailbox, MAILBOX_AUTH, MailboxFields, mailboxBody, mailboxErrorsOf, validateMailbox, type MailboxErrors } from './MailboxFields'
import { AI_AUTH, AI_GROUP, aiBody, aiErrorsOf, AiFields, blankAi, validateAi, type AiErrors } from './AiFields'
import { blankPrinter, PRINTER_AUTH, PrinterFields, printerBody, printerErrorsOf, validatePrinter, type PrinterErrors } from './PrinterFields'
import { blankSignature, SIGNATURE_AUTH, SignatureFields, signatureBody, signatureErrorsOf, validateSignature, type SignatureErrors } from './SignatureFields'
import { blankSftp, SFTP_AUTH, SftpFields, sftpBody, sftpErrorsOf, validateSftp, type SftpErrors } from './SftpFields'
import { blankSms, SMS_AUTH, SmsFields, smsBody, smsErrorsOf, validateSms, type SmsErrors } from './SmsFields'

interface Draft {
  name: string
  group: ConnectionGroup
  category: string
  auth: string
  endpoint: string
  description: string
}

const blank: Draft = { name: '', group: 'Data sources', category: '', auth: 'API key', endpoint: '', description: '' }

const toDraft = (c: Connection): Draft => ({ name: c.name, group: c.group, category: c.category, auth: c.auth, endpoint: c.endpoint, description: c.description })

/**
 * Create or configure a connection. Most connections are simulated (no secret field: secrets live in the bank's secret store).
 * Choosing the authentication **SMTP credentials** on a new connection makes it a real email relay (ADR 0015): the SMTP form,
 * with a write-only password, creates it on the server, and Send email steps can use it by its key.
 */
export function ConnectionDialog({
  connection,
  startAuth,
  existingNames,
  onSave,
  onRelayCreated,
  onDatabaseCreated,
  onApiCreated,
  onSmsCreated,
  onMailboxCreated,
  onSftpCreated,
  onFtpsCreated,
  onSharePointCreated,
  onAzureBlobCreated,
  onS3Created,
  onPrinterCreated,
  onAiCreated,
  onSignatureCreated,
  onClose,
}: {
  /** The connection to configure, or null to create a new one. */
  connection: Connection | null
  /** For a new connection: the authentication already chosen, when a button for one kind opened the dialog. */
  startAuth?: typeof AI_AUTH
  existingNames: string[]
  onSave: (draft: Draft) => void
  /** A real email relay was created from this dialog. */
  onRelayCreated: (name: string) => void
  /** A real database connection was created from this dialog. */
  onDatabaseCreated: (name: string) => void
  /** A real API connection was created from this dialog. */
  onApiCreated: (name: string) => void
  /** A real SMS connection was created from this dialog. */
  onSmsCreated: (name: string) => void
  /** A real mailbox connection was created from this dialog. */
  onMailboxCreated: (name: string) => void
  /** A real SFTP connection was created from this dialog. */
  onSftpCreated: (name: string) => void
  /** A real FTPS connection was created from this dialog. */
  onFtpsCreated: (name: string) => void
  /** A real SharePoint connection was created from this dialog. */
  onSharePointCreated: (name: string) => void
  /** A real Azure Blob connection was created from this dialog. */
  onAzureBlobCreated: (name: string) => void
  /** A real Amazon S3 connection was created from this dialog. */
  onS3Created: (name: string) => void
  /** A real printer connection was created from this dialog. */
  onPrinterCreated: (name: string) => void
  /** A real AI connection was created from this dialog. */
  onAiCreated: (name: string) => void
  /** A real e-signature (DocuSign) connection was created from this dialog. */
  onSignatureCreated: (name: string) => void
  onClose: () => void
}) {
  const isNew = connection === null
  const administer = usePermissions().administer
  const [draft, setDraft] = useState<Draft>(connection ? toDraft(connection) : startAuth ? { ...blank, auth: startAuth, group: AI_GROUP } : blank)
  const [relay, setRelay] = useState(blankRelay)
  const [relayErrors, setRelayErrors] = useState<RelayErrors>({})
  const [db, setDb] = useState(blankDb)
  const [dbErrors, setDbErrors] = useState<DbErrors>({})
  const [api, setApi] = useState(blankApi)
  const [apiErrors, setApiErrors] = useState<ApiErrors>({})
  const [sms, setSms] = useState(blankSms)
  const [smsErrors, setSmsErrors] = useState<SmsErrors>({})
  const [mailbox, setMailbox] = useState(blankMailbox)
  const [mailboxErrors, setMailboxErrors] = useState<MailboxErrors>({})
  const [sftp, setSftp] = useState(blankSftp)
  const [sftpErrors, setSftpErrors] = useState<SftpErrors>({})
  const [ftps, setFtps] = useState(blankFtps)
  const [ftpsErrors, setFtpsErrors] = useState<FtpsErrors>({})
  const [sharePoint, setSharePoint] = useState(blankSharePoint)
  const [sharePointErrors, setSharePointErrors] = useState<SharePointErrors>({})
  const [azureBlob, setAzureBlob] = useState(blankAzureBlob)
  const [s3, setS3] = useState(blankS3)
  const [azureBlobErrors, setAzureBlobErrors] = useState<AzureBlobErrors>({})
  const [s3Errors, setS3Errors] = useState<S3Errors>({})
  const [printer, setPrinter] = useState(blankPrinter)
  const [printerErrors, setPrinterErrors] = useState<PrinterErrors>({})
  const [ai, setAi] = useState(blankAi)
  const [aiErrors, setAiErrors] = useState<AiErrors>({})
  const [signature, setSignature] = useState(blankSignature)
  const [signatureErrors, setSignatureErrors] = useState<SignatureErrors>({})
  const [saving, setSaving] = useState(false)
  const [submitted, setSubmitted] = useState(false)
  const [testing, setTesting] = useState(false)
  const [result, setResult] = useState<SimulatedTest | null>(null)
  const timer = useRef<ReturnType<typeof setTimeout>>(undefined)
  useEffect(() => () => clearTimeout(timer.current), [])

  const isRelay = isNew && draft.auth === SMTP_AUTH
  const isDb = isNew && draft.auth === SQL_AUTH
  const isApi = isNew && draft.auth === API_AUTH
  const isSms = isNew && draft.auth === SMS_AUTH
  const isMailbox = isNew && draft.auth === MAILBOX_AUTH
  const isSftp = isNew && draft.auth === SFTP_AUTH
  const isFtps = isNew && draft.auth === FTPS_AUTH
  const isSharePoint = isNew && draft.auth === SHAREPOINT_AUTH
  const isAzureBlob = isNew && draft.auth === AZURE_BLOB_AUTH
  const isS3 = isNew && draft.auth === S3_AUTH
  const isPrinter = isNew && draft.auth === PRINTER_AUTH
  const isAi = isNew && draft.auth === AI_AUTH
  const isSignature = isNew && draft.auth === SIGNATURE_AUTH
  const isReal = isRelay || isDb || isApi || isSms || isMailbox || isSftp || isFtps || isSharePoint || isAzureBlob || isS3 || isPrinter || isAi || isSignature

  const set = (patch: Partial<Draft>) => {
    setDraft((d) => ({ ...d, ...patch }))
    setResult(null)
  }
  const name = draft.name.trim()
  const errors = {
    name: !name ? 'Give the connection a name.' : existingNames.some((n) => n.toLowerCase() === name.toLowerCase()) ? 'A connection with that name already exists.' : undefined,
    endpoint: !draft.endpoint.trim() ? 'Endpoint or host is required.' : undefined,
  }

  const test = () => {
    setTesting(true)
    setResult(null)
    timer.current = setTimeout(() => {
      setTesting(false)
      setResult(simulateTest({ name: name || 'connection', health: connection?.health ?? 'ok' }))
    }, 600)
  }

  const saveRelay = async () => {
    const local = validateRelay(relay, draft.name, false)
    if (errors.name && draft.name.trim()) local.name = errors.name
    setRelayErrors(local)
    if (Object.keys(local).length > 0) return
    setSaving(true)
    try {
      await emailRelaysApi.create(relayBody(relay, draft.name))
      setRelay((r) => ({ ...r, password: '' })) // the typed password does not stay in memory longer than needed
      onRelayCreated(draft.name.trim())
    } catch (e) {
      setRelayErrors(relayErrorsOf(e, 'Could not create the email connection.'))
    } finally {
      setSaving(false)
    }
  }

  const saveDb = async () => {
    const local = validateDb(db, draft.name, false)
    if (errors.name && draft.name.trim()) local.name = errors.name
    setDbErrors(local)
    if (Object.keys(local).length > 0) return
    setSaving(true)
    try {
      await databaseConnectionsApi.create(dbBody(db, draft.name))
      setDb((d) => ({ ...d, password: '' })) // the typed password does not stay in memory longer than needed
      onDatabaseCreated(draft.name.trim())
    } catch (e) {
      setDbErrors(dbErrorsOf(e, 'Could not create the database connection.'))
    } finally {
      setSaving(false)
    }
  }

  const saveApi = async () => {
    const local = validateApi(api, draft.name, false)
    if (errors.name && draft.name.trim()) local.name = errors.name
    setApiErrors(local)
    if (Object.keys(local).length > 0) return
    setSaving(true)
    try {
      await apiConnectionsApi.create(apiBody(api, draft.name))
      setApi((a) => ({ ...a, secret: '' })) // the typed secret does not stay in memory longer than needed
      onApiCreated(draft.name.trim())
    } catch (e) {
      setApiErrors(apiErrorsOf(e, 'Could not create the API connection.'))
    } finally {
      setSaving(false)
    }
  }

  const saveSms = async () => {
    const local = validateSms(sms, draft.name, false)
    if (errors.name && draft.name.trim()) local.name = errors.name
    setSmsErrors(local)
    if (Object.keys(local).length > 0) return
    setSaving(true)
    try {
      await smsConnectionsApi.create(smsBody(sms, draft.name))
      setSms((s) => ({ ...s, secret: '' })) // the typed API key does not stay in memory longer than needed
      onSmsCreated(draft.name.trim())
    } catch (e) {
      setSmsErrors(smsErrorsOf(e, 'Could not create the SMS connection.'))
    } finally {
      setSaving(false)
    }
  }

  const saveMailbox = async () => {
    const local = validateMailbox(mailbox, draft.name, false)
    if (errors.name && draft.name.trim()) local.name = errors.name
    setMailboxErrors(local)
    if (Object.keys(local).length > 0) return
    setSaving(true)
    try {
      await mailboxConnectionsApi.create(mailboxBody(mailbox, draft.name))
      setMailbox((m) => ({ ...m, secret: '' })) // the typed secret does not stay in memory longer than needed
      onMailboxCreated(draft.name.trim())
    } catch (e) {
      setMailboxErrors(mailboxErrorsOf(e, 'Could not create the mailbox connection.'))
    } finally {
      setSaving(false)
    }
  }

  const saveSftp = async () => {
    const local = validateSftp(sftp, draft.name, false)
    if (errors.name && draft.name.trim()) local.name = errors.name
    setSftpErrors(local)
    if (Object.keys(local).length > 0) return
    setSaving(true)
    try {
      await sftpConnectionsApi.create(sftpBody(sftp, draft.name))
      setSftp((s) => ({ ...s, secret: '', passphrase: '' })) // the typed password or key does not stay in memory longer than needed
      onSftpCreated(draft.name.trim())
    } catch (e) {
      setSftpErrors(sftpErrorsOf(e, 'Could not create the SFTP connection.'))
    } finally {
      setSaving(false)
    }
  }

  const saveFtps = async () => {
    const local = validateFtps(ftps, draft.name, false)
    if (errors.name && draft.name.trim()) local.name = errors.name
    setFtpsErrors(local)
    if (Object.keys(local).length > 0) return
    setSaving(true)
    try {
      await ftpsConnectionsApi.create(ftpsBody(ftps, draft.name))
      setFtps((f) => ({ ...f, password: '' })) // the typed password does not stay in memory longer than needed
      onFtpsCreated(draft.name.trim())
    } catch (e) {
      setFtpsErrors(ftpsErrorsOf(e, 'Could not create the FTPS connection.'))
    } finally {
      setSaving(false)
    }
  }

  const saveSharePoint = async () => {
    const local = validateSharePoint(sharePoint, draft.name, false)
    if (errors.name && draft.name.trim()) local.name = errors.name
    setSharePointErrors(local)
    if (Object.keys(local).length > 0) return
    setSaving(true)
    try {
      await sharePointConnectionsApi.create(sharePointBody(sharePoint, draft.name))
      setSharePoint((f) => ({ ...f, clientSecret: '' })) // the typed secret does not stay in memory longer than needed
      onSharePointCreated(draft.name.trim())
    } catch (e) {
      setSharePointErrors(sharePointErrorsOf(e, 'Could not create the SharePoint connection.'))
    } finally {
      setSaving(false)
    }
  }

  const saveAzureBlob = async () => {
    const local = validateAzureBlob(azureBlob, draft.name, false)
    if (errors.name && draft.name.trim()) local.name = errors.name
    setAzureBlobErrors(local)
    if (Object.keys(local).length > 0) return
    setSaving(true)
    try {
      await azureBlobConnectionsApi.create(azureBlobBody(azureBlob, draft.name))
      setAzureBlob((f) => ({ ...f, clientSecret: '' })) // the typed secret does not stay in memory longer than needed
      onAzureBlobCreated(draft.name.trim())
    } catch (e) {
      setAzureBlobErrors(azureBlobErrorsOf(e, 'Could not create the Azure Blob connection.'))
    } finally {
      setSaving(false)
    }
  }

  const saveS3 = async () => {
    const local = validateS3(s3, draft.name, false)
    if (errors.name && draft.name.trim()) local.name = errors.name
    setS3Errors(local)
    if (Object.keys(local).length > 0) return
    setSaving(true)
    try {
      await s3ConnectionsApi.create(s3Body(s3, draft.name))
      setS3((f) => ({ ...f, secretAccessKey: '' })) // the typed secret does not stay in memory longer than needed
      onS3Created(draft.name.trim())
    } catch (e) {
      setS3Errors(s3ErrorsOf(e, 'Could not create the Amazon S3 connection.'))
    } finally {
      setSaving(false)
    }
  }

  const savePrinter = async () => {
    const local = validatePrinter(printer, draft.name, false)
    if (errors.name && draft.name.trim()) local.name = errors.name
    setPrinterErrors(local)
    if (Object.keys(local).length > 0) return
    setSaving(true)
    try {
      await printerConnectionsApi.create(printerBody(printer, draft.name))
      setPrinter((p) => ({ ...p, password: '' })) // the typed password does not stay in memory longer than needed
      onPrinterCreated(draft.name.trim())
    } catch (e) {
      setPrinterErrors(printerErrorsOf(e, 'Could not create the printer connection.'))
    } finally {
      setSaving(false)
    }
  }

  const saveAi = async () => {
    const local = validateAi(ai, draft.name, null)
    if (errors.name && draft.name.trim()) local.name = errors.name
    setAiErrors(local)
    if (Object.keys(local).length > 0) return
    setSaving(true)
    try {
      await aiConnectionsApi.create(aiBody(ai, draft.name))
      setAi((a) => ({ ...a, secret: '' })) // the typed secret does not stay in memory longer than needed
      onAiCreated(draft.name.trim())
    } catch (e) {
      setAiErrors(aiErrorsOf(e, 'Could not create the AI connection.'))
    } finally {
      setSaving(false)
    }
  }

  const saveSignature = async () => {
    const local = validateSignature(signature, draft.name, false)
    if (errors.name && draft.name.trim()) local.name = errors.name
    setSignatureErrors(local)
    if (Object.keys(local).length > 0) return
    setSaving(true)
    try {
      await signatureConnectionsApi.create(signatureBody(signature, draft.name))
      setSignature((s) => ({ ...s, privateKey: '' })) // the pasted key does not stay in memory longer than needed
      onSignatureCreated(draft.name.trim())
    } catch (e) {
      setSignatureErrors(signatureErrorsOf(e, 'Could not create the e-signature connection.'))
    } finally {
      setSaving(false)
    }
  }

  const save = () => {
    if (isSignature) {
      void saveSignature()
      return
    }
    if (isSftp) {
      void saveSftp()
      return
    }
    if (isAi) {
      void saveAi()
      return
    }
    if (isPrinter) {
      void savePrinter()
      return
    }
    if (isFtps) {
      void saveFtps()
      return
    }
    if (isSharePoint) {
      void saveSharePoint()
      return
    }
    if (isAzureBlob) {
      void saveAzureBlob()
      return
    }
    if (isS3) {
      void saveS3()
      return
    }
    if (isMailbox) {
      void saveMailbox()
      return
    }
    if (isSms) {
      void saveSms()
      return
    }
    if (isApi) {
      void saveApi()
      return
    }
    if (isRelay) {
      void saveRelay()
      return
    }
    if (isDb) {
      void saveDb()
      return
    }
    setSubmitted(true)
    if (errors.name || errors.endpoint) return
    onSave({ ...draft, name, endpoint: draft.endpoint.trim(), category: draft.category.trim(), description: draft.description.trim() })
  }

  return (
    <Dialog
      open
      onOpenChange={(open) => !open && onClose()}
      title={isNew ? 'New connection' : connection.name}
      description={isNew ? 'Shared across every workflow.' : connection.category || connection.group}
      footer={
        <>
          {!isReal && (
            <Button type="button" onClick={test} disabled={testing} className="mr-auto">
              <PlugZap />
              {testing ? 'Testing…' : 'Test connection'}
            </Button>
          )}
          <Button type="button" onClick={onClose} className={isReal ? 'ml-auto' : undefined}>
            Cancel
          </Button>
          <Button type="button" variant="primary" onClick={save} disabled={saving || (isReal && !administer)}>
            {isNew ? 'Create connection' : 'Save settings'}
          </Button>
        </>
      }
    >
      <form className="flex flex-col gap-3.5" onSubmit={(e) => { e.preventDefault(); save() }} noValidate>
        <Field label="Name" htmlFor="cn-name" error={isRelay ? relayErrors.name : isDb ? dbErrors.name : isApi ? apiErrors.name : isSms ? smsErrors.name : isMailbox ? mailboxErrors.name : isSftp ? sftpErrors.name : isFtps ? ftpsErrors.name : isSharePoint ? sharePointErrors.name : isAzureBlob ? azureBlobErrors.name : isS3 ? s3Errors.name : isPrinter ? printerErrors.name : isAi ? aiErrors.name : isSignature ? signatureErrors.name : submitted ? errors.name : undefined}>
          <Input id="cn-name" value={draft.name} onChange={(e) => set({ name: e.target.value })} aria-invalid={isRelay ? !!relayErrors.name : isDb ? !!dbErrors.name : isApi ? !!apiErrors.name : isSms ? !!smsErrors.name : isMailbox ? !!mailboxErrors.name : isSftp ? !!sftpErrors.name : isFtps ? !!ftpsErrors.name : isSharePoint ? !!sharePointErrors.name : isAzureBlob ? !!azureBlobErrors.name : isS3 ? !!s3Errors.name : isPrinter ? !!printerErrors.name : isAi ? !!aiErrors.name : isSignature ? !!signatureErrors.name : submitted && !!errors.name} placeholder="e.g. Finance API" autoFocus />
        </Field>
        <div className="grid grid-cols-2 gap-3">
          <Field label="Group" htmlFor="cn-group">
            <Select id="cn-group" value={draft.group} onChange={(e) => set({ group: e.target.value as ConnectionGroup })}>
              {CONNECTION_GROUPS.map((g) => (
                <option key={g.name}>{g.name}</option>
              ))}
            </Select>
          </Field>
          <Field label="Authentication" htmlFor="cn-auth" hint={isNew && !isReal ? 'Choose SMTP credentials for a real email connection, Database login for a real database (SQL Server, PostgreSQL, MySQL / MariaDB, Oracle), HTTP API for a real web API, SMS (Brevo) for a real SMS connection, Mailbox (Email inbox) to read a real mailbox, SFTP (SSH) to upload files to a real SFTP server, FTPS (FTP over TLS) to read files from or upload them to a real FTPS server, SharePoint Online to read files from real sites, Azure Blob Storage to read files from real containers, Amazon S3 to read files from real buckets, Printer (IPP) to print on a real network printer, AI provider for a real model server or cloud AI provider, or E-signature (DocuSign) to send documents for signature.' : undefined}>
            <Select id="cn-auth" value={draft.auth} onChange={(e) => set({ auth: e.target.value, ...(e.target.value === SMTP_AUTH || e.target.value === SMS_AUTH || e.target.value === SFTP_AUTH || e.target.value === PRINTER_AUTH || e.target.value === SIGNATURE_AUTH ? { group: 'Delivery channels' as const } : {}), ...(e.target.value === SQL_AUTH || e.target.value === API_AUTH || e.target.value === MAILBOX_AUTH || e.target.value === FTPS_AUTH || e.target.value === SHAREPOINT_AUTH || e.target.value === AZURE_BLOB_AUTH ? { group: 'Data sources' as const } : {}), ...(e.target.value === AI_AUTH ? { group: AI_GROUP } : {}) })}>
              {[...new Set([...AUTH_METHODS, draft.auth])].map((a) => (
                <option key={a}>{a}</option>
              ))}
            </Select>
          </Field>
        </div>
        {isSignature ? (
          <>
            {!administer && <p role="alert" className="text-[13px] text-err">Only administrators can create e-signature connections.</p>}
            <SignatureFields form={signature} errors={signatureErrors} existing={null} onChange={(patch) => { setSignature((s) => ({ ...s, ...patch })); setSignatureErrors({}) }} />
            <p className="text-xs text-ink-3">After you create it, open Configure and use Test connection. It signs in to DocuSign and reads the account; nothing is sent.</p>
          </>
        ) : isSftp ? (
          <>
            {!administer && <p role="alert" className="text-[13px] text-err">Only administrators can create SFTP connections.</p>}
            <SftpFields form={sftp} errors={sftpErrors} existing={null} onChange={(patch) => { setSftp((s) => ({ ...s, ...patch })); setSftpErrors({}) }} />
            <p className="text-xs text-ink-3">After you create it, open Configure and use Test connection. It checks the server's host key and signs in; nothing is written.</p>
          </>
        ) : isFtps ? (
          <>
            {!administer && <p role="alert" className="text-[13px] text-err">Only administrators can create FTPS connections.</p>}
            <FtpsFields form={ftps} errors={ftpsErrors} existing={null} onChange={(patch) => { setFtps((f) => ({ ...f, ...patch })); setFtpsErrors({}) }} />
            <p className="text-xs text-ink-3">After you create it, open Configure and use Test connection. It checks the server's certificate and signs in over TLS; nothing is written.</p>
          </>
        ) : isSharePoint ? (
          <>
            {!administer && <p role="alert" className="text-[13px] text-err">Only administrators can create SharePoint connections.</p>}
            <SharePointFields form={sharePoint} errors={sharePointErrors} existing={null} onChange={(patch) => { setSharePoint((f) => ({ ...f, ...patch })); setSharePointErrors({}) }} />
            <p className="text-xs text-ink-3">After you create it, open Configure and use Test connection. It signs in and looks at each site; no file is read.</p>
          </>
        ) : isAzureBlob ? (
          <>
            {!administer && <p role="alert" className="text-[13px] text-err">Only administrators can create Azure Blob connections.</p>}
            <AzureBlobFields form={azureBlob} errors={azureBlobErrors} existing={null} onChange={(patch) => { setAzureBlob((f) => ({ ...f, ...patch })); setAzureBlobErrors({}) }} />
            <p className="text-xs text-ink-3">After you create it, open Configure and use Test connection. It signs in and checks each container; no file is read.</p>
          </>
        ) : isS3 ? (
          <>
            {!administer && <p role="alert" className="text-[13px] text-err">Only administrators can create Amazon S3 connections.</p>}
            <S3Fields form={s3} errors={s3Errors} existing={null} onChange={(patch) => { setS3((f) => ({ ...f, ...patch })); setS3Errors({}) }} />
            <p className="text-xs text-ink-3">After you create it, open Configure and use Test connection. It checks each bucket; no file is read.</p>
          </>
        ) : isAi ? (
          <>
            {!administer && <p role="alert" className="text-[13px] text-err">Only administrators can create AI connections.</p>}
            <AiFields form={ai} errors={aiErrors} existing={null} onChange={(patch) => { setAi((a) => ({ ...a, ...patch })); setAiErrors({}) }} />
            <p className="text-xs text-ink-3">After you create it, open Configure and use Test connection. It sends one made-up invoice to the model you choose.</p>
          </>
        ) : isPrinter ? (
          <>
            {!administer && <p role="alert" className="text-[13px] text-err">Only administrators can create printer connections.</p>}
            <PrinterFields form={printer} errors={printerErrors} existing={null} onChange={(patch) => { setPrinter((p) => ({ ...p, ...patch })); setPrinterErrors({}) }} />
            <p className="text-xs text-ink-3">After you create it, open Configure and use Test connection. It checks the printer's certificate and asks what it offers; nothing is printed.</p>
          </>
        ) : isMailbox ? (
          <>
            {!administer && <p role="alert" className="text-[13px] text-err">Only administrators can create mailbox connections.</p>}
            <MailboxFields form={mailbox} errors={mailboxErrors} existing={null} onChange={(patch) => { setMailbox((m) => ({ ...m, ...patch })); setMailboxErrors({}) }} />
            <p className="text-xs text-ink-3">After you create it, open Configure and use Test connection. It signs in and lists the folders only; no message is read.</p>
          </>
        ) : isSms ? (
          <>
            {!administer && <p role="alert" className="text-[13px] text-err">Only administrators can create SMS connections.</p>}
            <SmsFields form={sms} errors={smsErrors} existing={null} onChange={(patch) => { setSms((s) => ({ ...s, ...patch })); setSmsErrors({}) }} />
            <p className="text-xs text-ink-3">After you create it, open Configure and use Test connection. It sends one real SMS to the number you type.</p>
          </>
        ) : isApi ? (
          <>
            {!administer && <p role="alert" className="text-[13px] text-err">Only administrators can create API connections.</p>}
            <ApiFields form={api} errors={apiErrors} existing={null} onChange={(patch) => { setApi((a) => ({ ...a, ...patch })); setApiErrors({}) }} />
            <p className="text-xs text-ink-3">After you create it, open Configure and use Test connection. It sends one GET to the test path; the response body is never kept.</p>
          </>
        ) : isDb ? (
          <>
            {!administer && <p role="alert" className="text-[13px] text-err">Only administrators can create database connections.</p>}
            <DbFields form={db} errors={dbErrors} existing={null} onChange={(patch) => { setDb((d) => ({ ...d, ...patch })); setDbErrors({}) }} />
            <p className="text-xs text-ink-3">After you create it, open Configure and use Test connection. It connects and runs SELECT 1 only; no query is run.</p>
          </>
        ) : isRelay ? (
          <>
            {!administer && <p role="alert" className="text-[13px] text-err">Only administrators can create email connections.</p>}
            <RelayFields form={relay} errors={relayErrors} existing={null} onChange={(patch) => { setRelay((r) => ({ ...r, ...patch })); setRelayErrors({}) }} />
            <p className="text-xs text-ink-3">After you create it, open Configure and use Test connection to send a test message through it.</p>
          </>
        ) : (
          <>
            <Field label="Type" htmlFor="cn-category" hint="Protocol or format, e.g. OData v4 · API / HTTP endpoint">
              <Input id="cn-category" value={draft.category} onChange={(e) => set({ category: e.target.value })} />
            </Field>
            <Field label="Endpoint / host" htmlFor="cn-endpoint" error={submitted ? errors.endpoint : undefined}>
              <Input id="cn-endpoint" className="font-mono" value={draft.endpoint} onChange={(e) => set({ endpoint: e.target.value })} aria-invalid={submitted && !!errors.endpoint} placeholder="https://api.example.com or host:port" />
            </Field>
            <Field label="Secret" hint="Stored in the bank’s secret store. Verso never asks for it here and never displays it.">
              <Input value="••••••••••••••••" disabled aria-label="Secret (managed outside Verso)" className="font-mono" readOnly />
            </Field>
            <Field label="Description" htmlFor="cn-desc">
              <Textarea id="cn-desc" rows={2} value={draft.description} onChange={(e) => set({ description: e.target.value })} placeholder="What is this connection for?" />
            </Field>
            <div aria-live="polite" className={cn('min-h-5 text-[13px]', result && (result.ok ? 'text-ok' : 'text-err'))}>
              {testing && <span className="text-ink-3">Testing…</span>}
              {result?.message}
            </div>
            <p className="text-xs text-ink-3">Prototype: connections are not saved anywhere and the test is simulated. No external service is contacted.</p>
          </>
        )}
      </form>
    </Dialog>
  )
}

export type { Draft as ConnectionDraft }
