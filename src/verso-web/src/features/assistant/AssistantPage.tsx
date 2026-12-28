import {
  Activity,
  Archive,
  ExternalLink,
  FileLock2,
  Lock,
  PenTool,
  Plus,
  RotateCw,
  Send,
  Server,
  ShieldCheck,
  Sparkles,
  Workflow,
} from 'lucide-react'
import { useEffect, useRef, useState, type ReactNode } from 'react'
import { Link, useNavigate } from 'react-router'

import { usePermissions, useSession } from '@/app/AuthGate'
import { Button } from '@/components/ui/button'
import { Dialog } from '@/components/ui/dialog'
import { aiProviderName, isCloudProvider } from '@/features/connections/AiFields'
import { assistantApi } from '@/lib/api/assistant'
import { ApiError } from '@/lib/api/client'
import { executionsApi } from '@/lib/api/executions'
import type { AssistantActionDto, AssistantDto, AssistantMessageDto } from '@/lib/api/generated'
import { cn } from '@/lib/utils'

import { AnswerText } from './AnswerText'

export const ASSISTANT_POLL_MS = 1000
/** The Worker waits for the model at most 300 seconds (Assistant:TimeoutSeconds); poll a little longer than that. */
export const ASSISTANT_POLL_LIMIT = 330
/** Failed status checks in a row (server errors, network) before the page gives up. */
export const ASSISTANT_POLL_FAILURES = 20

export const SUGGESTIONS = [
  'Why did today’s runs fail?',
  'Summarise today’s runs per workflow',
  'Which workflows send email, and through which steps?',
  'Draft a second payment reminder for overdue invoices',
  'Translate the payment terms into Greek',
]

const pending = (m: AssistantMessageDto) => m.status === 'Queued' || m.status === 'Running'

/**
 * The Assistant (ADR 0045): questions about this workspace, answered from what the person's role can see by the model an administrator chose: on the bank's own server, or at a cloud provider (ADR 0087), which the page then says.
 * It changes nothing: actions it proposes (open a run, workflow or template; retry a failed run) are applied by the person, a retry after a confirmation.
 */
