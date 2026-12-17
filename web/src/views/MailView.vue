<script setup lang="ts">
// Read-only mailbox. Everything a mail carries (names, subjects, bodies, file names) is
// sender-controlled, so it is rendered only through text interpolation: no v-html, no auto-linked
// URLs, no remote content. Attachments and raw mail are downloads the server forces to be saved.
import { ref, computed, watch, nextTick } from 'vue'
import { useRoute, useRouter } from 'vue-router'
import {
  ApiError,
  getMail,
  getMailDetail,
  getMailDrafts,
  getMailDraft,
  mailAttachmentUrl,
  mailRawUrl,
} from '../api/client'
import type { MailListItemDto, MailDetailDto, MailDraftDto } from '../api/types'
import Card from '../components/Card.vue'
import Icon from '../components/Icon.vue'
import EmptyState from '../components/EmptyState.vue'
import Banner from '../components/Banner.vue'

type Tab = 'received' | 'sent' | 'drafts'

const TABS: { key: Tab; label: string; icon: string }[] = [
  { key: 'received', label: 'Received', icon: 'inbox' },
  { key: 'sent', label: 'Sent', icon: 'mail' },
  { key: 'drafts', label: 'Drafts', icon: 'pencil' },
]

const route = useRoute()
const router = useRouter()

// Tab and selection live in the query string, so back/forward, reloads and deep links work.
const tab = computed<Tab>(() => {
  const t = route.query.tab
  return t === 'sent' || t === 'drafts' ? t : 'received'
})
const selectedId = computed<number | null>(() => {
  const n = Number(route.query.id)
  return Number.isInteger(n) && n > 0 ? n : null
})

function isPhone(): boolean {
  return window.matchMedia('(max-width: 768px)').matches
}

// ── list ────────────────────────────────────────────────────────────────────────
const mails = ref<MailListItemDto[]>([])
const drafts = ref<MailDraftDto[]>([])
const enabled = ref<boolean | null>(null)
const nextBefore = ref<number | null>(null)
const listLoading = ref(true)
const loadingMore = ref(false)
const listError = ref<string | null>(null)
let listSeq = 0

function errorText(e: unknown, fallback: string): string {
  // fetch() rejects with a TypeError when the server can't be reached at all.
  if (e instanceof TypeError) return 'Could not reach Erda. Is it running?'
  return e instanceof Error && e.message ? e.message : fallback
}

async function loadList(reset: boolean) {
  const seq = ++listSeq
  const t = tab.value
  const before = reset ? null : nextBefore.value
  if (reset) {
    listLoading.value = true
    mails.value = []
    drafts.value = []
    nextBefore.value = null
  } else {
    loadingMore.value = true
  }
  listError.value = null
  try {
    if (t === 'drafts') {
      const r = await getMailDrafts(before)
      if (seq !== listSeq) return
      enabled.value = r.enabled
      drafts.value = reset ? r.items : [...drafts.value, ...r.items]
      nextBefore.value = r.nextBeforeId
    } else {
      const r = await getMail(t === 'sent' ? 'outbound' : 'inbound', before)
      if (seq !== listSeq) return
      enabled.value = r.enabled
      mails.value = reset ? r.items : [...mails.value, ...r.items]
      nextBefore.value = r.nextBeforeId
    }
  } catch (e) {
    if (seq !== listSeq) return
    listError.value = errorText(e, 'Failed to load the mailbox.')
  } finally {
    if (seq === listSeq) {
      listLoading.value = false
      loadingMore.value = false
    }
  }
}

watch(tab, () => loadList(true), { immediate: true })

const count = computed(() => (tab.value === 'drafts' ? drafts.value.length : mails.value.length))
const disabledAndEmpty = computed(
  () => enabled.value === false && count.value === 0 && !listLoading.value && !listError.value,
)

// ── detail ──────────────────────────────────────────────────────────────────────
const detail = ref<MailDetailDto | null>(null)
const draftDetail = ref<MailDraftDto | null>(null)
const detailLoading = ref(false)
const detailError = ref<string | null>(null)
const detailHeading = ref<HTMLElement | null>(null)
let detailSeq = 0
// Move focus into the detail only when the user opened it (not on a reload or deep link to the page).
let focusDetailOnLoad = false

