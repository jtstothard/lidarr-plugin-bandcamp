# Glossary

**Fan session**
: An authenticated Bandcamp fan account session. It is usable when the live fan_id lookup on the
  Bandcamp homepage returns a fan id. That lookup is the only test of liveness.

**Identity cookie**
: The `identity` cookie Bandcamp issues to a logged-in fan. It is the fan session's token, stored in
  the authentication owner's `Cookies` setting, either pasted by the user or written there after a login. Its own
  expiry field is ignored.

**Authentication owner / named configuration**
: A saved Bandcamp download-client definition with a unique Name and empty Shared Authentication
  selector. It owns one account's cookie, credentials and challenge state in existing Lidarr provider
  settings. Consumers select its exact name explicitly; no account equivalence is inferred.

**Shared Authentication selector**
: The name of an authentication owner selected by an indexer or downloader. Local legacy secrets
  remain saved but inactive while selected. Empty means independent legacy authentication.

**Session provider**
: The per-authentication-owner component that hands out the current fan session. It validates the
  identity cookie, logs in with the stored credentials when the cookie is dead (one login at a time),
  validates a replacement before atomically saving it, and records the typed session state.
  Named consumers resolve current saved owner settings when executing; they do not own cookie copies.

**Login challenge**
: A login Bandcamp won't complete with email and password alone: an emailed verification code
  (VerificationRequired) or a captcha (CaptchaRequired). Captchas fall back to cookie paste.

**Pre-grab auth gate**
: The check in `Download()` that asks the session provider for a valid session before enqueueing a
  grab. With no session available, the grab fails as a download-client failure (Lidarr backoff)
  instead of a failed, blocklisted release. Free download page links skip it: they need no session.

**Free download page**
: The download page behind a release's "Free Download" button when the artist offers it free with no
  email required: `https://bandcamp.com/download?fsig=…&id=…&ts=…&type=…`, signed by Bandcamp with
  `fsig` and exposed as `freeDownloadPage` in the album page's `data-tralbum`. Bandcamp serves it to
  logged-out fans, so the plugin fetches it with no account cookie and never renews a session over it.

**Email-gated / $0 claim**
: A free release that asks for an email address, or a name-your-price release bought at $0. Bandcamp
  completes both through its email or checkout step and mails a download link. The fan does that step in
  their browser; the plugin never submits an email address or touches `/checkout`.

**Emailed claim link**
: The link in Bandcamp's "Your download from …" email after an email-gated or $0 claim:
  `bandcamp.com/download?from=email|code&id=…&payment_id=…&sig=…&type=…`, with no `fsig`. Its `sig` and
  `payment_id` grant that download, so it is never logged. Grabs go through the fan session.

**Email indexer**
: The optional "Bandcamp Email" RSS indexer. It reads emailed claim links from the user's mailbox over IMAP,
  read-only, and names each release from one anonymous read of its download page. By default every
  Bandcamp download email in the folder counts; "Only Starred Emails" limits it to flagged ones, since anyone
  who knows the address can trigger such an email.

**Bandcamp blocklist**
: `BandcampBlocklist`, the plugin's `IBlocklistForProtocol` for the Bandcamp protocol. Lidarr only blocklists
  failed grabs of protocols that have one. It only blocks emailed claims, by exact title, indexer and the
  email's publish date (to the second); purchases and search results are retried, never blocked.

**Preview stream**
: The 128kbps `mp3-128` audio behind the play button (`/stream`, `stream_redirect`, bcbits `/stream/`).
  A preview of the release, not a download; the plugin refuses these URLs.

**User-assisted renewal**
: A visible isolated Bandcamp login on the user's desktop, followed by minimal identity extraction and read-only expected-fan validation through the named owner's existing replacement transaction. The user personally completes CAPTCHA, verification and account selection.
