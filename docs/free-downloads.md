# Free and name-your-price downloads (#73)

User guide: [README → Free and name-your-price downloads](../README.md#free-and-name-your-price-downloads).
Terms: [GLOSSARY](../GLOSSARY.md) (free download page, email-gated / $0 claim, preview stream).

## What Bandcamp exposes (observed 2026-12-10)

One anonymous GET each of a public free track page and the free download page it links to, plain
`curl`, no cookies. No challenge appeared. No statdownload or file request was made.

- Album/track page `data-tralbum`:
  - `freeDownloadPage`: `https://bandcamp.com/download?fsig=<32 hex>&id=<item id>&ts=<unix>.<frac>&type=track`,
    filled only for a free release with no email requirement.
  - `current.download_pref`: `1` for free (root also carries `FREE: 1`).
  - `current.minimum_price`, `current.require_email`, `current.require_email_0`.
  - The field is `download_pref`, not `download_pref_sym`.
- The free download page, fetched logged out, has the same `#pagedata` `data-blob` as a purchase
  download page: `digital_items[0].downloads{format:{url,size_mb}}` for all eight formats. Its format links
  are `https://popplers5.bandcamp.com/download/track?enc=<format>&fsig=…&id=…&ts=…`, which the existing
  statdownload resolver already rewrites to `/statdownload/…`. The blob also carries `logged_out_fan`,
  `is_pure_free`, `is_name_your_price` and `stale_free_download`.
- Statdownload for a free link, anonymous: never `result: ok`. It answers `result: err`,
  `errortype: ExpiredFreeDownloadError` with a fresh `retry_url`
  (`https://popplers5.bandcamp.com/download/track?enc=…&fsig=…&id=…&ts=…`). A GET of that URL served the
  file directly (200 `audio/mpeg`, ID3 header) for a 1.6 MB free track. Page cookies (`cart_client_id`,
  `BACKENDID3`) made no difference. An empty `retry_url` means the claim expired.
- Emailed claim links (three real "Your download from …" emails, 2022): plain-text body "To start your free
  download of "<title>," please click the following link", sender display name = artist or label, link
  `http://bandcamp.com/download?from=email&id=<10>&payment_id=<10>&sig=<32>&type=album` (one used
  `from=code`). No `fsig`, and plain `http`. Purchase receipts use
  `https://bandcamp.com/download?from=receipt&payment_id=…&sig=…` instead.
- One of those 2022 emailed links still opens its download page anonymously (all eight formats,
  `payment_type: "email"`), but statdownload answers `ExpirationError` with an empty `retry_url`. A
  third-party tool reports that an expired emailed claim downloads only when its payment email is linked to
  the fan account, so emailed links go through the account session.
- Third-party tools confirm the other two cases: email-gated free releases and $0 name-your-price go
  through `POST /email_download` or the checkout, and Bandcamp mails a download link. Bandcamp's Help
  Centre says a $0 purchase is not added to the collection.

## Phase 1 (this change)

| Input URL | Session | Requests |
|---|---|---|
| `bandcamp.com/download?…fsig=…` | none; skips the pre-grab gate | download page → statdownload → file, no cookie |
| `artist.bandcamp.com/album/…` or `/track/…` | required | collection lookup; on a miss, one anonymous GET of the public page; if `freeDownloadPage` is valid, the anonymous flow above |
| other `bandcamp.com/download?…` (purchases, and emailed links: `http` is upgraded to `https`) | required | unchanged |
| `/stream`, `stream_redirect`, bcbits `/stream/` | n/a | refused before any request; the client rejects the release |

- Email-gated free (`download_pref == 1`, no `freeDownloadPage`) and $0 name-your-price
  (`minimum_price == 0`) fail with a message naming the release page and telling the fan to claim it in
  the browser and push the emailed link. Nothing is posted.
- The statdownload resolver follows `retry_url` only for `ExpiredFreeDownloadError`, and only to
  bandcamp.com or bcbits.com hosts. Purchase `ExpirationError` handling is unchanged.
- Free-download failures never call `RenewAsync`, because a free link says nothing about the account
  session.
- Download page detection now requires the host to be `bandcamp.com` or a subdomain of it. Previously any
  host ending in `bandcamp.com` passed.
- Error messages name the release title, never the signed download page URL.
- Rate limiting (2 s, key `bandcamp`) and 429 handling are unchanged. The public-page fetch reports a
  Fastly challenge page as an error and doesn't retry.

Lidarr already has an entry point: `POST /api/v1/release/push` with `protocol: "Bandcamp"` reaches
`BandcampDownloadClient.Download`. No new UI or command is needed.

Fresh emailed link (a $0 name-your-price claim with `require_email_0`, emailed 2026-12-10):
`https://bandcamp.com/download?from=email&id=<10>&payment_id=<10>&sig=<32>&type=track`. The link is now
`https`; the 2022 ones were `http`. Fetched anonymously, the page listed all 8 formats with
`payment_type: "email"`, and statdownload answered `result: ok` with a `download_url`. So a fresh emailed link
works without an account, and only aged ones need it. The session route handles both. The session leg itself
(identity cookie on an emailed link) is not separately exercised.

## Emailed links, picked up automatically (#75)

The opt-in **Bandcamp Email** indexer (`Indexers/BandcampEmail/`) reads the mailbox over IMAP and offers
each "Your download from …" email as an RSS release; the README section "Pick up emailed free downloads
automatically" is the user-facing description. Decisions:

| Question | Decision | Why |
|---|---|---|
| Which mail | From `bandcamp.com` or a subdomain, subject starting "Your download from", link with `from=email` or `from=code`, `payment_id` and `sig`, no `fsig`. `http` links become `https`. | Matches the observed emails; IMAP `SEARCH` is only a substring prefilter, so every message is checked again client-side. |
| Mailbox access | `EXAMINE`, `BODY.PEEK[]`, `LOGOUT`. Never `SELECT`, `CLOSE`, `STORE`, `COPY`, `MOVE`, `EXPUNGE`. TLS only (SSL/TLS or STARTTLS), certificate checked, password login only (XOAUTH2/OAUTHBEARER removed). | The user's mailbox is not ours to change. `CLOSE` could expunge, so the folder is never closed. |
| Artist and title | One anonymous GET of the emailed download page; `digital_items[0].artist` and `.title`. The sender name is used only if the page names no artist. | Label emails name the label. The same page already tells the grab which formats exist, so it is the cheapest correct source. |
| Page read limits | Max `Page Reads Per Sync` (default 3, max 10) per RSS sync; results cached by a hash of `payment_id` for the process lifetime; failures back off 30 min doubling to 24 h; a page without release data waits 24 h; a challenge page or 429 pauses every page read for 1 h. All reads go through `BandcampHttpClient` (2 s, key `bandcamp`). | Issue #75 allows one read per new email and no polling. Unresolved emails are skipped, not guessed: a wrong artist could grab the wrong album. |
| Title and format | `Artist - Album [WEB] [<format>]` from the same builder as search results, brackets removed from the names; `Format` setting (default FLAC) sets the tag, `#format=` and the size from the page. One release per email. | Lidarr's parser drops bracketed name parts (see the v1.3.1 push note). A setting lets MP3-only profiles work. |
| Release identity | GUID `bandcamp-email-<16 hex>-<format>` where the hex is a SHA-256 prefix of `payment_id|id`. | Stable across syncs and never exposes `payment_id`. |
| Expired links | `ExpirationError` from statdownload on an emailed link fails the grab with: add the address under Bandcamp Settings → Fan → Payment email addresses, or claim again. An emailed page with no downloads says the same. | Matches the behaviour observed for aged links in #74. |
| Failures | Mailbox errors mark the indexer failed (`RecordFailure`, so Lidarr backs off and warns) with a fixed message; MailKit's own messages are never passed on. | Server replies can quote usernames. |
| Dependencies | MailKit/MimeKit 4.17.0 and BouncyCastle 2.6.2 merged and internalized by ILRepack. | One-DLL distribution; Lidarr ships its own, different copies. See `tests/PackagedCompatibility/SUPPORT.md`. |

Not done: no persistent cache (after a restart each still-recent email costs one more page read, within the
per-sync cap), no OAuth login (app passwords only), and no live run against a real mailbox and Lidarr yet.

## Phase 2: discovery assessment (deferred)

Automatic discovery would need a list of candidate releases. The collection can't supply one, because free
downloads never enter it. The other sources are public search (`/search`, robots-disallowed and already
dormant in this plugin) or crawling artist and label pages. Either is the bulk scraping the Acceptable Use
Policy prohibits, so automatic discovery is out of scope.

The clean part is already in Phase 1: classifying a page the user names. Pushing an album URL reads that one
page's `data-tralbum` and either downloads the artist's free link or links back to the page with what the fan
needs to do. A follow-up could expose the same check as an on-demand action, such as a download-client
`RequestAction` that returns the classification without grabbing. It should stay one page per user request,
with no background polling.
