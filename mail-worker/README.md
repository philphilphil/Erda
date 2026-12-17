# erda-mail: inbound mail Worker

A Cloudflare Email Worker that receives mail for Erda's address and hands it to
Erda's `POST /email/inbound` without ever losing it to a homeserver outage.

## What it does

1. Email Routing calls `email()`. The handler streams the raw message into a new
   `PendingMail` Durable Object (one object per message, SQLite-backed, stored in
   1 MiB slices because a single SQLite value is capped at 8 MB) together with the
   SMTP envelope, and schedules an immediate alarm. It returns only once that write
   is durable. If storing fails it throws, and Cloudflare answers the sending server
   with a temporary `4xx` SMTP reply, so the sender retries later instead of being
   told the mail was accepted.
2. The alarm posts the **unmodified** bytes (`Content-Type: message/rfc822`) to
   `ERDA_INBOUND_URL` with `Authorization: Bearer <INBOUND_SECRET>`, the Cloudflare
   Access service-token headers, and `X-Envelope-From` / `X-Envelope-To`. An
   envelope value that is not printable ASCII (an SMTPUTF8 address) is sent
   percent-encoded as UTF-8, with `X-Envelope-Encoding: percent`.
3. Outcome:
   - exactly `202` with `{"status":"accepted"}` or `{"status":"duplicate"}`:
     delivered, storage deleted;
   - `400` or `413` with an `application/json` body, i.e. from Erda itself:
     permanent, logged as an error and dropped;
   - anything else (5xx, 401, a `400`/`413` without a JSON body from the tunnel,
     a proxy or Kestrel, a network error or timeout, a `3xx` Access login
     redirect, which is never followed, a `200` HTML page, a malformed `202`):
     retried with exponential backoff (30 s, doubling, capped at 1 h) for up to
     7 days after receipt, then logged as an error and dropped.

Alarms are at-least-once, so Erda may see the same message twice. That is safe
because Erda deduplicates on the SHA-256 of the raw bytes, which are never
altered here.

There is no HTTP surface: no `fetch` handler, `workers_dev` and preview URLs off.
Logs carry the object id, sizes, attempt counts, HTTP status and outcome, never
addresses, subjects, bodies or secrets.

## Configuration

| Name | Kind | Value |
|---|---|---|
| `ERDA_INBOUND_URL` | var (`wrangler.jsonc`) | `https://erda.phib.io/email/inbound` |
| `INBOUND_SECRET` | secret | the same value as Erda's `Mail__InboundSecret` |
| `ACCESS_CLIENT_ID` | secret | Client ID of a Cloudflare Access service token allowed by the Access app in front of `erda.phib.io` |
| `ACCESS_CLIENT_SECRET` | secret | that service token's Client Secret |

Secrets are set with `wrangler secret put` (or a one-off `--secrets-file` on the
first deploy) and are never committed. They are declared under `secrets.required`,
so Wrangler refuses to deploy without them.

## Test

```bash
npm ci
npm run check   # tsc, vitest in the Workers runtime, wrangler deploy --dry-run
```

`npm run types` regenerates `worker-configuration.d.ts` after a config change.

## Deploy and go live

Deploying does **not** route any mail: the Email Routing rule is deliberately not
in `wrangler.jsonc`, so it is the last, manual step.

```bash
npx wrangler login

# First deploy: a new Worker cannot take `secret put` in advance, so pass the
# secrets once from a private file outside the repo, then delete it.
umask 077
cat > ~/erda-mail-secrets.env   # INBOUND_SECRET=…, ACCESS_CLIENT_ID=…, ACCESS_CLIENT_SECRET=…  (Ctrl-D)
npx wrangler deploy --secrets-file ~/erda-mail-secrets.env
rm ~/erda-mail-secrets.env

# Later rotations:
npx wrangler secret put INBOUND_SECRET

# Go live, only once Erda has Mail:Enabled and answers 202 through Access
# (Email Routing must already be enabled on the zone):
npx wrangler email routing rules create example.com \
  --name erda-inbound --match-type literal --match-field to \
  --match-value erda@example.com --action-type worker --action-value erda-mail
```

To switch mail off again, disable or delete that rule
(`wrangler email routing rules list example.com`, then `… rules delete`).
Messages already queued keep being delivered.
