// Auth
export interface AuthStatus {
  authRequired: boolean
  authenticated: boolean
}

export interface LoginBody {
  username?: string
  password: string
}

// Reminders
export type ReminderKind = 'Reminder' | 'Prompt'
export type ReminderStatus = 'Active' | 'Paused' | 'Done'

export interface ReminderDto {
  id: string
  kind: ReminderKind
  when: string
  text: string
  status: ReminderStatus
  nextFire: string
  // Scheduled prompts only: optional pre-run shell command; its stdout is injected into the prompt.
  preScript: string | null
}

export interface RemindersResponse {
  reminders: ReminderDto[]
  scheduledPrompts: ReminderDto[]
  malformedCount: number
}

export interface CreateReminderBody {
  kind: ReminderKind
  when: string
  text: string
  // Applied only when kind is 'Prompt'.
  preScript?: string | null
}

export interface UpdateReminderBody {
  when: string
  text: string
  preScript?: string | null
}

// Prompt
export interface PromptVersionDto {
  id: number
  createdAtUtc: string
  isActive: boolean
  note: string | null
}

export interface PromptResponse {
  activeContent: string
  versions: PromptVersionDto[]
}

export interface SavePromptBody {
  content: string
  note?: string | null
}

// Voice-memo prompt
export interface VoicePromptResponse {
  content: string
}

export interface SaveVoicePromptBody {
  content: string
}

// Voice-memo archive (memos uploaded via the /upload endpoint)
// Which inbound path the audio arrived on: the /upload API, an Apple Voice Memo shared through
// WhatsApp, or a WhatsApp-recorded voice note.
export type VoiceMemoSource = 'upload' | 'apple-memo' | 'whatsapp-voice'

// 'answered' = an agent turn that replied without producing a note (transcript is the record).
export type VoiceMemoStatus = 'pending' | 'filed' | 'raw' | 'failed' | 'answered'

export interface VoiceMemoDto {
  id: number
  createdAtUtc: string
  fileName: string
  source: VoiceMemoSource
  notePath: string | null
  status: VoiceMemoStatus
  // Only set for 'answered' rows; the memo pipelines link a note instead.
  transcript: string | null
  audioBytes: number
  hasAudio: boolean
}

// Mailbox (read-only). Header-derived strings are sender-controlled: render as plain text only.
export type MailDirection = 'inbound' | 'outbound'
// Received: pending → processing → done | skipped | failed. Sent: sending → sent | failed | unknown.
export type MailStatus =
  | 'pending'
  | 'processing'
  | 'done'
  | 'skipped'
  | 'failed'
  | 'sending'
  | 'sent'
  | 'unknown'
export type MailTrust = 'owner' | 'third-party'

export interface MailListItemDto {
  id: number
  direction: MailDirection
  status: MailStatus
  // null on sent mail, where it means nothing
  trust: MailTrust | null
  // claims to be the owner but failed the check
  unverifiedOwner: boolean
  automated: boolean
  from: string | null
  to: string | null
  subject: string | null
  createdAtUtc: string
  sentAtUtc: string | null
  attachmentCount: number
  hasSummary: boolean
  // only for failures
  error: string | null
  // a neutral remark (too complex to read, stored only, …); not a failure
  note: string | null
}

export interface MailListResponse {
  // Mail:Enabled; stored mail stays readable when off
  enabled: boolean
  items: MailListItemDto[]
  nextBeforeId: number | null
}

export interface MailAttachmentDto {
  index: number
  fileName: string
  contentType: string
  bytes: number
}

export interface MailDetailDto {
  id: number
  direction: MailDirection
  status: MailStatus
  trust: MailTrust | null
  unverifiedOwner: boolean
  automated: boolean
  from: string | null
  replyTo: string | null
  to: string | null
  subject: string | null
  envelopeFrom: string | null
  envelopeTo: string | null
  // the sender's own Date header: claimed, display only
  dateHeader: string | null
  createdAtUtc: string
  completedAtUtc: string | null
  sentAtUtc: string | null
  textBody: string | null
  summary: string | null
  attachments: MailAttachmentDto[]
  hasRaw: boolean
  rawBytes: number
  // only for failures
  error: string | null
  // a neutral remark (too complex to read, stored only, …); not a failure
  note: string | null
}

export type MailDraftStatus =
  | 'pending'
  | 'sending'
  | 'sent'
  | 'discarded'
  | 'expired'
  | 'cancelled'
  | 'failed'
  | 'unknown'

// Deliberately no code: drafts are released only on WhatsApp.
export interface MailDraftDto {
  id: number
  status: MailDraftStatus
  recipients: string[]
  subject: string
  body: string
  replyToMailId: number | null
  createdAtUtc: string
  expiresAtUtc: string
  decidedAtUtc: string | null
  sentMailId: number | null
  error: string | null
}

export interface MailDraftListResponse {
  enabled: boolean
  items: MailDraftDto[]
  nextBeforeId: number | null
}

// Agent status
export interface StatusResponse {
  online: boolean
  startedAtUtc: string
}

// Activity
export interface ActivityDto {
  id: number
  timestampUtc: string
  kind: string
  summary: string
  // Raw structured payload recorded with the event (JSON string), e.g. a tool call's arguments.
  // Null when the event carried no detail.
  detail?: string | null
}

// Config (read-only; env-only, applied at startup)
export interface ConfigItemDto {
  group: string
  label: string
  value: string
}

// Workflows (read-only; MAF pipelines, reflected as a node/edge graph)
export interface WorkflowNode {
  id: string
  type: string
  inputs: string[]
  outputs: string[]
  isStart: boolean
}

export interface WorkflowEdge {
  from: string
  to: string
}

export interface WorkflowGraph {
  id: string
  title: string
  description: string
  tags: string[]
  nodes: WorkflowNode[]
  edges: WorkflowEdge[]
  runnable: boolean
  inputLabel: string
}

export interface WorkflowsResponse {
  workflows: WorkflowGraph[]
}

export interface RunWorkflowResponse {
  output: string
}

// System schedules (read-only background jobs)
export interface SystemScheduleDto {
  key: string
  name: string
  icon: string
  description: string
  enabled: boolean
  status: string
  tags: string[]
}

export interface SystemSchedulesResponse {
  schedules: SystemScheduleDto[]
}

// Chat
export interface ChatMessage {
  role: 'user' | 'assistant'
  text: string
  error?: boolean
}

export interface ChatSession {
  // Id of the live agent session, or null when the agent has no current session
  // (fresh start or after a restart).
  sessionId: string | null
}
