import { Plus } from 'lucide-react'
import { useState } from 'react'

import { usePermissions } from '@/app/AuthGate'
import { StatusPill } from '@/components/StatusPill'
import { Button } from '@/components/ui/button'
import { Switch } from '@/components/ui/form'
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
import type { AiConnectionDto, ApiConnectionDto, DatabaseConnectionDto, EmailRelayDto, FtpsConnectionDto, SharePointConnectionDto, AzureBlobConnectionDto, S3ConnectionDto, MailboxConnectionDto, PrinterConnectionDto, SftpConnectionDto, SignatureConnectionDto, SmsConnectionDto } from '@/lib/api/generated'

import { newLocalId, useConnections } from '../configuration/stores'
import { ConnectionDialog, type ConnectionDraft } from './ConnectionDialog'
import { ApiCard, ApiEditDialog, useApiConnections } from './ApiConnectionCards'
import { DatabaseCard, DatabaseEditDialog, useDatabaseConnections } from './DatabaseConnectionCards'
import { RelayCard, RelayEditDialog, useEmailRelays } from './EmailRelayCards'
import { FtpsCard, FtpsEditDialog, useFtpsConnections } from './FtpsConnectionCards'
import { SharePointCard, SharePointEditDialog, useSharePointConnections } from './SharePointConnectionCards'
import { AzureBlobCard, AzureBlobEditDialog, useAzureBlobConnections } from './AzureBlobConnectionCards'
import { S3Card, S3EditDialog, useS3Connections } from './S3ConnectionCards'
import { MailboxCard, MailboxEditDialog, useMailboxConnections } from './MailboxConnectionCards'
import { AiCard, AiEditDialog, useAiConnections } from './AiConnectionCards'
import { AI_AUTH, AI_GROUP } from './AiFields'
import { PrinterCard, PrinterEditDialog, usePrinterConnections } from './PrinterConnectionCards'
import { SftpCard, SftpEditDialog, useSftpConnections } from './SftpConnectionCards'
import { SignatureCard, SignatureEditDialog, useSignatureConnections } from './SignatureConnectionCards'
import { SmsCard, SmsEditDialog, useSmsConnections } from './SmsConnectionCards'
import {
  abbreviate,
  CONNECTION_GROUPS,
  displayStatus,
  type Connection,
} from './connections'

const groupId = (name: string) => `grp-${name.toLowerCase().replace(/[^a-z0-9]+/g, '-')}`