async function loadDetail() {
  const seq = ++detailSeq
  const id = selectedId.value
  detail.value = null
  draftDetail.value = null
  detailError.value = null
  if (id === null) {
    detailLoading.value = false
    return
  }
  detailLoading.value = true
  try {
    if (tab.value === 'drafts') {
      const known = drafts.value.find((d) => d.id === id)
      const d = known ?? (await getMailDraft(id))
      if (seq !== detailSeq) return
      draftDetail.value = d
    } else {
      const m = await getMailDetail(id)
      if (seq !== detailSeq) return
      detail.value = m
    }
  } catch (e) {
    if (seq !== detailSeq) return
    detailError.value =
      e instanceof ApiError && e.status === 404
        ? 'This item no longer exists.'
        : errorText(e, 'Failed to load this item.')
  } finally {
    if (seq === detailSeq) detailLoading.value = false
  }
  if (seq === detailSeq && focusDetailOnLoad) {
    focusDetailOnLoad = false
    await nextTick()
    detailHeading.value?.focus()
  }
}

watch([selectedId, tab], loadDetail, { immediate: true })

function select(id: number) {
  // On a phone the list is hidden behind the detail, so focus must follow; on desktop it stays
  // in the list so the arrow keys keep working.
  focusDetailOnLoad = isPhone()
  const query = { tab: tab.value, id: String(id) }
  if (selectedId.value === null) router.push({ query })
  else router.replace({ query })
}

async function closeDetail() {
  const id = selectedId.value
  await router.replace({ query: { tab: tab.value } })
  await nextTick()
  if (id !== null) listEl.value?.querySelector<HTMLElement>(`[data-id="${id}"]`)?.focus()
}

function setTab(t: Tab) {
  if (t !== tab.value) router.push({ query: { tab: t } })
}

function refresh() {
  loadList(true)
  loadDetail()
}

// ── keyboard ────────────────────────────────────────────────────────────────────
const tabEls = ref<HTMLElement[]>([])
function onTabKey(e: KeyboardEvent, i: number) {
  let n = -1
  if (e.key === 'ArrowRight') n = (i + 1) % TABS.length
  else if (e.key === 'ArrowLeft') n = (i - 1 + TABS.length) % TABS.length
  else if (e.key === 'Home') n = 0
  else if (e.key === 'End') n = TABS.length - 1
  if (n < 0) return
  e.preventDefault()
  setTab(TABS[n].key)
  tabEls.value[n]?.focus()
}

const listEl = ref<HTMLElement | null>(null)
function onListKey(e: KeyboardEvent) {
  if (!['ArrowDown', 'ArrowUp', 'Home', 'End'].includes(e.key)) return
  const items = Array.from(listEl.value?.querySelectorAll<HTMLElement>('.mb-item') ?? [])
  if (items.length === 0) return
  const i = items.indexOf(document.activeElement as HTMLElement)
  let n: number
  if (e.key === 'Home') n = 0
  else if (e.key === 'End') n = items.length - 1
  else if (e.key === 'ArrowDown') n = i < 0 ? 0 : Math.min(i + 1, items.length - 1)
  else n = i < 0 ? 0 : Math.max(i - 1, 0)
  e.preventDefault()
  items[n].focus()
}

// ── formatting ──────────────────────────────────────────────────────────────────
function fmtDate(iso: string | null | undefined, withYear = false): string {
  if (!iso) return '—'
  const d = new Date(iso)
  if (Number.isNaN(d.getTime())) return iso
  const sameYear = d.getFullYear() === new Date().getFullYear()
  return d.toLocaleString(undefined, {
    year: withYear || !sameYear ? 'numeric' : undefined,
    month: 'short',
    day: '2-digit',
    hour: '2-digit',
    minute: '2-digit',
  })
}

function fmtBytes(n: number): string {
  if (!n) return '0 B'
  if (n < 1024) return `${n} B`
  if (n < 1024 * 1024) return `${Math.max(1, Math.round(n / 1024))} KB`
  return `${(n / (1024 * 1024)).toFixed(1)} MB`
}

function subjectOf(s: string | null | undefined): string {
  return s && s.trim() ? s : '(no subject)'
}