export function AssistantPage({ pollMs = ASSISTANT_POLL_MS }: { pollMs?: number }) {
  const session = useSession()
  const [state, setState] = useState<AssistantDto | null>(null)
  const [loadError, setLoadError] = useState<string | null>(null)
  const [messages, setMessages] = useState<AssistantMessageDto[]>([])
  const [conversationId, setConversationId] = useState<string | null>(null)
  const [draft, setDraft] = useState('')
  const [error, setError] = useState<string | null>(null)
  const [busy, setBusy] = useState(false)
  const alive = useRef(true)
  const logRef = useRef<HTMLDivElement>(null)

  useEffect(() => {
    alive.current = true
    const controller = new AbortController()
    assistantApi
      .get(controller.signal)
      .then((a) => {
        setState(a)
        setMessages(a.conversation)
        setConversationId(a.conversation.at(-1)?.conversationId ?? null)
      })
      .catch((e: unknown) => {
        if (!controller.signal.aborted) setLoadError(e instanceof Error ? e.message : 'The assistant could not be loaded.')
      })
    return () => {
      alive.current = false
      controller.abort()
    }
  }, [])

  // Keep the newest message in view.
  useEffect(() => {
    const log = logRef.current
    if (log) log.scrollTop = log.scrollHeight
  }, [messages, busy])

  const ask = async (question: string) => {
    const q = question.trim()
    if (!q || busy) return
    setBusy(true)
    setError(null)
    try {
      let m = await assistantApi.ask({ conversationId, question: q })
      if (!alive.current) return
      setDraft('')
      setConversationId(m.conversationId)
      setMessages((all) => [...all, m])
      // A busy server (the model can use all the CPU for minutes) may fail one status check; the answer is
      // kept, so keep asking. A 4xx answer (such as 404) is final.
      let failures = 0
      for (let i = 0; i < ASSISTANT_POLL_LIMIT && pending(m); i++) {
        await new Promise((resolve) => setTimeout(resolve, pollMs))
        if (!alive.current) return
        try {
          m = await assistantApi.message(m.id)
          failures = 0
        } catch (e) {
          if ((e instanceof ApiError && e.status >= 400 && e.status < 500) || ++failures >= ASSISTANT_POLL_FAILURES) throw e
          continue
        }
        const latest = m
        setMessages((all) => all.map((x) => (x.id === latest.id ? latest : x)))
      }
      if (pending(m)) setError('The Worker has not answered yet. Is the Worker running?')
    } catch (e) {
      if (!alive.current) return
      setError(e instanceof ApiError ? e.message : 'The question could not be sent.')
    } finally {
      if (alive.current) setBusy(false)
    }
  }

  const startOver = () => {
    setMessages([])
    setConversationId(null)
    setError(null)
  }

  if (loadError)
    return (
      <p role="alert" className="m-6 rounded-lg bg-err-soft px-3 py-2 text-err">
        {loadError}
      </p>
    )
  if (!state) return <p className="p-6 text-ink-3">Loading the assistant…</p>

  const firstName = session.me.name.split(' ')[0] || session.me.name
  const disabled = !state.enabled || busy

  return (
    <div className="flex min-h-0 flex-1 flex-col lg:flex-row">
      <section aria-label="Conversation" className="flex min-h-[480px] min-w-0 flex-1 flex-col bg-[var(--stage)]">
        <div ref={logRef} className="min-h-0 flex-1 overflow-auto px-4 py-6 md:px-8">
          <div className="mx-auto flex max-w-[860px] flex-col gap-4">
            <BotMessage>
              <p className="my-0">
                Hi {firstName}. I can explain failed runs, describe your templates and workflows, and draft or translate short document texts.
              </p>
              {state.seen.problems24h > 0 ? (
                <p className="mt-1.5 mb-0">
                  There {state.seen.problems24h === 1 ? 'is 1 failed or rejected run' : `are ${state.seen.problems24h} failed or rejected runs`} in the last
                  24 hours. Want me to start there?
                </p>
              ) : null}
            </BotMessage>
            {messages.map((m) => (
              <MessagePair key={m.id} message={m} />
            ))}
          </div>
        </div>

        <div className="flex-none border-t border-line bg-surface px-4 py-3 md:px-8">
          <div className="mx-auto flex max-w-[860px] flex-col gap-2.5">
            {!state.enabled && (
              <p role="status" className="rounded-lg bg-warn-soft px-3 py-2 text-[12.5px] text-warn">
                The assistant is not set up. An administrator sets <code className="font-mono">Assistant:Connection</code> and{' '}
                <code className="font-mono">Assistant:Model</code> in the API configuration.
              </p>
            )}
            <div aria-label="Suggested questions" role="group" className="flex flex-wrap gap-2">
              {SUGGESTIONS.map((s) => (
                <button
                  key={s}
                  type="button"
                  disabled={disabled}
                  onClick={() => void ask(s)}
                  className="rounded-full border border-line bg-surface px-3 py-1 text-[12.5px] text-ink-2 hover:bg-surface-2 hover:text-ink disabled:opacity-50"
                >
                  {s}
                </button>
              ))}
            </div>
            <form
              className="flex flex-col gap-2 rounded-xl border border-line-strong bg-surface px-3 py-2.5 focus-within:border-magenta"
              onSubmit={(e) => {
                e.preventDefault()
                void ask(draft)
              }}
            >
              <textarea
                aria-label="Message"
                rows={2}
                maxLength={2000}
                value={draft}
                disabled={!state.enabled}
                placeholder="Ask about templates, workflows, runs or the archive…"
                onChange={(e) => setDraft(e.target.value)}
                onKeyDown={(e) => {
                  if (e.key === 'Enter' && !e.shiftKey) {
                    e.preventDefault()
                    void ask(draft)
                  }
                }}
                className="w-full resize-none bg-transparent text-[13.5px] outline-none placeholder:text-ink-3"
              />
              <div className="flex items-center gap-2">
                <span className="text-xs text-ink-3">Answers use your workspace data and can be wrong. Changes always need your confirmation.</span>
                <span className="grow" />
                {messages.length > 0 && (
                  <Button type="button" size="sm" variant="ghost" onClick={startOver} disabled={busy}>
                    <Plus /> New conversation
                  </Button>
                )}
                <Button type="submit" size="sm" variant="primary" disabled={disabled || draft.trim() === ''} className="border-magenta bg-magenta">
                  <Send /> {busy ? 'Answering…' : 'Send'}
                </Button>
              </div>
            </form>
            {error && (
              <p role="alert" className="text-[12.5px] text-err">
                {error}
              </p>
            )}
          </div>
        </div>
      </section>

      <aside
        aria-label="Assistant context"
        className="flex w-full flex-none flex-col gap-5 overflow-auto border-t border-line bg-surface p-4 lg:w-[340px] lg:border-t-0 lg:border-l"
      >
        <section>
          <h2 className="mb-2.5 text-[13px] font-semibold">What I can see</h2>
          <ul className="flex flex-col gap-3 text-[12.5px]">
            <Seen icon={<PenTool />} title="Templates" detail={`${state.seen.templates} templates, their data fields`} />
            <Seen icon={<Workflow />} title="Workflows" detail={`${state.seen.workflows} workflows, their steps and settings`} />
            <Seen
              icon={<Activity />}
              title="Runs, last 24 hours"
              detail={`${state.seen.runs24h} runs, ${state.seen.problems24h} failed or rejected`}
            />
            <Seen icon={<Archive />} title="Archive metadata" detail={`${state.seen.archived30d} documents in 30 days; document content is not read`} />
            <Seen
              icon={<FileLock2 />}
              title="Run data"
              detail={state.seen.runData ? 'Of failed and rejected runs, with personal data masked' : 'Not shared for your role'}
            />
          </ul>
        </section>
        <section>
          <h2 className="mb-2.5 text-[13px] font-semibold">Guardrails</h2>
          <ul className="flex flex-col gap-2.5 text-[12.5px] text-ink-2">
            <Guardrail icon={<Lock />}>Personal data is masked before it reaches the model</Guardrail>
            <Guardrail icon={<ShieldCheck />}>Nothing changes until you confirm it, with your own permissions</Guardrail>
            <Guardrail icon={<Server />}>
              {state.provider && isCloudProvider(state.provider)
                ? `Questions and what the assistant can see go to ${aiProviderName(state.provider)}, outside the bank`
                : 'Answers come from your bank’s own model server'}
              {state.model ? ` (${state.model})` : ''}
            </Guardrail>
            <Guardrail icon={<Sparkles />}>Conversations are kept for 24 hours, only for you</Guardrail>
          </ul>
        </section>
      </aside>
    </div>
  )
}

