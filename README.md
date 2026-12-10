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
4. **Folder** is `INBOX` by default. If you archive or filter these emails in Gmail, use `[Gmail]/All Mail`.
5. **Test**, then **Save**. Make sure **Enable RSS** is on and the Bandcamp protocol is on in your [Delay Profile](#delay-profile-dont-skip-this).

On each RSS sync Lidarr matches the emailed releases against your wanted albums and grabs them through the Bandcamp download client.

| Setting | Default | What it does |
|---|---|---|
| Encryption | SSL/TLS | SSL/TLS (993) or STARTTLS (143). There is no unencrypted option, and the server certificate is checked. |
| Look Back | 30 days | Only emails this recent are read, so old claims don't flood RSS. 1–365. |
| Format | FLAC | The format offered and downloaded (`#format=…`). The title carries the matching quality (`[FLAC]`, `[MP3 320]`, …), so pick one your quality profile accepts. |
| Page Reads Per Sync (advanced) | 3 | See below. 1–10. |

**What it reads, and what it never does.** It opens the folder read-only (IMAP `EXAMINE`), looks only at messages from `bandcamp.com` with a subject starting "Your download from", and fetches them with `BODY.PEEK`, so nothing is marked read. It never sets flags, moves, copies, deletes or expunges anything. Each message body is fetched once per Lidarr run.

**Artist and title come from Bandcamp, not the email.** A label's email names the label ("Your download from Big Label"), which would match no album. So for each new email the indexer reads that email's Bandcamp download page once, anonymously and with the usual 2-second rate limit, and takes the release's artist and title from it. Nothing else is fetched from Bandcamp until Lidarr grabs the release. To keep that gentle:

- At most **Page Reads Per Sync** new emails are looked up per RSS sync; the rest wait for the next sync. A looked-up email is remembered while Lidarr runs, so it is never read again.
- If a page can't be read (network error, server error), that email waits 30 minutes, then 1, 2, 4 … hours, up to a day. A page with no release data (usually an expired link) waits a day.
- If Bandcamp answers with a challenge page or HTTP 429, all page reads stop for an hour. The plugin never solves challenges.

Release titles look like `Artist - Album [WEB] [FLAC]`. Brackets and parentheses inside the artist or album name are dropped (`Blossom (Teenage Fire Remix)` becomes `Blossom Teenage Fire Remix`), because Lidarr's parser ignores bracketed parts and the title would match no album.

**Expired links.** Fresh emailed links download fine. Older ones can fail with Bandcamp's `ExpirationError`; the grab then fails with a message saying so. Add the address the email went to under Bandcamp **Settings → Fan → Payment email addresses** and grab again, or claim the release again for a fresh email.

**Privacy.** The username and password are stored as masked fields in Lidarr's database, like the Bandcamp password; anyone with access to Lidarr's database or API key can read them. The plugin never logs them, your email address, message contents or the emailed links (whose `sig` and `payment_id` work like a password for that download); log lines name an email by a short hash and its title. Lidarr itself records a grabbed release's download link in its history, as it does for every Bandcamp release.

## Limitations

- Search only finds albums you've bought on Bandcamp. No public search, and no automatic discovery of free releases. The email indexer only sees releases you claimed yourself.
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
Check that the emails are in the configured folder (Gmail users who archive them: `[Gmail]/All Mail`), are newer than **Look Back**, and come from bandcamp.com with a subject starting "Your download from". Forwarded copies don't count. Lidarr only grabs releases that match a wanted album, and the **Bandcamp** protocol must be on in your Delay Profile. Releases waiting on a download page read show up after a later RSS sync.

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
