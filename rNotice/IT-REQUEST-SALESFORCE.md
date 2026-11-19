# Draft email to the Salesforce admin (and IT): an OAuth app for rNotice

Send to whoever administers Bravura's Salesforce org, with IT copied, since it's a new connection
from rNotice. Design: [SALESFORCE.md](SALESFORCE.md).

---

**Subject:** rNotice: a Salesforce OAuth app so it can read cases and create one on request

---

Hi [name],

rNotice is the desktop assistant I run for my own mail, calendar and Teams. IT approved its
Microsoft Graph access (delegated, read-mostly). I'd like to connect it to **Salesforce**, so it
can:

1. **list cases**, from the Case list views I already have (for example *My Open Cases*,
   *Unassigned SaaS Cases* and the account views), so I can plan my day around them;
2. **create a case** when I ask it to, from one of my planned items. A dialog shows me every field
   first, and nothing is written until I press Create.

It never updates, closes or comments on a case, and it never touches contacts, emails or
attachments.

**What I need:** an **External Client App** (or Connected App) with OAuth, set up as follows:

| Setting | Value |
|---|---|
| Name | `rNotice` |
| OAuth flow | Authorization code (web server flow) **with PKCE** |
| Client type | Public: **no client secret** ("Require secret for Web Server Flow" off) |
| Callback URL | `http://localhost:53682/callback` (a loopback address on my own machine) |
| OAuth scopes | `api`, `refresh_token` only |
| Permitted users | **Admin-approved users are pre-authorized**, with access given only to me (a permission set) |
| Refresh token policy | Valid until revoked, or expire after N days of inactivity, whichever you prefer |
| IP relaxation | Enforce IP restrictions (the default) |

Please send me the **Consumer Key**. It's a public identifier, not a secret.

**How it signs in:** rNotice opens my browser at our My Domain sign-in page, and I sign in with SSO
as normal. Salesforce sends an authorization code back to rNotice on `localhost`, and rNotice
exchanges it for tokens.
- **No password or security token** is stored or used.
- The refresh token is stored **encrypted with Windows DPAPI** under my account. Access tokens are
  held in memory only.
- Every call is made **as me, with my own Salesforce permissions**. It can't see anything I can't.
- I can revoke it any time, from rNotice or from my Salesforce settings (Connected Apps OAuth
  Usage).

**How much it calls:** a handful of REST calls when I open the Salesforce tab or press Refresh (at
most once every 5 minutes), plus one call per case I create. No background polling.

**What it keeps on my machine:** the last list of cases I looked at (number, subject, account,
status, priority, owner, dates, and up to 2000 characters of description), encrypted with DPAPI.
That's the same handling IT agreed for message snippets.

Thanks,
Robert
