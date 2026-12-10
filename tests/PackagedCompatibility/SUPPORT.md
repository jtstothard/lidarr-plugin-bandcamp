# Session-health runtime support (#57)

Release publication is now gated by [RELEASE-GATE.md](RELEASE-GATE.md) (#58).

The corrected plugin supports the three exact Lidarr builds below. The oldest supported
build is **3.1.4.5029**. **3.2.1.5196** was the newest public release entry on 2026-11-14;
**4.0.0.5292** (develop, .NET 10) was added on 2026-12-10 as the newest public entry. No compatibility claim is made for earlier builds,
intervening builds, future nightlies, or other runtime contracts merely because their
version falls between these endpoints. Add a build to the tested matrix before claiming
support for it. Plugin v1.1.2 remains incompatible with 3.2.1.5196.

| Lidarr build | Health warning constructor | Managed packaged scenarios |
| --- | --- | --- |
| 3.1.4.5029 | legacy four arguments | healthy, warning, restored, disabled, multiple, retag, email |
| 3.2.1.5196 nightly | five arguments including reason | healthy, warning, restored, disabled, multiple, retag, email |
| 4.0.0.5292 develop | five arguments including reason | healthy, warning, restored, disabled, multiple, retag, email |

[matrix.json](matrix.json) pins official Linux x64 archives, release/asset IDs, release
commits, archive hashes and extracted Core hashes. Each scenario uses a fresh process,
the same packaged plugin DLL, and only that build's application assemblies. On macOS
arm64 this executes their managed IL under host .NET 10.0.3; it does **not** establish
native Linux startup, plugin discovery, or the archive's .NET 8 host behavior. Assembly
binding accommodation and member compatibility are separate; a pinned assembly version
alone cannot repair a removed constructor.

## Retag policy (Lidarr 4, v1.3.1)

Lidarr 4 renamed `AudioTag.MusicBrainzReleaseTrackId` to `MusicBrainzRecordingId` and swapped
what `MusicBrainzTrackId` holds:

| Lidarr | `MusicBrainzTrackId` | other property |
| --- | --- | --- |
| 3.x and earlier | recording | `MusicBrainzReleaseTrackId` = release track |
| 4.x | release track | `MusicBrainzRecordingId` = recording |

Up to v1.3.0 the plugin referenced the 3.x property directly. On Lidarr 4 the whole retag method
failed to JIT with `MissingMethodException`, and the catch logged it at Debug. Production
(4.0.0.5236) therefore imported Bandcamp's own tags only, and an untagged free single track failed
Lidarr's album match (64.5 % vs 80 %). `BandcampAudioTagTrackIds` now picks the generation from
the loaded type by reflection, with neither generation-specific property as a compile-time
reference. An unrecognised shape writes the other tags and logs a warning; retag failures log at Warn.

The `retag` scenario runs the packaged `ApplyCanonicalTagsToFile` on `Fixtures/silence.flac`
(0.25 s of ffmpeg-generated silence, no metadata) through each runtime's own `AudioTag` and
TagLib. It reads the file back through Lidarr's own `AudioTag` → `ParsedTrackInfo` conversion,
so the expected recording and release-track IDs come from each version's own semantics, not
the plugin's. Against the published v1.3.0 package this scenario passes on both 3.x builds and fails
on 4.0.0.5292 with the production exception. The 4.0 ABI scan of v1.3.0 reports exactly the two
removed accessors.

## Email indexer and merged mail libraries (#75)

The optional Bandcamp Email indexer uses MailKit 4.17.0, MimeKit 4.17.0 and BouncyCastle.Cryptography
2.6.2. Lidarr installs one DLL per plugin, so `src/Lidarr.Plugin.Bandcamp/ILRepack.targets` merges the
three into `Lidarr.Plugin.Bandcamp.dll` (Release builds) and internalizes them. Every supported Lidarr
ships its own MailKit, MimeKit and BouncyCastle for email notifications, in versions that differ from
build to build; the merged copies have no public types and no separate assembly identity, so the two
never meet. The merged code's remaining framework references (`System.Formats.Asn1`,
`System.Security.Cryptography.Pkcs`, version 8.0) are satisfied by every supported runtime. MailKit
4.17.0 is the first 4.x release clear of GHSA-9j88-vvj5-vhgr (STARTTLS response injection) whose net8.0
dependencies stay at 8.0. 4.18 raises them to 10.0 (`System.Formats.Asn1` 10.0.13), which has not been
checked against Lidarr 3's .NET 8 runtime.

