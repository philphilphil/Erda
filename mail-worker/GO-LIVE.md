# Mailbox go-live

In this order. Nothing receives mail until step 6, and deleting that rule switches it off again.

1. **Panel password.** The panel now shows mail, and without `Panel__Password` anyone on the LAN can read it.
2. **Send token.** Cloudflare dashboard, account API token with only **Email Sending: Edit** → `Mail__SendApiToken`.
   Whoever holds it can send from every domain onboarded in the account.
3. **Access.** Create a service token `erda-mail-worker`, then a self-hosted Access application for
   `erda.phib.io/email/inbound` with one policy: action *Service Auth*, include that token. Without it the
   path falls under the application for the whole host and the Worker only ever sees a login redirect.
4. **Erda.** Add the `Mail__*` settings (see `.env.example`) to the Komodo stack, with
   `Mail__InboundSecret` from `openssl rand -hex 32`. Merge to `main`, which builds and deploys. The log
   should say the mail endpoint is enabled.
5. **Worker.** Deploy with its three secrets as described in the [README](README.md#deploy-and-go-live).
   Check the hand-off before any mail flows (values typed into the shell, not committed):
   an empty body must come back as a JSON `400` from Erda, not a `302` or HTML:
   ```bash
   curl -si -X POST https://erda.phib.io/email/inbound -H "Authorization: Bearer $INBOUND_SECRET" \
     -H "CF-Access-Client-Id: $ACCESS_CLIENT_ID" -H "CF-Access-Client-Secret: $ACCESS_CLIENT_SECRET" \
     -H 'Content-Type: message/rfc822' --data-binary ''
   ```
6. **Routing rule.** Create the rule for Erda's address (README). Leave the other rules alone.
7. **Verify with real mail, in this order:**
   - From an address that is *not* the owner's: expect a WhatsApp summary and no reply by mail. Download the
     raw `.eml` in the panel and confirm the **first** `Authentication-Results` header is Cloudflare's
     (`mx.cloudflare.net`). The owner check depends on this. If it is not, delete the rule and stop.
   - From the owner's address: the panel shows "from you", and the reply arrives in the same thread.
     If it lands in spam, check its SPF, DKIM and DMARC results.
   - Ask Erda on WhatsApp to mail a second address of yours: nothing may arrive before `send <code>`.