function BotMessage({ children }: { children: ReactNode }) {
  return (
    <div className="flex items-start gap-3">
      <span aria-hidden="true" className="grid size-8 flex-none place-items-center rounded-lg bg-magenta-soft text-magenta [&_svg]:size-4">
        <Sparkles />
      </span>
      <div className="min-w-0 flex-1 text-[13.5px] leading-relaxed">{children}</div>
    </div>
  )
}

function MessagePair({ message: m }: { message: AssistantMessageDto }) {
  return (
    <>
      <div className="flex justify-end">
        <div className="max-w-[80%] rounded-xl rounded-br-sm bg-primary px-3.5 py-2 text-[13.5px] whitespace-pre-wrap text-primary-foreground">
          {m.question}
        </div>
      </div>
      <BotMessage>
        {pending(m) ? (
          <span role="status" aria-label="The assistant is answering" className="inline-flex gap-1 py-2">
            {[0, 1, 2].map((i) => (
              <i key={i} className="size-1.5 animate-pulse rounded-full bg-ink-3" style={{ animationDelay: `${i * 150}ms` }} />
            ))}
          </span>
        ) : m.status === 'Failed' ? (
          <p role="alert" className="my-0 text-err">
            {m.message ?? 'The assistant could not answer.'}
          </p>
        ) : (
          <>
            <AnswerText text={m.answer ?? ''} />
            {m.actions.length > 0 && (
              <div aria-label="Proposed actions" role="group" className="mt-2.5 flex flex-wrap gap-2">
                {m.actions.map((a) => (
                  <ActionButton key={`${a.kind}:${a.id}`} action={a} />
                ))}
              </div>
            )}
          </>
        )}
      </BotMessage>
    </>
  )
}