The `email` scenario runs the packaged DLL against each runtime and checks:

- no exported type or assembly reference from MailKit, MimeKit or BouncyCastle; MailKit's `ImapClient`
  is present but internal; none of the runtime's own copies is loaded;
- Lidarr's own container scan (`AutoAddServices` over the plugin assembly, with Lidarr's DryIoc rules)
  registers no service type from the merged libraries, registers the indexer, mailbox reader and
  release cache, and resolves the cache as a singleton;
- the same scan registers `BandcampBlocklist` as an `IBlocklistForProtocol` (Lidarr ships one only for
  torrent and usenet); the container composes the runtime's own `BlocklistService` with it, and that
  service blocklists a failed emailed claim (a `DownloadFailedEvent` carrying grab-history data) and
  rejects the same release on the next sync while letting a later claim through, and still offers a
  purchase whose grab failed (its row blocks nothing);
- Lidarr's `SchemaBuilder` builds the settings schema (field order including **Only Starred Emails**, masked username and password,
  2 encryption and 8 format options) and reads changed values back with `ReadFromSchema`;
- the indexer, built from that runtime's types, passes `Test()` and `FetchRecent()` turns one synthetic
  email into `Probe Artist - Probe Album [WEB] [FLAC]` through a loopback TLS IMAP server
  (`FakeImapServer.cs`, shared with the unit tests) and one fake, cookie-less download page read;
- the IMAP session used `EXAMINE` and `BODY.PEEK` only: no `SELECT`, `STORE`, `COPY`, `MOVE`,
  `EXPUNGE`, `CLOSE`, `APPEND` or `DELETE`, and no message gained a flag.

Only loopback traffic is involved; no credentials, mailbox or Bandcamp request.

## Lidarr 4 installer asset

Lidarr's plugin installer selects the release asset whose name contains `net<runtime major>.0.zip`:
Lidarr 3 (.NET 8) takes `net8.0.zip`, Lidarr 4 (.NET 10) takes `net10.0.zip`. The plugin still
compiles for net8.0. Releases carry the one gated DLL in both ZIPs. The behaviour matrix already
runs that DLL's IL on host .NET 10 against each runtime. `verify_distribution.py` requires the
`net10.0` ZIP to contain exactly the gated DLL bytes, and the workflow topology check requires both ZIPs
to be checked, transported and published. Release notes state `Minimum Lidarr Version: 3.1.4.5029`,
which the installer honours.

## Constructor policy

Keep both generations behind `BandcampHealthResult`. The adapter discovers the reason
type in the actual loaded Core assembly and selects the exact available signature. The
modern type/member is never a compile-time reference; the removed legacy constructor
is never a direct call in the plugin's IL. Missing reason values or unexpected signatures
fail explicitly rather than choosing an accidental enum default or swallowing an error.
The unchanged one-argument constructor creates healthy results.

The modern warning uses `DownloadClientStatusSingleClient`, Lidarr's reason for warnings
naming unavailable download clients. This also applies to several named Bandcamp clients:
the check cannot conclude that **all Lidarr download clients** are unavailable, so
`DownloadClientStatusAllClients` would be misleading. Both generations use the download
client failures wiki fragment. The packaged assertions verify the modern reason by name,
warning severity, client names and the independently specified expired-cookie description.
The restored scenario checks warning and OK on the same health-check instance, separated
by successful real-provider validation through the fake HTTP boundary.

Session providers, typed problems, settings and renewal ownership are unchanged. No
credentials, schema migration, Lidarr service, Bandcamp network calls or media downloads
are needed. Only pinned public source/release assets and build dependencies are fetched.

## Reproduce the build and package

Use SDK **10.0.103** (`global.json`, no roll-forward). Build references are the Lidarr
plugins commit **e42a7ca4fd633e021d69da7daa0368b870b0282e**, not a moving branch.
CI pins this same commit. In a fresh checkout, prepare the ignored `ext/Lidarr` directory:

