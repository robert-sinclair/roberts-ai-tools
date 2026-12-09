# Salesforce in rNotice (build step 14)

Asked by Robert on 2026-11-19. **Status: design. Request sent to the Salesforce admin on 2026-11-24;
waiting on them** to register the
app described in [requests/IT-REQUEST-SALESFORCE.md](requests/IT-REQUEST-SALESFORCE.md). Nothing here is built yet.

Robert chose a **direct API connection** for both parts, over a routine or a prefilled browser
form.

## What it does

Two things:

1. **Create a case from any planned item.** A right-click entry, and a button in the detail pane.
2. **A Salesforce tab** in the queue window, beside Jira, for working through cases. Robert wants
   to try a few views and keep what works.

## Signing in

- **OAuth 2.0 web-server flow with PKCE**, as a public client. There's no client secret, and no
  password or security token is stored.
- rNotice opens your browser at Salesforce's sign-in page. You sign in the usual way, with SSO.
  Salesforce redirects to `http://localhost:<port>/callback` on your machine, where rNotice is
  listening.
- rNotice keeps the **refresh token**, encrypted with DPAPI in the store. Access tokens live in
  memory only.
- **Refresh token rotation is on.** Every refresh returns a new refresh token, which rNotice must
  save before using the access token. A reused token revokes them all. Salesforce also caps an
  idle refresh token at 30 days, so after a month unused, rNotice asks you to sign in again.
- Scopes: `api` and `refresh_token`. Nothing else: no `full`, no `web`.
- **Callback:** `http://localhost:53682/callback`. If the admin can't save that (Salesforce's help
  asks for HTTPS or a custom scheme), the fallback is `rnotice://oauth/callback`, which the
  installer would register as a URL protocol.
- Calls go only to Bravura's My Domain (`https://bravurasecurity.my.salesforce.com`), whatever
  instance URL the token response names.
- **Remove** in Dev view revokes the token at Salesforce (`/services/oauth2/revoke`) and deletes it
  from the store.

## 1. Create a case from a planned item

- **Where:** right-click a planned item → **Create Salesforce case…**. The same button is in the
  detail pane. Only for items that have no case link yet.
- **A dialog first, never a silent write.** It has these fields:
  - **Subject:** the item's title.
  - **Description:** the item's text: the excerpt or full mail, the Jira description, or what you
    typed. For mail, the full message is read for this (up to 32,000 characters, Salesforce's
    limit). It's sent to Salesforce, not stored in rNotice.
  - **Account:** defaults to **Bravura Security** (as the teams-to-sf-case skill does). You can
    search for another one.
  - **Type, Priority, Severity, Product:** picklists read from Salesforce, so they match the org.
    The defaults are Salesforce's own: Priority Normal, Severity 3.
  - **Owner:** you.
- **Create** posts one `Case` record (`POST /sobjects/Case`), then reads back its `CaseNumber`.
- **Afterwards:** the item gets the case link and number, as if it had come from a case email. The
  title becomes `Case 0003xxxx — <subject>` unless you've edited it. If the item is on your Outlook
  calendar, the event's body gets the case link. A log line names the case number, never the
  description.
- **If it fails:** the dialog stays open with Salesforce's message, for example a validation rule
  the org has.
- **Org check (2026-11-19, via the Salesforce connector):** the API marks no `Case` field as
  required. Validation rules may still apply. They'll show as errors in the dialog.

## 2. The Salesforce tab

A view picker at the top of the tab. Every view lists cases with these columns: **Case number,
Subject, Account, Status, Priority/Severity, Owner, Last customer reply, Age**. Selecting a case
shows its description in the detail pane. **Plan** makes an rNotice item linked to the case, as
the Jira tab does. Nothing is written back to the case when you plan it or mark it Done.

Starting views (Robert, 2026-11-19: "experiment with a few"):

| View | What it shows | How |
|---|---|---|
| **Triage** | New and unassigned cases, oldest first | List view *All Unassigned Cases* (or *Unassigned SaaS Cases*) |
| **By account** | Open cases grouped by account | SOQL on open cases, grouped in rNotice |
| **Mine** | Your open cases | List view *My Open Cases – Internal View* |
| **Any Salesforce list view** | Whatever that list view shows, with its own filter | `GET /sobjects/Case/listviews`, then `/listviews/{id}/results` |

**Salesforce list views:** yes, they can be used. The API lists every Case list view you can see,
and returns each one's results with the same filter Salesforce uses. Robert has 24 today. Among
them: *Active SaaS cases*, *All Unassigned Cases*, *Unassigned SaaS Cases*, *New Cases*,
*My Open Cases – Internal View*, and the account views *RS – ASU*, *RS – Cii*, *RS – PSEG*,
*RS – Prometric*, *RS – UCSF* and *RS – UoO*. So the picker can list them all, and a view made in
Salesforce shows up in rNotice with nothing to change here.

**When it reads:** only when you open the tab on a list more than 5 minutes old, or press
Refresh, as Jira does. There's no background polling at first. Intake items for **new activity on
your cases** (a customer reply, a status change) could come later, from `LastModifiedDate` or
`Last_Account_Resp_Time__c`. That would mean a timed read, so it's agreed separately.

## What's stored

- The refresh token, encrypted with DPAPI.
- The last list for each view: case number, subject, account, status, priority, owner, dates, and
  the description (up to 2000 characters, as Jira). Encrypted with DPAPI, like the Jira list.
- Nothing else. No contacts, emails, comments or attachments.

## Not in scope

- Updating, closing or commenting on cases. The only write is **creating** a case, from the dialog.
- Anyone else's credentials. It's your own sign-in, with your own Salesforce permissions.

## Open questions for Robert

1. Is the case **Type** for these usually *Task*, *Ticket* or something else? It sets the dialog's
   default.
2. **Triage:** which list view does that mean for you: *All Unassigned Cases*, *Unassigned SaaS
   Cases* or *New Cases*?
3. **Created cases on internal work:** should they always be **Bravura Security**, or should the
   account be guessed from the item, for example a customer domain in the mail sender?
