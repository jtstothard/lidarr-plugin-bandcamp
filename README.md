# Lidarr Bandcamp Plugin

[![Build](https://github.com/jtstothard/lidarr-plugin-bandcamp/actions/workflows/build.yml/badge.svg)](https://github.com/jtstothard/lidarr-plugin-bandcamp/actions/workflows/build.yml)

Bandcamp indexer and download client for Lidarr. Searches your Bandcamp collection and downloads albums you've bought, plus releases artists give away free when you hand it the link.

> **Search only finds music you own.** It connects to your Bandcamp account and searches your purchase history. Free downloads don't enter your collection, so you send those to Lidarr yourself (see [Free and name-your-price downloads](#free-and-name-your-price-downloads)), or let the optional [email indexer](#pick-up-emailed-free-downloads-automatically) pick up Bandcamp's download emails.

**Boundary:** the plugin only downloads what Bandcamp's own download page gives you: your purchases, and releases the artist offers as a free download. It never captures 128kbps preview streams, never works around a price or email gate, and never gives an artist your email address. The optional email indexer only reads download emails you already received; it never changes your mailbox. Bandcamp's Acceptable Use Policy prohibits automated scraping; the plugin keeps to user-initiated, rate-limited requests (one every 2 seconds) and stops at Bandcamp's challenge pages, but how Bandcamp treats automated access to your account is a risk you take on.

## Requirements

- Lidarr on the **nightly** branch (plugins aren't on stable yet)
- A Bandcamp account with at least one purchased album
- Your Bandcamp email and password, or a browser to grab your session cookie

## Installing

1. In Lidarr, go to **System → Plugins**
2. Paste `https://github.com/jtstothard/lidarr-plugin-bandcamp`
3. Click **Install**, restart if asked

Bandcamp will now show up as an available indexer and download client.

Lidarr 3 installs the `net8.0` release asset and Lidarr 4 installs `net10.0`. Both contain the same plugin build, checked against both Lidarr versions. Releases before v1.3.1 had no `net10.0` asset, so Lidarr 4 reported "No compatible release found" for them.

## Setup

### Indexer

1. **Settings → Indexers → Add** (`+`)
2. Pick **Bandcamp** from the list
3. Set **Shared Authentication** to the exact name of your saved Bandcamp download client (configure that first), or leave it empty and paste an independent `identity` cookie into **Session Cookies**.
4. **Test**, then **Save**

### Download Client

1. **Settings → Download Clients → Add** (`+`)
2. Pick **Bandcamp**
3. Paste your `identity` cookie into **Session Cookie (optional)**. You can also add your Bandcamp **Email** and **Password**, but a recorded login required CAPTCHA; unattended recovery is not guaranteed. See [Download client sign-in](#download-client-sign-in).
4. Set **Download Path** to somewhere Lidarr can write to (like `/downloads/bandcamp`)
5. **Test**, then **Save**

### Shared authentication for search and download

A saved Bandcamp download client is a named authentication owner when its **Shared Authentication**
field is empty. Give it a unique name, for example `Bandcamp personal`. Set the indexer's
**Shared Authentication** to that exact name. Additional download clients can select the same
owner. Renew or paste the identity only on the owner; search and downloads use its current saved
session. A disabled owner can still supply authentication without becoming an enabled downloader.

Upgrades retain every legacy cookie, credential pair, enablement flag and provider option.
Nothing guesses which cookies belong to the same account. Leave selectors empty to preserve
independent legacy behavior, or explicitly map each consumer to the correct account's owner.
Local consumer cookies/credentials remain saved but are ignored while a shared owner is selected;
they are not fallback identities. Missing, duplicate or chained owner names cause an actionable
refusal. Rename consumers' selectors when renaming an owner. See [migration and downgrade
limitations](docs/shared-authentication.md) before switching accounts or downgrading.

### Delay Profile (don't skip this)

You need to enable the Bandcamp protocol or Lidarr won't use it for searches:

1. **Settings → Profiles → Delay Profiles**
2. Edit your default profile
3. Toggle **Bandcamp** on
4. Save

## Download client sign-in

The download client has two ways to sign in.

**Email and password.** The plugin can attempt Bandcamp web login when a session is missing or positively signed out, and saves a successful session into **Session Cookie**. CAPTCHA or verification can require your help. It checks the session before each grab and once an hour.

**Cookie only.** Leave Email and Password empty and paste your `identity` cookie (see below). This is how earlier versions worked, and existing setups keep working with no changes. You'll need to paste a fresh cookie when it expires.

If both are set, the saved cookie is preferred. A challenge, unrecognized response, rate limit or outage keeps that identity and does not trigger password login.

When there's no valid session, the plugin refuses new grabs instead of failing them. Lidarr shows a download-client error and backs off, so releases aren't blocklisted or searched again. A health warning on **System → Status** names the cause, and it clears itself once the session works again:

| Health warning cause | What to do |
|---|---|
| Bad credentials | Fix the Email or Password and save. The plugin won't retry a rejected login until you change them. |
| Verification needed | Bandcamp emailed you a code for a new device. Enter it in **Verification Code** and save. It's used once, then cleared. |
| Captcha required | Bandcamp wants a captcha, which the plugin can't solve. A recorded November 2026 login required one; unattended password recovery cannot be promised. Run the [desktop renewal helper](#browser-or-desktop-renewal-helper), or log into bandcamp.com in a browser and paste the `identity` cookie into **Session Cookie**. |
| Signed out | Run the [desktop renewal helper](#browser-or-desktop-renewal-helper), paste a fresh cookie, or configure complete Email and Password credentials for a login attempt. |
| No session configured | Enter complete Email and Password credentials or paste a browser identity cookie. |
| Challenge or unrecognized response | Check Bandcamp in your browser; renew manually if needed. The saved identity is retained. |
| Rate limited | Wait until the displayed UTC retry time. Do not change credentials. |
| Temporary network/server failure | Check network and Bandcamp availability and try later. The saved identity is retained. |

Warnings also show the effective web auth mode and the last successful validation time. [Validation and retry policy](docs/session-validation-status.md) describes the response evidence and fallback wait.

After a verification or captcha challenge, the plugin waits 6 hours between login attempts so it doesn't hammer Bandcamp or get your account locked. Entering a verification code skips a verification wait, but cannot bypass a CAPTCHA wait.

Email, password, verification code and cookie are stored in Lidarr's settings as masked fields and never logged. Anyone with access to Lidarr's database or API key can read them.

## Getting your cookie

The plugin authenticates using the `identity` cookie from your browser.

**Chrome:**
1. Log into [bandcamp.com](https://bandcamp.com)
2. Open DevTools (`F12`) → **Application** tab → **Cookies** → `https://bandcamp.com`
3. Find `identity`, copy its value
4. Paste that into the indexer's **Session Cookies** field, or the download client's **Session Cookie (optional)** field

**Firefox:**
1. Log into [bandcamp.com](https://bandcamp.com)
2. Open Developer Tools (`F12`) → **Storage** tab → **Cookies** → `https://bandcamp.com`
3. Find `identity`, copy its value
4. Paste that into the indexer's **Session Cookies** field, or the download client's **Session Cookie (optional)** field

No fixed cookie lifetime is assumed. If Bandcamp positively signs the session out, the plugin can attempt credential login; CAPTCHA or verification may require browser/manual recovery. With shared authentication selected, update the owner only. Legacy independent configurations still require separate cookie updates.

## Supported formats

| Format | Type |
|--------|------|
| FLAC | Lossless |
| ALAC | Lossless |
| WAV | Lossless (uncompressed) |
| AIFF | Lossless (uncompressed) |
| MP3 V0 | Lossy |
| MP3 320 | Lossy |
| OGG Vorbis | Lossy |
| AAC | Lossy |

Lidarr picks the best one based on your quality profile.

## Free and name-your-price downloads

Artists can give a release away (a **Free Download** button) or set name-your-price with a $0 minimum. Bandcamp doesn't add those to your collection, so search can't see them. Claim the release yourself, then push the link to Lidarr. It downloads through Bandcamp's normal download page in your chosen format and imports like a purchase.

| What the release page shows | What you push |
|---|---|
| **Free Download**, no email asked | The album page URL (`https://artist.bandcamp.com/album/…`), or the download page the button opens (`https://bandcamp.com/download?fsig=…`) |
| **Free Download**, asks for your email | The link from Bandcamp's email, after you enter your email in your browser |
| **Name your price**, you enter $0 | The link from Bandcamp's email, after you check out at $0 in your browser |

How each one runs:

- **Free download page links** (`fsig=` in the URL) are fetched without your account, the way Bandcamp serves them to logged-out fans. They don't need a working session, and a failure never triggers a login.
- **Album page URLs** go through your collection first, then one request to the public page. If the artist offers a direct free download, the plugin uses it. If the release needs an email or a $0 checkout, the grab fails with a message saying so, and the plugin submits nothing on your behalf.
- **Links from Bandcamp's email** (`bandcamp.com/download?from=email&…`) and other download page links without `fsig=` download through your session, like a purchase. An older emailed link may only work for an account that lists that email under Bandcamp Settings → Fan → Payment email addresses.

Push with Lidarr's release push API. The album must already be in Lidarr and wanted, and the title must parse as `Artist - Album`. Leave brackets out of the album part: Lidarr's parser drops anything in parentheses, so push "Blossom (Teenage Fire Remix)" as `Colour Me Wednesday - Blossom Teenage Fire Remix [FLAC]`, or it matches no album. Add `#format=…` to choose a format (`flac`, `mp3-320`, `mp3-v0`, `alac`, `wav`, `aiff-lossless`, `vorbis`, `aac-hi`; default `flac`) and put the matching quality in the title so your profile accepts it:

```bash
curl -X POST "http://localhost:8686/api/v1/release/push" \
  -H "X-Api-Key: $LIDARR_API_KEY" -H "Content-Type: application/json" \
  -d '{
        "title": "Artist - Album [FLAC]",
        "downloadUrl": "https://artist.bandcamp.com/album/album#format=flac",
        "protocol": "Bandcamp",
        "downloadClient": "Bandcamp",
        "publishDate": "2026-12-10T00:00:00Z"
      }'
```

A free single track arrives as one bare audio file. The plugin names it after Lidarr's track (`01 - Title.flac`) and writes Lidarr's album, artist and MusicBrainz tags into it, so it imports without a manual match.

Free download links are signed by Bandcamp and expire. If a grab says the link expired or the page had no downloads, claim it again. The artist's monthly free-download allowance can also run out. Lidarr logs pushed links at Info level; a free link only grants that one free download.

## Pick up emailed free downloads automatically

The **Bandcamp Email** indexer (optional, RSS only) reads Bandcamp's "Your download from …" emails from your mailbox and offers each link to Lidarr, so you don't have to push them by hand. You still claim each release in your browser, typing your own email address; the plugin only reads the email Bandcamp sends you afterwards.

1. Set up the Bandcamp download client first: emailed links download through its session.
2. **Settings → Indexers → Add** (`+`) → **Bandcamp Email**.
3. Fill in your IMAP server (Gmail: `imap.gmail.com`, port 993, SSL/TLS), username and password. Gmail and most big providers need an **app password**: for Gmail, turn on 2-Step Verification, then create one under *App passwords*.
4. **Folder** is `INBOX` by default. If you archive or filter these emails in Gmail, use `[Gmail]/All Mail` (Gmail accounts that show it as `[Google Mail]/All Mail` or a translated name are found through the server's "All Mail" marker).
5. Decide on **Only Starred Emails** (see [Who can put a release in your inbox](#who-can-put-a-release-in-your-inbox)).
6. **Test**, then **Save**. Make sure **Enable RSS** is on and the Bandcamp protocol is on in your [Delay Profile](#delay-profile-dont-skip-this).

On each RSS sync Lidarr matches the emailed releases against your wanted albums and grabs them through the Bandcamp download client. If a grab of an emailed release fails (an expired link, say), Lidarr blocklists that release like a failed usenet or torrent grab, so it is not grabbed again on the next sync; remove it under **Activity → Blocklist** to retry. Only that email's release is blocked: a later email for the same album is a new release. Purchases and search results are never blocklisted and are retried as before; Lidarr still lists a failed one under **Activity → Blocklist**, with a message saying it blocks nothing.

### Who can put a release in your inbox

Bandcamp sends a download email to whatever address someone types when claiming a free or $0 release. So anyone who knows your address can claim a release in your name, and with the default settings the indexer will offer it to Lidarr like one you claimed yourself. Lidarr still only grabs releases that match an album you want, and the plugin only downloads what Bandcamp's own download page offers, but it could be a release you didn't choose.

If that matters to you, turn on **Only Starred Emails**: the indexer then only counts download emails you have starred (Gmail) or flagged (other mail apps). The plugin searches for starred mail and then reads each message's flags itself, so a server whose search ignores the star can't let others through. Starring or unstarring takes effect on the next sync. It only reads the star; it never sets or clears it.

| Setting | Default | What it does |
|---|---|---|
| Encryption | SSL/TLS | SSL/TLS (993) or STARTTLS (143). There is no unencrypted option, and the server certificate is checked. |
| Only Starred Emails | Off | On: only starred/flagged download emails count. See above. |
| Look Back | 30 days | Only emails this recent are read, so old claims don't flood RSS. 1–365. |
| Format | FLAC | The format offered and downloaded (`#format=…`). The title carries the matching quality (`[FLAC]`, `[MP3 320]`, …), so pick one your quality profile accepts. AIFF is tagged `[AIFF PCM]`, which Lidarr rates as **WAV** (it has no AIFF quality). Ogg Vorbis needs a bitrate for Lidarr to rate it; the indexer works it out from the release's MP3 320 size on the same page, and skips the release (with an Info log line) if it can't. |
| Page Reads Per Sync (advanced) | 3 | See below. 1–10. |

**What it reads, and what it never does.** It opens the folder read-only (IMAP `EXAMINE`) and fetches with `BODY.PEEK`, so nothing is marked read. It never sets flags, moves, copies, deletes or expunges anything. For each new match of the server search it first fetches only the size and the From, Subject and Date headers. It fetches the whole message only if it has exactly one sender, a single plain address at `bandcamp.com` (or a subdomain) written out in the header itself (not hidden in an encoded name), a subject starting "Your download from", and is under 1 MB. Each message is fetched and parsed once per Lidarr run; one that can't be parsed is skipped from then on and never stops the rest.

The IMAP connection is made directly by the plugin's mail library and does **not** go through a proxy set in Lidarr's settings.

**Artist and title come from Bandcamp, not the email.** A label's email names the label ("Your download from Big Label"), which would match no album. So for each new email the indexer reads that email's Bandcamp download page once, anonymously and with the usual 2-second rate limit, and takes the release's artist and title from it. Nothing else is fetched from Bandcamp until Lidarr grabs the release. To keep that gentle:

- At most **Page Reads Per Sync** new emails are looked up per RSS sync; the rest wait for the next sync. The allowance is per 5 minutes for the whole of Lidarr, so a manual sync straight after a scheduled one (or a second email indexer) shares it, and two syncs never read the same page at once. A looked-up email is remembered while Lidarr runs, so it is never read again.
- If a page can't be read (network error, server error), that email waits 30 minutes, then 1, 2, 4 … hours, up to a day. A page with no release data, or one Bandcamp refuses or doesn't have (HTTP 403, 404 or 410; usually an expired or revoked link), waits a day; after three such reads the email is given up until Lidarr restarts. Other emails are read as usual meanwhile.
- If Bandcamp answers with a challenge page or HTTP 429, all page reads stop for an hour, or for as long as Bandcamp's `Retry-After` says (at most a day). They also wait while the Bandcamp download client is waiting out a rate limit. The plugin never solves challenges.

Release titles look like `Artist - Album [WEB] [FLAC]`. Brackets and parentheses inside the artist or album name are dropped (`Blossom (Teenage Fire Remix)` becomes `Blossom Teenage Fire Remix`), because Lidarr's parser ignores bracketed parts and the title would match no album. A name that is nothing but brackets, like `( )`, can't be matched by Lidarr in any form, so that release is skipped; grab it by hand. If the page offers no download in your **Format**, the release is skipped and an Info log line says why.

**Expired links.** Fresh emailed links download fine. Older ones can fail with Bandcamp's `ExpirationError`; the grab then fails with a message saying so. Add the address the email went to under Bandcamp **Settings → Fan → Payment email addresses** and grab again, or claim the release again for a fresh email.

**Privacy.** The username and password are stored as masked fields in Lidarr's database, like the Bandcamp password; anyone with access to Lidarr's database or API key can read them. The plugin never logs them, your email address, message contents or the emailed links (whose `sig` and `payment_id` work like a password for that download); log lines name an email by a short key and its title. The key is an HMAC of the link's ids keyed with the link's own secret `sig`, so it can't be turned back into `payment_id`. Lidarr itself records a grabbed release's download link in its history, as it does for every Bandcamp release.

## Limitations

- Search only finds albums you've bought on Bandcamp. No public search, and no automatic discovery of free releases. The email indexer offers every Bandcamp download email in its folder, including ones someone else triggered with your address, unless **Only Starred Emails** is on.
- The email indexer's IMAP connection ignores Lidarr's proxy settings.
- The email indexer is RSS only: it can't answer a search, and it only offers releases Lidarr already wants.
- Shared search uses the selected owner's current session. Legacy independent search still needs its own pasted identity.
- Login can't get past a Bandcamp captcha. Paste a cookie instead.
- Searches your collection, not the full Bandcamp catalog.

## Troubleshooting

**Plugin doesn't show up in Lidarr**
You need the nightly branch, not stable. Go to Settings → General → change branch to `nightly`, save, and update.

**Authentication errors / grabs refused**
Check the Bandcamp health warning on System → Status and follow the matching step in [Download client sign-in](#download-client-sign-in).

**A download completes but the import says "Album match is not close enough"**
Plugin versions before v1.3.1 couldn't write tags on Lidarr 4, so single tracks arrived without an album tag. Update the plugin. For a download that's already stuck, use Activity → Queue → Manual Import.

**The email indexer finds nothing**
Check that the emails are in the configured folder (Gmail users who archive them: `[Gmail]/All Mail`), are newer than **Look Back**, and come from bandcamp.com with a subject starting "Your download from". Forwarded copies don't count. With **Only Starred Emails** on, star the emails you want. Check the log at Info level for a "not offering" line (wrong **Format**, say). Lidarr only grabs releases that match a wanted album, and the **Bandcamp** protocol must be on in your Delay Profile. Releases waiting on a download page read show up after a later RSS sync.

**Search returns nothing**
Check that you actually bought the album on Bandcamp. Free and $0 downloads never show up in search; push them instead (see [Free and name-your-price downloads](#free-and-name-your-price-downloads)). Also make sure the Bandcamp protocol is enabled in your Delay Profile (Settings → Profiles → Delay Profiles).

## Contributing

See [CONTRIBUTING.md](CONTRIBUTING.md) for build instructions and PR guidelines.

## License

MIT. See [LICENSE](LICENSE).

## Support the project

[☕ Ko-fi](https://ko-fi.com/trshpotato)

## Browser or desktop renewal helper

For CAPTCHA, verification/2FA, and headless servers, use the [isolated desktop helper and manual fallback](docs/browser-renewal.md). It validates the intended fan account and transactionally replaces one named shared owner for both search and downloads. Native browser/platform qualification remains pending.

Local credential clearing and known host DB/API/backup/Trace exposure are described in the
[secret-hygiene guide](docs/secret-hygiene.md). The [bounded web-canary protocol](docs/web-canary.md)
is opt-in only; its default tool invocation performs no account access.

## Lidarr runtime compatibility

The session-health check, download retagging and the email indexer (with its merged mail libraries) are checked against the pinned Lidarr 3.1.4.5029,
3.2.1.5196 and 4.0.0.5292 builds. See the [support policy and packaged-runtime checks](tests/PackagedCompatibility/SUPPORT.md)
for exact inputs, scope and reproduction commands. Other builds require qualification.