```sh
git init ext/Lidarr
git -C ext/Lidarr remote add origin https://github.com/Lidarr/Lidarr.git
git -C ext/Lidarr fetch --depth 1 origin e42a7ca4fd633e021d69da7daa0368b870b0282e
git -C ext/Lidarr checkout --detach FETCH_HEAD
python3 - <<'PY'
from pathlib import Path
p = Path('ext/Lidarr/src/Directory.Build.props')
s = p.read_text()
assert s.count('<AssemblyVersion>10.0.0.*</AssemblyVersion>') == 1
p.write_text(s.replace('<AssemblyVersion>10.0.0.*</AssemblyVersion>',
                       '<AssemblyVersion>2.0.0.0</AssemblyVersion>'))
PY
dotnet build Lidarr.Plugin.Bandcamp.slnx -c Release -p:TreatWarningsAsErrors=false -p:Version=0.0.0-compat57
dotnet test tests/Lidarr.Plugin.Bandcamp.Test/Lidarr.Plugin.Bandcamp.Test.csproj -c Release --no-build --logger 'trx;LogFileName=issue57.trx'
mkdir -p artifacts
python3 - <<'PY'
import zipfile
with zipfile.ZipFile('artifacts/Lidarr.Plugin.Bandcamp.net8.0.zip', 'w') as z:
    z.write('src/Lidarr.Plugin.Bandcamp/bin/Release/net8.0/Lidarr.Plugin.Bandcamp.dll',
            'Lidarr.Plugin.Bandcamp.dll')
PY
```

Do not reinitialize or overwrite someone else's existing reference checkout. Verify its
HEAD and local assembly-version edit first. This pins SDK, source references and explicit
package versions; it does not claim hermetic NuGet availability or identical ZIP timestamps
across machines. The tested ZIP and DLL hashes are recorded for each invocation.

## Commands for #58

From the repository root:

```sh
# Retained exact v1.1.2 / 3.2.1.5196 control, including missing-Core rejection:
python3 tests/PackagedCompatibility/run.py
# Supply the actual ZIP intended for distribution. This command never rebuilds it:
python3 tests/PackagedCompatibility/run_matrix.py artifacts/Lidarr.Plugin.Bandcamp.net8.0.zip --receipt artifacts/compatibility.json
```

`run_matrix.py` exits nonzero for a hash mismatch, missing dependency, failed process or
failed behavioral assertion. Successful output records the ZIP/DLL identities, all pinned
inputs, host version, process IDs, loaded application assembly identities/paths/hashes,
and observable results. Paths under disposable directories are normalized in the receipt.
`--scenario healthy` (repeatable) supports focused diagnostics; release qualification
must omit this option so all five scenarios run. Cached archives are hash-checked every use.

#58 packages once and runs `gate.py` against that ZIP, retaining the receipt and hashes.
Publication requires both the behavioral matrix and supplementary direct-reference scan;
see RELEASE-GATE.md for exact commands, CI topology and recorded evidence.
A scanner cannot verify the reflective adapter's semantic reason selection; the behavioral
matrix is authoritative. Missing scanner dependencies must still fail #58's scan.

Refresh the nightly in a reviewed change: resolve the newest official release via GitHub's
release API, record version, commit, IDs and publication time, verify the downloaded asset
against its API digest, compute the extracted Core hash, update `matrix.json`, and run the
full matrix on the distribution artifact. Keep `inputs.json` and `evidence.json` as the
historical v1.1.2 control; do not move that control to a newer nightly.

## Observed evidence (2026-11-14, macOS arm64)

- `red-evidence.json`: source at integration tip 4125c79, packaged before the fix;
  3.1.4.5029 healthy/warning passed, then 3.2.1.5196 healthy failed with the exact
  missing four-argument constructor. The receipt records that failing invocation.
- `matrix-evidence.json`: corrected package; all ten runtime/scenario invocations passed.
  Restored records `warningBeforeRestore: true`; disabled returns OK despite a recorded
  problem on an inactive client; multiple names both affected clients and their causes.
- Original `evidence.json` and `inputs.json`: retained unmodified diagnostic and hashes.
  The exact control was rerun after extending the harness and passed again, with
  `behavioralPassed: false`; this is a diagnostic success, not healthy behavior.
- Ordinary unit suite: **143 passed, 0 failed, 0 skipped**. Source build: 0 errors;
  existing upstream obsolescence/style and test analyzer warnings remain. Harness build:
  0 warnings, 0 errors. CI/Linux execution has not been observed for this change.