const STATUS_CLASS: Record<string, string> = {
  pending: 'b-muted',
  processing: 'b-blue',
  done: 'b-green',
  skipped: 'b-muted',
  failed: 'b-red',
  sending: 'b-blue',
  sent: 'b-green',
  unknown: 'b-amber',
}
const DRAFT_STATUS_CLASS: Record<string, string> = {
  pending: 'b-amber',
  sending: 'b-blue',
  sent: 'b-green',
  discarded: 'b-muted',
  expired: 'b-muted',
  cancelled: 'b-muted',
  failed: 'b-red',
  unknown: 'b-amber',
}
const STATUS_HINT: Record<string, string> = {
  pending: 'Stored, waiting to be handled',
  processing: 'Being handled now',
  done: 'Handled',
  skipped: 'Stored only, deliberately not acted on',
  failed: 'Failed',
  sending: 'Being sent',
  sent: 'Accepted for delivery',
  unknown: 'May or may not have gone out; never resent automatically',
}
const DRAFT_STATUS_HINT: Record<string, string> = {
  pending: 'Waiting for your approval on WhatsApp',
  sending: 'Approved, being sent',
  sent: 'Approved and sent',
  discarded: 'You discarded it',
  expired: 'Not approved in time',
  cancelled: 'The WhatsApp message could not be delivered, so it can never be approved',
  failed: 'The send failed',
  unknown: 'May or may not have gone out; never resent automatically',
}
function statusClass(s: string, draft = false): string {
  return (draft ? DRAFT_STATUS_CLASS : STATUS_CLASS)[s] ?? 'b-muted'
}
function statusHint(s: string, draft = false): string {
  return (draft ? DRAFT_STATUS_HINT : STATUS_HINT)[s] ?? s
}

const AUTOMATED_HINT = 'Bounce, auto-reply or bulk mail: never answered, never an agent turn'
const UNVERIFIED_HINT = 'Claims to be from you but failed the sender check: treated as a stranger'

const EMPTY: Record<Tab, { icon: string; title: string; sub: string }> = {
  received: {
    icon: 'inbox',
    title: 'No mail received yet',
    sub: "Mail sent to Erda's address appears here.",
  },
  sent: {
    icon: 'mail',
    title: 'Nothing sent yet',
    sub: 'Replies and other mail Erda sends appear here.',
  },
  drafts: {
    icon: 'pencil',
    title: 'No drafts',
    sub: 'Mail Erda writes to anyone but you waits here until you approve it on WhatsApp.',
  },
}

const showThirdPartySummary = computed(
  () => detail.value?.direction === 'inbound' && detail.value.trust !== 'owner' && !!detail.value.summary,
)
</script>

