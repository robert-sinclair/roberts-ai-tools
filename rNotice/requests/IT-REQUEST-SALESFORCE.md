# Draft email to the Salesforce admin (and IT): an OAuth app for rNotice

Send to whoever administers Bravura's Salesforce org, with IT copied, since it's a new connection
from rNotice. Design: [SALESFORCE.md](../SALESFORCE.md).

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

**What I need:** a **local External Client App** with OAuth, set up as below. The steps are
further down. In short:

| Setting | Value |
|---|---|
| Name | `rNotice` |
| Distribution state | **Local** (this org only) |
| OAuth flow | Authorization code (web server flow) **with PKCE** |
| Client secret | **Not required** (rNotice is a desktop app and can't keep a secret) |
| Callback URL | `http://localhost:53682/callback` (a loopback address on my own machine) |
| OAuth scopes | **Manage user data via APIs (`api`)** and **Perform requests at any time (`refresh_token`, `offline_access`)** only |
| Refresh token rotation | On |
| Permitted users | **Admin approved users are pre-authorized**, through a permission set assigned only to me |

Please send me the **Consumer Key** when it's done. It's an identifier, not a secret. I don't need
the Consumer Secret.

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

---

## Steps for the Salesforce admin

Checked against Salesforce Help on 2026-11-24 (*Create an External Client App*, *Configure the
External Client App OAuth Settings*, *Preauthorize User App Access Through External Client App
Policies*). Setup labels can shift between releases. Where a label below differs from what you
see, the setting it describes is what matters.

You need the permission **Create, edit, and delete External Client Apps** to create the app, and
**View all External Client Apps, view their settings, and edit their policies** to set who can use
it.

### 1. Create a permission set for rNotice

1. **Setup** → Quick Find: **Permission Sets** → **New**.
2. Label: `rNotice users`. Leave License as **--None--**. **Save**.
3. Don't add any permissions to it. It only marks who may use the app.
4. **Manage Assignments** → **Add Assignment** → select **Robert Sinclair** → **Assign**.

### 2. Create the app

1. **Setup** → Quick Find: **App Manager** → **New External Client App**.
2. **External Client App Name:** `rNotice`. **API Name:** `rNotice` (fills in by itself).
3. **Contact Email:** your own, or `robert.sinclair@bravurasecurity.com`.
4. **Distribution State:** **Local**.

### 3. OAuth settings (in the same form)

1. Under **API (Enable OAuth Settings)**, select **Enable OAuth**.
2. **Callback URL:** `http://localhost:53682/callback`
   - Salesforce's help says a callback URL must be HTTPS or a custom URI scheme. Loopback
     addresses like this one are normally accepted (the Salesforce CLI uses
     `http://localhost:1717/OauthRedirect`). **If Save rejects it, use `rnotice://oauth/callback`
     instead and tell me**, so rNotice registers that scheme on my machine.
3. **Selected OAuth Scopes:** add only these two:
   - **Manage user data via APIs (api)**
   - **Perform requests at any time (refresh_token, offline_access)**
4. **Flow Enablement:** leave **Enable Client Credentials Flow**, **Enable Authorization Code and
   Credentials Flow**, **Enable Device Flow** and **Enable JWT Bearer Flow** all **off**. The web
   server flow rNotice uses is on whenever OAuth is enabled.
5. **Security:**
   - **Require secret for Web Server Flow:** **off**. Salesforce still generates a secret; this
     just stops it being required. Their help recommends this for apps installed on a user's
     computer.
   - **Require secret for Refresh Token Flow:** **off**, for the same reason.
   - **Require Proof Key for Code Exchange (PKCE) extension for Supported Authorization Flows:**
     **on**.
   - **Enable Refresh Token Rotation:** **on**. Each refresh token works once, and a reused one
     revokes the lot.
   - **Issue JSON Web Token (JWT)-based access tokens for named users:** off.
6. **Create**.

### 4. Policies: only me

1. **Setup** → Quick Find: **External Client Apps Manager**.
2. Find **rNotice** → actions menu (▼) → **Edit Policies**.
3. Under **OAuth Policies** → **Permitted Users:** **Admin approved users are pre-authorized**.
   Confirm the change.
4. Select the **`rNotice users`** permission set from step 1 so it has access.
5. **Refresh Token Policy:** your choice. Salesforce caps an idle refresh token at 30 days anyway;
   if I don't use rNotice for 30 days, I'll just sign in again.
6. **IP Relaxation:** leave the default (**Enforce IP restrictions**).
7. **Save**.

Note: anyone with the **Use Any API Client** permission can use any external client app,
whatever its Permitted Users setting. I don't need that permission, and I'm not asking for it.

### 5. The Consumer Key

1. **External Client Apps Manager** → **rNotice** → **Settings** tab → **OAuth Settings**.
2. Click **Consumer Key and Secret**. Salesforce may email you a verification code first.
3. Send me the **Consumer Key** only.

### 6. One check on my user

My profile (**Service User**) needs **API Enabled**. It most likely has it already, since the
Salesforce connector I use in Claude works through the API. If it doesn't, the first sign-in will
fail with an "API is disabled" error, and that's the fix.

### Undoing it

- To cut off rNotice's access: **Setup** → **External Client App OAuth Usage** → **rNotice** →
  revoke the tokens. I can also do this from rNotice (**Remove** in Dev view).
- To remove it completely: **External Client Apps Manager** → **rNotice** → **Delete**, then
  delete the `rNotice users` permission set.