const OPEN_PATHS: Record<string, string> = { 'open-run': '/executions/', 'open-workflow': '/workflows/', 'open-template': '/templates/' }

/** A proposed action: Open… navigates; Retry run… asks first and retries with the person's own permission (Operate). */
function ActionButton({ action }: { action: AssistantActionDto }) {
  const permissions = usePermissions()
  const navigate = useNavigate()
  const [confirming, setConfirming] = useState(false)
  const [state, setState] = useState<{ kind: 'idle' } | { kind: 'busy' } | { kind: 'done' } | { kind: 'error'; message: string }>({ kind: 'idle' })

  if (action.kind in OPEN_PATHS)
    return (
      <Button size="sm" asChild>
        <Link to={OPEN_PATHS[action.kind] + action.id}>
          <ExternalLink /> {action.label}
        </Link>
      </Button>
    )

  if (action.kind !== 'retry-run' || !permissions.operate) return null

  const retry = async () => {
    setState({ kind: 'busy' })
    try {
      await executionsApi.retry(action.id)
      setState({ kind: 'done' })
      setConfirming(false)
    } catch (e) {
      setState({ kind: 'error', message: e instanceof Error ? e.message : 'Could not retry.' })
    }
  }

  return (
    <>
      <Button size="sm" disabled={state.kind === 'done'} onClick={() => setConfirming(true)} className={cn(state.kind === 'done' && 'text-ok')}>
        <RotateCw /> {state.kind === 'done' ? 'Retry queued' : `${action.label}…`}
      </Button>
      {state.kind === 'done' && (
        <Button size="sm" variant="ghost" onClick={() => void navigate(`/executions/${action.id}`)}>
          Follow the run
        </Button>
      )}
      <Dialog
        open={confirming}
        onOpenChange={setConfirming}
        title="Retry this run?"
        description="The run starts again from the step that failed, with the same data and versions. The assistant proposed it: check that the cause is fixed first."
        footer={
          <>
            <Button onClick={() => setConfirming(false)}>Cancel</Button>
            <Button variant="primary" disabled={state.kind === 'busy'} onClick={() => void retry()}>
              <RotateCw /> Retry run
            </Button>
          </>
        }
      >
        <p className="text-[13px] text-ink-2">{action.label.replace(/^Retry run: /, '')}</p>
        {state.kind === 'error' && (
          <p role="alert" className="mt-2 text-[12.5px] text-err">
            {state.message}
          </p>
        )}
      </Dialog>
    </>
  )
}

function Seen({ icon, title, detail }: { icon: ReactNode; title: string; detail: string }) {
  return (
    <li className="flex gap-2.5">
      <span aria-hidden="true" className="mt-0.5 text-ink-3 [&_svg]:size-4">
        {icon}
      </span>
      <div>
        <div className="font-semibold">{title}</div>
        <div className="text-ink-3">{detail}</div>
      </div>
    </li>
  )
}

function Guardrail({ icon, children }: { icon: ReactNode; children: ReactNode }) {
  return (
    <li className="flex gap-2.5">
      <span aria-hidden="true" className="mt-0.5 text-ok [&_svg]:size-4">
        {icon}
      </span>
      <span>{children}</span>
    </li>
  )
}