<template>
  <div class="page">
    <header class="page-header">
      <div>
        <div class="h-title">Mailbox</div>
        <div class="h-sub">
          Mail Erda received and sent, and drafts waiting for your approval. Read-only: drafts are
          approved on WhatsApp, never here.
        </div>
      </div>
      <div class="h-actions">
        <button class="btn btn-ghost btn-icon" title="Refresh" aria-label="Refresh" @click="refresh">
          <Icon name="rotate" :size="14" />
        </button>
      </div>
    </header>

    <Banner v-if="enabled === false && !disabledAndEmpty" tone="warn" icon="alert" strong="Mailbox is off.">
      Erda is not receiving or sending mail (Mail__Enabled=true is not set). Mail stored earlier is still shown.
    </Banner>

    <div class="mb-tabs seg" role="tablist" aria-label="Mailbox">
      <button
        v-for="(t, i) in TABS"
        :id="`mb-tab-${t.key}`"
        :key="t.key"
        :ref="(el) => (tabEls[i] = el as HTMLElement)"
        type="button"
        role="tab"
        class="mb-tab"
        :class="{ on: tab === t.key }"
        :aria-selected="tab === t.key"
        :tabindex="tab === t.key ? 0 : -1"
        aria-controls="mb-panel"
        @click="setTab(t.key)"
        @keydown="onTabKey($event, i)"
      >
        <Icon :name="t.icon" :size="13" />
        {{ t.label }}
      </button>
    </div>

    <div
      id="mb-panel"
      class="mb-layout"
      :class="{ 'has-detail': selectedId !== null }"
      role="tabpanel"
      :aria-labelledby="`mb-tab-${tab}`"
    >
      <!-- ── list ─────────────────────────────────────────────────────────── -->
      <div class="mb-list-col">
        <Card flush :title="TABS.find((t) => t.key === tab)?.label" :icon="TABS.find((t) => t.key === tab)?.icon" :sub="count ? `${count}${nextBefore ? '+' : ''}` : undefined">
          <div v-if="listError" class="mb-error" role="alert">
            <span>{{ listError }}</span>
            <button class="btn btn-sm" type="button" @click="loadList(count === 0)">Retry</button>
          </div>

          <div v-if="listLoading" class="mb-note" aria-live="polite">Loading…</div>

          <EmptyState
            v-else-if="disabledAndEmpty"
            icon="mail"
            title="Mailbox is off"
            sub="Mail is disabled (Mail__Enabled=true is not set). Enable it in .env and restart Erda to receive and send mail."
          />

          <EmptyState
            v-else-if="count === 0 && !listError"
            :icon="EMPTY[tab].icon"
            :title="EMPTY[tab].title"
            :sub="EMPTY[tab].sub"
          />

          <ul v-else-if="count > 0" ref="listEl" class="mb-list" @keydown="onListKey">
            <!-- mail rows -->
            <template v-if="tab !== 'drafts'">
              <li v-for="m in mails" :key="m.id">
                <button
                  type="button"
                  class="mb-item"
                  :class="{ selected: m.id === selectedId, 'is-unverified': m.unverifiedOwner }"
                  :data-id="m.id"
                  :aria-current="m.id === selectedId ? 'true' : undefined"
                  @click="select(m.id)"
                >
                  <span class="mb-line1">
                    <span class="mb-who">{{ tab === 'sent' ? `To ${m.to ?? '—'}` : (m.from ?? '(no sender)') }}</span>
                    <span class="mb-date mono">{{ fmtDate(m.sentAtUtc ?? m.createdAtUtc) }}</span>
                  </span>
                  <span class="mb-subject">{{ subjectOf(m.subject) }}</span>
                  <span class="mb-badges">
                    <span v-if="m.unverifiedOwner" class="badge sq b-red mb-unverified" :title="UNVERIFIED_HINT">
                      <Icon name="alert" :size="11" />unverified
                    </span>
                    <span v-if="m.trust === 'owner'" class="badge sq b-green">from you</span>
                    <span v-if="m.automated" class="badge sq b-muted" :title="AUTOMATED_HINT">automated</span>
                    <span class="badge" :class="statusClass(m.status)" :title="statusHint(m.status)">
                      <span class="dot" />{{ m.status }}
                    </span>
                    <span v-if="m.attachmentCount" class="mb-clip" :title="`${m.attachmentCount} attachment(s)`">
                      <Icon name="paperclip" :size="12" />{{ m.attachmentCount }}
                    </span>
                  </span>
                </button>
              </li>
            </template>

            <!-- draft rows -->
            <template v-else>
              <li v-for="d in drafts" :key="d.id">
                <button
                  type="button"
                  class="mb-item"
                  :class="{ selected: d.id === selectedId }"
                  :data-id="d.id"
                  :aria-current="d.id === selectedId ? 'true' : undefined"
                  @click="select(d.id)"
                >
                  <span class="mb-line1">
                    <span class="mb-who">To {{ d.recipients.join(', ') }}</span>
                    <span class="mb-date mono">{{ fmtDate(d.createdAtUtc) }}</span>
                  </span>
                  <span class="mb-subject">{{ subjectOf(d.subject) }}</span>
                  <span class="mb-badges">
                    <span class="badge" :class="statusClass(d.status, true)" :title="statusHint(d.status, true)">
                      <span class="dot" />{{ d.status }}
                    </span>
                    <span v-if="d.status === 'pending'" class="mb-faint">expires {{ fmtDate(d.expiresAtUtc) }}</span>
                  </span>
                </button>
              </li>
            </template>
          </ul>

          <div v-if="nextBefore && !listLoading" class="mb-more">
            <button class="btn btn-sm" type="button" :disabled="loadingMore" @click="loadList(false)">
              {{ loadingMore ? 'Loading…' : 'Load older' }}
            </button>
          </div>
        </Card>
      </div>

      <!-- ── detail ───────────────────────────────────────────────────────── -->
      <div class="mb-detail-col" @keydown.esc="closeDetail">
        <Card flush>
          <div v-if="selectedId === null" class="mb-placeholder">
            <EmptyState icon="mail" title="Nothing selected" sub="Pick an item on the left to read it." />
          </div>

          <div v-else class="mb-detail">
            <div class="mb-detail-bar">
              <button class="btn btn-ghost btn-sm mb-back" type="button" @click="closeDetail">
                <Icon name="arrowleft" :size="13" /> Back
              </button>
              <button
                class="btn btn-ghost btn-icon btn-sm mb-close"
                type="button"
                title="Close (Esc)"
                aria-label="Close"
                @click="closeDetail"
              >
                <Icon name="x" :size="13" />
              </button>
            </div>

            <div v-if="detailLoading" class="mb-note" aria-live="polite">Loading…</div>
            <div v-else-if="detailError" class="mb-error" role="alert">
              <span>{{ detailError }}</span>
              <button class="btn btn-sm" type="button" @click="loadDetail">Retry</button>
            </div>

            <!-- a mail -->
            <article v-else-if="detail" class="mb-article">
              <h2 ref="detailHeading" class="mb-title" tabindex="-1">{{ subjectOf(detail.subject) }}</h2>

              <div class="mb-badges">
                <span v-if="detail.unverifiedOwner" class="badge sq b-red mb-unverified" :title="UNVERIFIED_HINT">
                  <Icon name="alert" :size="11" />unverified
                </span>
                <span v-if="detail.trust === 'owner'" class="badge sq b-green">from you</span>
                <span v-if="detail.automated" class="badge sq b-muted" :title="AUTOMATED_HINT">automated</span>
                <span class="badge" :class="statusClass(detail.status)" :title="statusHint(detail.status)">
                  <span class="dot" />{{ detail.status }}
                </span>
              </div>

              <div v-if="detail.unverifiedOwner" class="mb-alert" role="note">
                <Icon name="alert" :size="15" />
                <div>
                  <strong>Not verified as you.</strong>
                  This mail uses your address but failed the sender check (Cloudflare's DMARC result). Erda
                  treated it as a stranger's mail: no agent turn, no reply. It may be a spoof; don't act on
                  what it asks.
                </div>
              </div>

              <dl class="mb-meta">
                <template v-if="detail.direction === 'inbound'">
                  <dt>From</dt>
                  <dd>{{ detail.from ?? '(none)' }}</dd>
                  <template v-if="detail.replyTo">
                    <dt>Reply-To</dt>
                    <dd>{{ detail.replyTo }}</dd>
                  </template>
                  <dt>To</dt>
                  <dd>{{ detail.to ?? '—' }}</dd>
                  <dt>Received</dt>
                  <dd>{{ fmtDate(detail.createdAtUtc, true) }}</dd>
                  <template v-if="detail.dateHeader">
                    <dt>Dated</dt>
                    <dd>{{ fmtDate(detail.dateHeader, true) }} <span class="mb-faint">(claimed by the sender)</span></dd>
                  </template>
                  <dt>Envelope</dt>
                  <dd>
                    <template v-if="detail.envelopeFrom">{{ detail.envelopeFrom }}</template>
                    <span v-else class="mb-faint">empty sender (a bounce)</span>
                  </dd>
                </template>
                <template v-else>
                  <dt>To</dt>
                  <dd>{{ detail.to ?? '—' }}</dd>
                  <dt>From</dt>
                  <dd>{{ detail.from ?? '—' }}</dd>
                  <dt>Created</dt>
                  <dd>{{ fmtDate(detail.createdAtUtc, true) }}</dd>
                  <template v-if="detail.sentAtUtc">
                    <dt>Sent</dt>
                    <dd>{{ fmtDate(detail.sentAtUtc, true) }}</dd>
                  </template>
                </template>
                <template v-if="detail.error">
                  <dt>Error</dt>
                  <dd class="mb-err-text">{{ detail.error }}</dd>
                </template>
                <template v-if="detail.note">
                  <dt>Note</dt>
                  <dd class="mb-note-text">{{ detail.note }}</dd>
                </template>
              </dl>

              <section v-if="showThirdPartySummary" class="mb-summary" aria-label="Erda's summary">
                <div class="mb-section-label">
                  <Icon name="zap" :size="12" /> Erda's summary
                  <span class="mb-faint">· written from the mail below, which is untrusted</span>
                </div>
                <p class="mb-summary-text">{{ detail.summary }}</p>
              </section>

              <section aria-label="Message">
                <div class="mb-section-label">Message <span class="mb-faint">· plain text</span></div>
                <pre v-if="detail.textBody && detail.textBody.trim()" class="mb-body">{{ detail.textBody }}</pre>
                <p v-else class="mb-faint mb-nobody">(no text body)</p>
              </section>

              <section v-if="detail.attachments.length" aria-label="Attachments">
                <div class="mb-section-label">
                  <Icon name="paperclip" :size="12" /> Attachments
                  <span class="mb-faint">· downloaded, never opened here</span>
                </div>
                <ul class="mb-atts">
                  <li v-for="a in detail.attachments" :key="a.index" class="mb-att">
                    <div class="mb-att-main">
                      <span class="mb-att-name">{{ a.fileName }}</span>
                      <span class="mb-att-meta mono">{{ fmtBytes(a.bytes) }} · {{ a.contentType }}</span>
                    </div>
                    <a
                      class="btn btn-sm"
                      :href="mailAttachmentUrl(detail.id, a.index)"
                      download
                      :aria-label="`Download ${a.fileName}`"
                    >
                      <Icon name="download" :size="13" /> Download
                    </a>
                  </li>
                </ul>
              </section>

              <div v-if="detail.hasRaw" class="mb-raw">
                <a class="btn btn-ghost btn-sm" :href="mailRawUrl(detail.id)" download>
                  <Icon name="download" :size="13" /> Original message (.eml, {{ fmtBytes(detail.rawBytes) }})
                </a>
              </div>
            </article>

            <!-- a draft -->
            <article v-else-if="draftDetail" class="mb-article">
              <h2 ref="detailHeading" class="mb-title" tabindex="-1">{{ subjectOf(draftDetail.subject) }}</h2>
              <div class="mb-badges">
                <span
                  class="badge"
                  :class="statusClass(draftDetail.status, true)"
                  :title="statusHint(draftDetail.status, true)"
                >
                  <span class="dot" />{{ draftDetail.status }}
                </span>
                <span class="mb-faint">{{ statusHint(draftDetail.status, true) }}</span>
              </div>

              <Banner tone="info" icon="info" strong="Read-only.">
                Drafts are sent or discarded only on WhatsApp, by answering the message Erda sent you
                there. The panel cannot approve them.
              </Banner>

              <dl class="mb-meta">
                <dt>To</dt>
                <dd>{{ draftDetail.recipients.join(', ') }}</dd>
                <dt>Created</dt>
                <dd>{{ fmtDate(draftDetail.createdAtUtc, true) }}</dd>
                <template v-if="draftDetail.status === 'pending'">
                  <dt>Expires</dt>
                  <dd>{{ fmtDate(draftDetail.expiresAtUtc, true) }}</dd>
                </template>
                <template v-if="draftDetail.decidedAtUtc">
                  <dt>Decided</dt>
                  <dd>{{ fmtDate(draftDetail.decidedAtUtc, true) }}</dd>
                </template>
                <template v-if="draftDetail.replyToMailId">
                  <dt>Replies to</dt>
                  <dd>
                    <RouterLink :to="{ query: { tab: 'received', id: String(draftDetail.replyToMailId) } }">
                      received mail #{{ draftDetail.replyToMailId }}
                    </RouterLink>
                  </dd>
                </template>
                <template v-if="draftDetail.sentMailId">
                  <dt>Sent as</dt>
                  <dd>
                    <RouterLink :to="{ query: { tab: 'sent', id: String(draftDetail.sentMailId) } }">
                      sent mail #{{ draftDetail.sentMailId }}
                    </RouterLink>
                  </dd>
                </template>
                <template v-if="draftDetail.error">
                  <dt>Error</dt>
                  <dd class="mb-err-text">{{ draftDetail.error }}</dd>
                </template>
              </dl>

              <section aria-label="Message">
                <div class="mb-section-label">Message <span class="mb-faint">· plain text</span></div>
                <pre v-if="draftDetail.body.trim()" class="mb-body">{{ draftDetail.body }}</pre>
                <p v-else class="mb-faint mb-nobody">(empty)</p>
              </section>
            </article>
          </div>
        </Card>
      </div>
    </div>
  </div>
</template>

<style scoped>
.mb-tabs {
  margin-bottom: var(--gap);
}
.mb-tab {
  display: inline-flex;
  align-items: center;
  gap: 7px;
  padding: 0 13px;
  height: 28px;
}

.mb-layout {
  display: grid;
  grid-template-columns: minmax(300px, 400px) minmax(0, 1fr);
  gap: var(--gap);
  align-items: start;
}
.mb-list-col,
.mb-detail-col {
  min-width: 0;
}
/* the reading pane stays in view while the list scrolls with the page */
.mb-detail-col {
  position: sticky;
  top: 96px;
}
.mb-detail-col :deep(.card) {
  max-height: calc(100vh - 110px);
  overflow-y: auto;
}

/* ── list ── */
.mb-list {
  list-style: none;
  margin: 0;
  padding: 0;
}
.mb-list li + li {
  border-top: 1px solid var(--border);
}
.mb-item {
  display: flex;
  flex-direction: column;
  gap: 4px;
  width: 100%;
  padding: 10px var(--pad-card);
  border: none;
  background: transparent;
  color: var(--text);
  font: inherit;
  text-align: left;
  cursor: pointer;
  position: relative;
}
.mb-item:hover {
  background: color-mix(in oklch, var(--surface-2) 60%, transparent);
}
.mb-item.selected {
  background: var(--surface-2);
}
.mb-item.selected::before {
  content: '';
  position: absolute;
  left: 0;
  top: 0;
  bottom: 0;
  width: 2px;
  background: var(--accent);
}
.mb-item.is-unverified {
  background: color-mix(in oklch, var(--red) 7%, transparent);
}
.mb-item.is-unverified::before {
  content: '';
  position: absolute;
  left: 0;
  top: 0;
  bottom: 0;
  width: 3px;
  background: var(--red);
}
.mb-item:focus-visible,
.mb-tab:focus-visible,
.mb-title:focus-visible,
.mb-detail a:focus-visible,
.mb-detail button:focus-visible {
  outline: none;
  box-shadow: var(--ring);
  position: relative;
  z-index: 1;
}
.mb-line1 {
  display: flex;
  align-items: baseline;
  justify-content: space-between;
  gap: 10px;
  min-width: 0;
}
.mb-who {
  font-size: var(--fs-sm);
  color: var(--text-muted);
  overflow: hidden;
  text-overflow: ellipsis;
  white-space: nowrap;
  min-width: 0;
}
.mb-date {
  font-size: var(--fs-xs);
  color: var(--text-faint);
  white-space: nowrap;
  flex: 0 0 auto;
}
.mb-subject {
  font-size: var(--fs);
  font-weight: 500;
  overflow: hidden;
  text-overflow: ellipsis;
  white-space: nowrap;
}
.mb-badges {
  display: flex;
  flex-wrap: wrap;
  align-items: center;
  gap: 6px;
}
.mb-unverified {
  font-weight: 600;
  gap: 4px;
}
.mb-clip {
  display: inline-flex;
  align-items: center;
  gap: 3px;
  font-family: var(--mono);
  font-size: var(--fs-xs);
  color: var(--text-faint);
}
.mb-more {
  display: flex;
  justify-content: center;
  padding: 10px;
  border-top: 1px solid var(--border);
}
.mb-note {
  padding: 14px var(--pad-card);
  color: var(--text-faint);
  font-size: var(--fs-sm);
}
.mb-error {
  display: flex;
  align-items: center;
  justify-content: space-between;
  gap: 10px;
  margin: 12px var(--pad-card);
  padding: 9px 12px;
  border: 1px solid var(--red);
  border-radius: var(--r);
  color: var(--red);
  font-size: var(--fs-sm);
}
.mb-faint {
  color: var(--text-faint);
  font-size: var(--fs-xs);
}

/* ── detail ── */
.mb-detail-bar {
  display: flex;
  justify-content: flex-end;
  padding: 8px var(--pad-card) 0;
}
.mb-back {
  display: none;
}
.mb-article {
  display: flex;
  flex-direction: column;
  gap: 14px;
  padding: 6px var(--pad-card) var(--pad-card);
}
.mb-article :deep(.banner) {
  margin-bottom: 0;
}
.mb-title {
  margin: 0;
  font-size: var(--fs-lg);
  font-weight: 600;
  letter-spacing: -0.01em;
  overflow-wrap: anywhere;
}
.mb-alert {
  display: flex;
  align-items: flex-start;
  gap: 10px;
  padding: 11px 14px;
  border: 1px solid var(--red);
  border-left-width: 4px;
  border-radius: var(--r);
  background: var(--red-bg);
  color: var(--text);
  font-size: var(--fs-sm);
  line-height: 1.5;
}
.mb-alert svg {
  color: var(--red);
  flex: 0 0 15px;
  margin-top: 2px;
}
.mb-alert strong {
  color: var(--red);
}
.mb-meta {
  display: grid;
  grid-template-columns: max-content minmax(0, 1fr);
  gap: 5px 14px;
  margin: 0;
  font-size: var(--fs-sm);
}
.mb-meta dt {
  color: var(--text-faint);
  font-size: var(--fs-xs);
  text-transform: uppercase;
  letter-spacing: 0.05em;
  padding-top: 1px;
}
.mb-meta dd {
  margin: 0;
  overflow-wrap: anywhere;
}
.mb-meta a {
  color: var(--text);
}
.mb-err-text {
  color: var(--red);
}
.mb-note-text {
  color: var(--text-muted);
}
/* Sender-controlled text is isolated, so a right-to-left override (shown as ⟨U+202E⟩ by the API anyway)
   can never reorder anything around it. Multi-line text takes its direction from each paragraph. */
.mb-who,
.mb-subject,
.mb-title,
.mb-meta dd,
.mb-att-name {
  unicode-bidi: isolate;
}
.mb-body {
  unicode-bidi: plaintext;
}
.mb-section-label {
  display: flex;
  flex-wrap: wrap;
  align-items: center;
  gap: 2px 6px;
  margin-bottom: 6px;
  font-size: var(--fs-xs);
  font-weight: 600;
  text-transform: uppercase;
  letter-spacing: 0.05em;
  color: var(--text-muted);
}
.mb-section-label .mb-faint {
  text-transform: none;
  letter-spacing: 0;
  font-weight: 400;
}
.mb-summary {
  padding: 11px 14px;
  border: 1px solid color-mix(in oklch, var(--violet) 35%, transparent);
  border-radius: var(--r);
  background: var(--violet-bg);
}
.mb-summary-text {
  margin: 0;
  white-space: pre-wrap;
  overflow-wrap: anywhere;
  font-size: var(--fs);
  line-height: 1.55;
}
.mb-body {
  margin: 0;
  padding: 12px 14px;
  border: 1px solid var(--border);
  border-radius: var(--r);
  background: var(--surface-2);
  font-family: var(--sans);
  font-size: var(--fs-md);
  line-height: 1.55;
  white-space: pre-wrap;
  overflow-wrap: anywhere;
}
.mb-nobody {
  margin: 0;
}
.mb-atts {
  list-style: none;
  margin: 0;
  padding: 0;
  border: 1px solid var(--border);
  border-radius: var(--r);
}
.mb-att {
  display: flex;
  align-items: center;
  justify-content: space-between;
  gap: 12px;
  padding: 8px 12px;
}
.mb-att + .mb-att {
  border-top: 1px solid var(--border);
}
.mb-att-main {
  display: flex;
  flex-direction: column;
  min-width: 0;
}
.mb-att-name {
  font-size: var(--fs-sm);
  overflow-wrap: anywhere;
}
.mb-att-meta {
  font-size: var(--fs-xs);
  color: var(--text-faint);
  overflow-wrap: anywhere;
}
.mb-att .btn,
.mb-raw .btn {
  text-decoration: none;
}
.mb-placeholder {
  padding: 24px 0;
}

/* ── phones: one column, list or detail ── */
@media (max-width: 768px) {
  .mb-layout {
    grid-template-columns: minmax(0, 1fr);
  }
  .mb-detail-col {
    position: static;
  }
  .mb-detail-col :deep(.card) {
    max-height: none;
    overflow: visible;
  }
  .mb-layout:not(.has-detail) .mb-detail-col {
    display: none;
  }
  .mb-layout.has-detail .mb-list-col {
    display: none;
  }
  .mb-detail-bar {
    justify-content: space-between;
  }
  .mb-back {
    display: inline-flex;
  }
  .mb-item {
    padding-block: 12px;
  }
  .mb-att {
    flex-wrap: wrap;
  }
}
</style>