/** Connections tab of the Configuration drawer (design reference): every external system in one place, grouped, with status and where it is used. Simulated and frontend-only. */
export function ConnectionsPanel() {
  const [connections, setConnections] = useConnections()
  const [editing, setEditing] = useState<Connection | 'new' | 'new-ai' | null>(null)
  const creating = editing === 'new' || editing === 'new-ai'
  const administer = usePermissions().administer
  const [notice, setNotice] = useState<{ tone: 'ok' | 'err'; text: string } | null>(null)
  const { relays, loadError, reload } = useEmailRelays()
  const [editingRelay, setEditingRelay] = useState<EmailRelayDto | null>(null)
  const dbs = useDatabaseConnections()
  const [editingDb, setEditingDb] = useState<DatabaseConnectionDto | null>(null)
  const apis = useApiConnections()
  const [editingApi, setEditingApi] = useState<ApiConnectionDto | null>(null)
  const smss = useSmsConnections()
  const [editingSms, setEditingSms] = useState<SmsConnectionDto | null>(null)
  const mailboxes = useMailboxConnections()
  const [editingMailbox, setEditingMailbox] = useState<MailboxConnectionDto | null>(null)
  const sftps = useSftpConnections()
  const [editingSftp, setEditingSftp] = useState<SftpConnectionDto | null>(null)
  const ftps = useFtpsConnections()
  const [editingFtps, setEditingFtps] = useState<FtpsConnectionDto | null>(null)
  const sharePoints = useSharePointConnections()
  const [editingSharePoint, setEditingSharePoint] = useState<SharePointConnectionDto | null>(null)
  const azureBlobs = useAzureBlobConnections()
  const s3 = useS3Connections()
  const [editingAzureBlob, setEditingAzureBlob] = useState<AzureBlobConnectionDto | null>(null)
  const [editingS3, setEditingS3] = useState<S3ConnectionDto | null>(null)
  const printers = usePrinterConnections()
  const [editingPrinter, setEditingPrinter] = useState<PrinterConnectionDto | null>(null)
  const ais = useAiConnections()
  const [editingAi, setEditingAi] = useState<AiConnectionDto | null>(null)
  const signatures = useSignatureConnections()
  const [editingSignature, setEditingSignature] = useState<SignatureConnectionDto | null>(null)

  const toggle = (id: string, enabled: boolean) => {
    setConnections((list) => list.map((c) => (c.id === id ? { ...c, enabled } : c)))
    const name = connections.find((c) => c.id === id)?.name
    setNotice({ tone: 'ok', text: `${name} turned ${enabled ? 'on' : 'off'}.` })
  }

  const save = (draft: ConnectionDraft) => {
    if (editing === 'new' || editing === 'new-ai') {
      setConnections((list) => [
        ...list,
        { ...draft, id: newLocalId(), health: 'ok', last: 'Not tested yet', enabled: true, usedBySteps: 0, color: '#5B6773', abbr: abbreviate(draft.name) },
      ])
      setNotice({ tone: 'ok', text: `Connection “${draft.name}” created.` })
    } else if (editing) {
      const id = editing.id
      setConnections((list) => list.map((c) => (c.id === id ? { ...c, ...draft, abbr: c.name === draft.name ? c.abbr : abbreviate(draft.name) } : c)))
      setNotice({ tone: 'ok', text: `Settings saved for ${draft.name}.` })
    }
    setEditing(null)
  }

  const toggleRelay = async (r: EmailRelayDto, active: boolean) => {
    try {
      await (active ? emailRelaysApi.activate(r.id) : emailRelaysApi.deactivate(r.id))
      setNotice({ tone: 'ok', text: `${r.name} turned ${active ? 'on' : 'off'}.` })
      await reload()
    } catch {
      setNotice({ tone: 'err', text: `Could not change ${r.name}.` })
    }
  }

  const toggleDb = async (c: DatabaseConnectionDto, active: boolean) => {
    try {
      await (active ? databaseConnectionsApi.activate(c.id) : databaseConnectionsApi.deactivate(c.id))
      setNotice({ tone: 'ok', text: `${c.name} turned ${active ? 'on' : 'off'}.` })
      await dbs.reload()
    } catch {
      setNotice({ tone: 'err', text: `Could not change ${c.name}.` })
    }
  }

  const toggleApi = async (c: ApiConnectionDto, active: boolean) => {
    try {
      await (active ? apiConnectionsApi.activate(c.id) : apiConnectionsApi.deactivate(c.id))
      setNotice({ tone: 'ok', text: `${c.name} turned ${active ? 'on' : 'off'}.` })
      await apis.reload()
    } catch {
      setNotice({ tone: 'err', text: `Could not change ${c.name}.` })
    }
  }

  const toggleSms = async (c: SmsConnectionDto, active: boolean) => {
    try {
      await (active ? smsConnectionsApi.activate(c.id) : smsConnectionsApi.deactivate(c.id))
      setNotice({ tone: 'ok', text: `${c.name} turned ${active ? 'on' : 'off'}.` })
      await smss.reload()
    } catch {
      setNotice({ tone: 'err', text: `Could not change ${c.name}.` })
    }
  }

  const toggleMailbox = async (c: MailboxConnectionDto, active: boolean) => {
    try {
      await (active ? mailboxConnectionsApi.activate(c.id) : mailboxConnectionsApi.deactivate(c.id))
      setNotice({ tone: 'ok', text: `${c.name} turned ${active ? 'on' : 'off'}.` })
      await mailboxes.reload()
    } catch {
      setNotice({ tone: 'err', text: `Could not change ${c.name}.` })
    }
  }

  const toggleSftp = async (c: SftpConnectionDto, active: boolean) => {
    try {
      await (active ? sftpConnectionsApi.activate(c.id) : sftpConnectionsApi.deactivate(c.id))
      setNotice({ tone: 'ok', text: `${c.name} turned ${active ? 'on' : 'off'}.` })
      await sftps.reload()
    } catch {
      setNotice({ tone: 'err', text: `Could not change ${c.name}.` })
    }
  }

  const toggleFtps = async (c: FtpsConnectionDto, active: boolean) => {
    try {
      await (active ? ftpsConnectionsApi.activate(c.id) : ftpsConnectionsApi.deactivate(c.id))
      setNotice({ tone: 'ok', text: `${c.name} turned ${active ? 'on' : 'off'}.` })
      await ftps.reload()
    } catch {
      setNotice({ tone: 'err', text: `Could not change ${c.name}.` })
    }
  }

  const toggleSharePoint = async (c: SharePointConnectionDto, active: boolean) => {
    try {
      await (active ? sharePointConnectionsApi.activate(c.id) : sharePointConnectionsApi.deactivate(c.id))
      setNotice({ tone: 'ok', text: `${c.name} turned ${active ? 'on' : 'off'}.` })
      await sharePoints.reload()
    } catch {
      setNotice({ tone: 'err', text: `Could not change ${c.name}.` })
    }
  }

  const toggleAzureBlob = async (c: AzureBlobConnectionDto, active: boolean) => {
    try {
      await (active ? azureBlobConnectionsApi.activate(c.id) : azureBlobConnectionsApi.deactivate(c.id))
      setNotice({ tone: 'ok', text: `${c.name} turned ${active ? 'on' : 'off'}.` })
      await azureBlobs.reload()
    } catch {
      setNotice({ tone: 'err', text: `Could not change ${c.name}.` })
    }
  }

  const toggleS3 = async (c: S3ConnectionDto, active: boolean) => {
    try {
      await (active ? s3ConnectionsApi.activate(c.id) : s3ConnectionsApi.deactivate(c.id))
      setNotice({ tone: 'ok', text: `${c.name} turned ${active ? 'on' : 'off'}.` })
      await s3.reload()
    } catch {
      setNotice({ tone: 'err', text: `Could not change ${c.name}.` })
    }
  }

  const togglePrinter = async (c: PrinterConnectionDto, active: boolean) => {
    try {
      await (active ? printerConnectionsApi.activate(c.id) : printerConnectionsApi.deactivate(c.id))
      setNotice({ tone: 'ok', text: `${c.name} turned ${active ? 'on' : 'off'}.` })
      await printers.reload()
    } catch {
      setNotice({ tone: 'err', text: `Could not change ${c.name}.` })
    }
  }

  const toggleAi = async (c: AiConnectionDto, active: boolean) => {
    try {
      await (active ? aiConnectionsApi.activate(c.id) : aiConnectionsApi.deactivate(c.id))
      setNotice({ tone: 'ok', text: `${c.name} turned ${active ? 'on' : 'off'}.` })
      await ais.reload()
    } catch {
      setNotice({ tone: 'err', text: `Could not change ${c.name}.` })
    }
  }

  const toggleSignature = async (c: SignatureConnectionDto, active: boolean) => {
    try {
      await (active ? signatureConnectionsApi.activate(c.id) : signatureConnectionsApi.deactivate(c.id))
      setNotice({ tone: 'ok', text: `${c.name} turned ${active ? 'on' : 'off'}.` })
      await signatures.reload()
    } catch {
      setNotice({ tone: 'err', text: `Could not change ${c.name}.` })
    }
  }

  const relayNames = [...relays.map((r) => r.name), ...dbs.connections.map((c) => c.name), ...apis.connections.map((c) => c.name), ...smss.connections.map((c) => c.name), ...mailboxes.connections.map((c) => c.name), ...sftps.connections.map((c) => c.name), ...ftps.connections.map((c) => c.name), ...sharePoints.connections.map((c) => c.name), ...azureBlobs.connections.map((c) => c.name), ...s3.connections.map((c) => c.name), ...printers.connections.map((c) => c.name), ...ais.connections.map((c) => c.name), ...signatures.connections.map((c) => c.name)]

  return (
    <div className="px-5 py-4">
      <div className="mb-2 flex flex-wrap items-start gap-3">
        <p className="max-w-3xl min-w-64 flex-1 text-ink-2">
          <span className="text-ink-3">Every external system in one place: what it does, its credentials, and where it’s used. Workflow steps reference a connection by name — secrets never enter a workflow.</span>
        </p>
        <div className="flex gap-2">
          <Button type="button" variant="primary" onClick={() => setEditing('new')}>
            <Plus />
            New connection
          </Button>
        </div>
      </div>

      <div role="status" className="min-h-6 text-[13px]">
        {notice && <span className={notice.tone === 'ok' ? 'text-ink-2' : 'text-err'}>{notice.text}</span>}
      </div>

      {CONNECTION_GROUPS.map((group) => {
        const items = connections.filter((c) => c.group === group.name)
        const groupRelays = group.name === 'Delivery channels' ? relays : []
        const groupDbs = group.name === 'Data sources' ? dbs.connections : []
        const groupApis = group.name === 'Data sources' ? apis.connections : []
        const groupSms = group.name === 'Delivery channels' ? smss.connections : []
        const groupMailboxes = group.name === 'Data sources' ? mailboxes.connections : []
        const groupSftps = group.name === 'Delivery channels' ? sftps.connections : []
        const groupFtps = group.name === 'Data sources' ? ftps.connections : []
        const groupSharePoint = group.name === 'Data sources' ? sharePoints.connections : []
        const groupAzureBlob = group.name === 'Data sources' ? azureBlobs.connections : []
        const groupS3 = group.name === 'Data sources' ? s3.connections : []
        const groupPrinters = group.name === 'Delivery channels' ? printers.connections : []
        const groupAis = group.name === 'AI models' ? ais.connections : []
        const groupSignatures = group.name === 'Delivery channels' ? signatures.connections : []
        // Always shown to administrators: otherwise nothing on this page says that AI providers can be added (ADR 0088).
        const emptyAi = group.name === AI_GROUP && administer && !ais.loadError && items.length === 0 && groupAis.length === 0
        if (!emptyAi && items.length === 0 && groupRelays.length === 0 && groupDbs.length === 0 && groupApis.length === 0 && groupSms.length === 0 && groupMailboxes.length === 0 && groupSftps.length === 0 && groupFtps.length === 0 && groupSharePoint.length === 0 && groupAzureBlob.length === 0 && groupS3.length === 0 && groupPrinters.length === 0 && groupAis.length === 0 && groupSignatures.length === 0) return null
        return (
          <section key={group.name} aria-labelledby={groupId(group.name)} className="mt-5 first-of-type:mt-0">
            <div className="mb-3 flex items-baseline gap-2.5">
              <h2 id={groupId(group.name)} className="m-0 text-[15.5px] font-semibold">{group.name}</h2>
              <p className="m-0 text-[13px] text-ink-3">{group.description}</p>
            </div>
            {emptyAi && (
              <div className="flex flex-wrap items-center gap-3 rounded-[10px] border border-dashed border-line p-4 text-[13px] text-ink-2">
                <p className="m-0 min-w-64 flex-1">No AI provider yet. Add a local or self-hosted one, or a cloud provider the bank has approved.</p>
                <Button type="button" size="sm" onClick={() => setEditing('new-ai')}>
                  <Plus /> Add AI provider
                </Button>
              </div>
            )}
            <ul className="m-0 grid list-none grid-cols-[repeat(auto-fill,minmax(270px,1fr))] gap-3.5 p-0">
              {groupSms.map((c) => (
                <SmsCard key={c.id} connection={c} onToggle={(active) => void toggleSms(c, active)} onConfigure={() => setEditingSms(c)} />
              ))}
              {groupSftps.map((c) => (
                <SftpCard key={c.id} connection={c} onToggle={(active) => void toggleSftp(c, active)} onConfigure={() => setEditingSftp(c)} />
              ))}
              {groupAis.map((c) => (
                <AiCard key={c.id} connection={c} onToggle={(active) => void toggleAi(c, active)} onConfigure={() => setEditingAi(c)} />
              ))}
              {groupPrinters.map((c) => (
                <PrinterCard key={c.id} connection={c} onToggle={(active) => void togglePrinter(c, active)} onConfigure={() => setEditingPrinter(c)} />
              ))}
              {groupSignatures.map((c) => (
                <SignatureCard key={c.id} connection={c} onToggle={(active) => void toggleSignature(c, active)} onConfigure={() => setEditingSignature(c)} />
              ))}
              {groupMailboxes.map((c) => (
                <MailboxCard key={c.id} connection={c} onToggle={(active) => void toggleMailbox(c, active)} onConfigure={() => setEditingMailbox(c)} />
              ))}
              {groupFtps.map((c) => (
                <FtpsCard key={c.id} connection={c} onToggle={(active) => void toggleFtps(c, active)} onConfigure={() => setEditingFtps(c)} />
              ))}
              {groupSharePoint.map((c) => (
                <SharePointCard key={c.id} connection={c} onToggle={(active) => void toggleSharePoint(c, active)} onConfigure={() => setEditingSharePoint(c)} />
              ))}
              {groupAzureBlob.map((c) => (
                <AzureBlobCard key={c.id} connection={c} onToggle={(active) => void toggleAzureBlob(c, active)} onConfigure={() => setEditingAzureBlob(c)} />
              ))}
              {groupS3.map((c) => (
                <S3Card key={c.id} connection={c} onToggle={(active) => void toggleS3(c, active)} onConfigure={() => setEditingS3(c)} />
              ))}
              {groupApis.map((c) => (
                <ApiCard key={c.id} connection={c} onToggle={(active) => void toggleApi(c, active)} onConfigure={() => setEditingApi(c)} />
              ))}
              {groupDbs.map((c) => (
                <DatabaseCard key={c.id} connection={c} onToggle={(active) => void toggleDb(c, active)} onConfigure={() => setEditingDb(c)} />
              ))}
              {groupRelays.map((r) => (
                <RelayCard key={r.id} relay={r} onToggle={(active) => void toggleRelay(r, active)} onConfigure={() => setEditingRelay(r)} />
              ))}
              {items.map((c) => {
                const status = displayStatus(c)
                return (
                  <li key={c.id} className={`flex flex-col gap-3 rounded-[10px] border border-line bg-surface p-4 ${c.enabled ? '' : 'opacity-70'}`}>
                    <div className="flex items-center gap-3">
                      <div aria-hidden="true" className="grid size-[38px] flex-none place-items-center rounded-[9px] text-[13px] font-bold text-white" style={{ background: c.color }}>
                        {c.abbr}
                      </div>
                      <div className="min-w-0 flex-1">
                        <h3 className="m-0 text-[14.5px] font-semibold">{c.name}</h3>
                        <div className="text-xs text-ink-3">{c.category}</div>
                      </div>
                      <Switch checked={c.enabled} onCheckedChange={(v) => toggle(c.id, v)} label={`Enable ${c.name}`} hideLabel />
                    </div>
                    <p className="m-0 text-[13px] text-ink-2">{c.description}</p>
                    <dl className="m-0 mt-auto flex items-baseline justify-between gap-3 text-[12.5px]">
                      <dt className="text-ink-3">Credential</dt>
                      <dd className="m-0 min-w-0 text-right font-mono text-[11.5px] break-words text-ink-2">
                        {c.auth} · {c.endpoint}
                      </dd>
                    </dl>
                    <div className="flex flex-wrap items-center gap-2 text-[12.5px] text-ink-3">
                      <StatusPill tone={status.tone}>{status.label}</StatusPill>
                      <span>{status.detail}</span>
                      {c.usedBySteps > 0 && (
                        <span className="rounded border border-line bg-surface-2 px-1.5 py-px text-xs text-ink-2">
                          used by {c.usedBySteps} {c.usedBySteps === 1 ? 'step' : 'steps'}
                        </span>
                      )}
                      <Button type="button" size="sm" className="ml-auto" onClick={() => setEditing(c)} aria-label={`Configure ${c.name}`}>
                        Configure
                      </Button>
                    </div>
                  </li>
                )
              })}
            </ul>
          </section>
        )
      })}

      {(loadError || dbs.loadError || apis.loadError || smss.loadError || mailboxes.loadError || sftps.loadError || ftps.loadError || sharePoints.loadError || azureBlobs.loadError || s3.loadError || printers.loadError || ais.loadError || signatures.loadError) && <p role="alert" className="mt-4 text-[13px] text-err">Could not load the email, database, API, SMS, mailbox, SFTP, FTPS, SharePoint, Azure Blob, Amazon S3, printer, AI or e-signature connections.</p>}

      <p className="mt-6 text-xs text-ink-3">Prototype: these connections are synthetic, kept in this browser only, and the test is simulated. No external service is contacted and no secret is stored. The exceptions are an email connection (authentication SMTP credentials), a database connection (authentication Database login) an API connection (authentication HTTP API), an SMS connection (authentication SMS (Brevo)), a mailbox connection (authentication Mailbox (Email inbox)), an SFTP connection (authentication SFTP (SSH)), an FTPS connection (authentication FTPS (FTP over TLS)), a SharePoint connection (authentication SharePoint Online), an Azure Blob connection (authentication Azure Blob Storage), an Amazon S3 connection (authentication Amazon S3), a printer (authentication Printer (IPP)), an AI connection (authentication AI provider) and an e-signature connection (authentication E-signature (DocuSign)): they are real, stored on the server, and their passwords and keys are encrypted and never shown again.</p>

      {editing && (
        <ConnectionDialog
          key={creating ? editing : editing.id}
          connection={creating ? null : editing}
          startAuth={editing === 'new-ai' ? AI_AUTH : undefined}
          existingNames={[...connections.filter((c) => creating || c.id !== editing.id).map((c) => c.name), ...relayNames]}
          onSave={save}
          onApiCreated={(name) => {
            setEditing(null)
            setNotice({ tone: 'ok', text: `API connection “${name}” created.` })
            void apis.reload()
          }}
          onMailboxCreated={(name) => {
            setEditing(null)
            setNotice({ tone: 'ok', text: `Mailbox connection “${name}” created.` })
            void mailboxes.reload()
          }}
          onSftpCreated={(name) => {
            setEditing(null)
            setNotice({ tone: 'ok', text: `SFTP connection “${name}” created.` })
            void sftps.reload()
          }}
          onFtpsCreated={(name) => {
            setEditing(null)
            setNotice({ tone: 'ok', text: `FTPS connection “${name}” created.` })
            void ftps.reload()
          }}
          onSharePointCreated={(name) => {
            setEditing(null)
            setNotice({ tone: 'ok', text: `SharePoint connection “${name}” created.` })
            void sharePoints.reload()
          }}
          onAzureBlobCreated={(name) => {
            setEditing(null)
            setNotice({ tone: 'ok', text: `Azure Blob connection “${name}” created.` })
            void azureBlobs.reload()
          }}
          onS3Created={(name) => {
            setEditing(null)
            setNotice({ tone: 'ok', text: `Amazon S3 connection “${name}” created.` })
            void s3.reload()
          }}
          onPrinterCreated={(name) => {
            setEditing(null)
            setNotice({ tone: 'ok', text: `Printer connection “${name}” created.` })
            void printers.reload()
          }}
          onAiCreated={(name) => {
            setEditing(null)
            setNotice({ tone: 'ok', text: `AI connection “${name}” created.` })
            void ais.reload()
          }}
          onSignatureCreated={(name) => {
            setEditing(null)
            setNotice({ tone: 'ok', text: `E-signature connection “${name}” created.` })
            void signatures.reload()
          }}
          onSmsCreated={(name) => {
            setEditing(null)
            setNotice({ tone: 'ok', text: `SMS connection “${name}” created.` })
            void smss.reload()
          }}
          onDatabaseCreated={(name) => {
            setEditing(null)
            setNotice({ tone: 'ok', text: `Database connection “${name}” created.` })
            void dbs.reload()
          }}
          onRelayCreated={(name) => {
            setEditing(null)
            setNotice({ tone: 'ok', text: `Email connection “${name}” created.` })
            void reload()
          }}
          onClose={() => setEditing(null)}
        />
      )}

      {editingMailbox && (
        <MailboxEditDialog
          key={editingMailbox.id}
          connection={editingMailbox}
          onClose={() => setEditingMailbox(null)}
          onSaved={async (name) => {
            setEditingMailbox(null)
            setNotice({ tone: 'ok', text: `Settings saved for ${name}.` })
            await mailboxes.reload()
          }}
        />
      )}

      {editingSftp && (
        <SftpEditDialog
          key={editingSftp.id}
          connection={editingSftp}
          onClose={() => setEditingSftp(null)}
          onSaved={async (name) => {
            setEditingSftp(null)
            setNotice({ tone: 'ok', text: `Settings saved for ${name}.` })
            await sftps.reload()
          }}
        />
      )}

      {editingFtps && (
        <FtpsEditDialog
          key={editingFtps.id}
          connection={editingFtps}
          onClose={() => setEditingFtps(null)}
          onSaved={async (name) => {
            setEditingFtps(null)
            setNotice({ tone: 'ok', text: `Settings saved for ${name}.` })
            await ftps.reload()
          }}
        />
      )}

      {editingSharePoint && (
        <SharePointEditDialog
          key={editingSharePoint.id}
          connection={editingSharePoint}
          onClose={() => setEditingSharePoint(null)}
          onSaved={async (name) => {
            setEditingSharePoint(null)
            setNotice({ tone: 'ok', text: `Settings saved for ${name}.` })
            await sharePoints.reload()
          }}
        />
      )}

      {editingAzureBlob && (
        <AzureBlobEditDialog
          key={editingAzureBlob.id}
          connection={editingAzureBlob}
          onClose={() => setEditingAzureBlob(null)}
          onSaved={async (name) => {
            setEditingAzureBlob(null)
            setNotice({ tone: 'ok', text: `Settings saved for ${name}.` })
            await azureBlobs.reload()
          }}
        />
      )}

      {editingS3 && (
        <S3EditDialog
          key={editingS3.id}
          connection={editingS3}
          onClose={() => setEditingS3(null)}
          onSaved={async (name) => {
            setEditingS3(null)
            setNotice({ tone: 'ok', text: `Settings saved for ${name}.` })
            await s3.reload()
          }}
        />
      )}

      {editingAi && (
        <AiEditDialog
          key={editingAi.id}
          connection={editingAi}
          onClose={() => setEditingAi(null)}
          onSaved={async (name) => {
            setEditingAi(null)
            setNotice({ tone: 'ok', text: `Settings saved for ${name}.` })
            await ais.reload()
          }}
        />
      )}

      {editingPrinter && (
        <PrinterEditDialog
          key={editingPrinter.id}
          connection={editingPrinter}
          onClose={() => setEditingPrinter(null)}
          onSaved={async (name) => {
            setEditingPrinter(null)
            setNotice({ tone: 'ok', text: `Settings saved for ${name}.` })
            await printers.reload()
          }}
        />
      )}

      {editingSignature && (
        <SignatureEditDialog
          key={editingSignature.id}
          connection={editingSignature}
          onClose={() => setEditingSignature(null)}
          onSaved={async (name) => {
            setEditingSignature(null)
            setNotice({ tone: 'ok', text: `Settings saved for ${name}.` })
            await signatures.reload()
          }}
        />
      )}

      {editingSms && (
        <SmsEditDialog
          key={editingSms.id}
          connection={editingSms}
          onClose={() => setEditingSms(null)}
          onSaved={async (name) => {
            setEditingSms(null)
            setNotice({ tone: 'ok', text: `Settings saved for ${name}.` })
            await smss.reload()
          }}
        />
      )}

      {editingApi && (
        <ApiEditDialog
          key={editingApi.id}
          connection={editingApi}
          onClose={() => setEditingApi(null)}
          onSaved={async (name) => {
            setEditingApi(null)
            setNotice({ tone: 'ok', text: `Settings saved for ${name}.` })
            await apis.reload()
          }}
        />
      )}

      {editingDb && (
        <DatabaseEditDialog
          key={editingDb.id}
          connection={editingDb}
          onClose={() => setEditingDb(null)}
          onSaved={async (name) => {
            setEditingDb(null)
            setNotice({ tone: 'ok', text: `Settings saved for ${name}.` })
            await dbs.reload()
          }}
        />
      )}

      {editingRelay && (
        <RelayEditDialog
          key={editingRelay.id}
          relay={editingRelay}
          onClose={() => setEditingRelay(null)}
          onSaved={async (name) => {
            setEditingRelay(null)
            setNotice({ tone: 'ok', text: `Settings saved for ${name}.` })
            await reload()
          }}
        />
      )}
    </div>
  )
}
