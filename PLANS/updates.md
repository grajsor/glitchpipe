# Updates

A release build (its version is `v<YYMMDD.N>`, see TOOLING.md) with a public
key built in (`UpdateKey.PublicKeys`, base64 SubjectPublicKeyInfo; one or more of them, any of which may have signed a
release, so that a lost or stolen key can be replaced by a spare that every installed copy knows already) checks
the releases (**Where it asks**, below) 30 s after the window is shown (the setting
`checkForUpdates`, default on), and while it runs every hour, every 12 hours,
every day (the default), every week or never (`updateInterval`), counted from the
app's start or the last of these checks. A changed interval counts at once. After one
of these that failed, or found the newest release not signed yet, the next comes within an hour, unless the interval is never or an update is ready.
A development build never checks, and an empty key means no network call at
all. Instead, a development build with a build time (`BuildTime`, set by
`build.ps1`) shows in every window, where the update pill would be, how long
ago it was built, to the minute: `built just now` under a minute, then
`built 53m ago`, `built 21h 53m ago`, `built 2d 21h 53m ago` (`AppVersion.Age`), in
`Dim` text in a `Line` outline of the pill's shape (`BuildAgeStyle`), not a
button; its tooltip is the version, the build time and `a dev build does not
update itself`. One app-wide timer at background priority ticks only when the
text next changes (`AppVersion.UntilAgeChanges`: just past each whole minute
of the age). A release build, and a test that sets
`SSH_UPDATE_VERSION`, show none. Only a release whose tag is `YYMMDD.N` and
newer than the running build (compared as date, then number) and that has both
`GlitchPipe-<tag>.exe` and `GlitchPipe-<tag>.exe.sig` is offered; without that pair, one with both
`Ssh.App-<tag>.exe` and `Ssh.App-<tag>.exe.sig`, the name before (never an exe of one name with the
signature of the other). A release without such a pair is never offered (`<tag> is not signed`). Releases since 261227.2 have the exe only as
`GlitchPipe-<tag>.exe`, with its `.sha256` and `.sig` (the user). A copy of 261226.2 or older looks for `Ssh.App-` only, and only
at the latest release: it says `(update <tag> not signed yet)` and needs one download by hand. Beside them stands `GlitchPipe-<tag>.build.txt`, for people: what the exe was built from (its commit, the
.NET SDK and runtimes, the packages, the SSH.NET patch and the terminal control's Microsoft commit). The app does not read it, and a release can be
without it. The exe is downloaded into
`updates\` in the folder of this PC (4.7), never one that Windows takes along to other PCs (a test's
`SSH_SETTINGS` folder holds its own `updates\`), as `Ssh.App-<tag>.exe` whatever its name in the release, so that copies
that share that folder share one download and clear up after each other, first as a `.part` file renamed
when complete, at most 512 MB (a larger answer is refused as it streams);
the release JSON and the .sig are read only up to 1 MiB each (a larger answer is
a failed check); a verified file is reused. Once a download is verified, the
other `Ssh.App-*.exe` and `.part` files in `updates\` are deleted, and when the
running build is up to date all of them but the latest release's are (another
build can share `updates\` and may be about to install it; a
file in use stays for the next check). Its signature is checked: ECDSA P-256 over
the SHA-256 of the exe's bytes (hashed as it is read, never loaded whole), DER
(`DSASignatureFormat.Rfc3279DerSequence`), base64, with the
built-in key. A signature that does not verify is not offered (`<tag> not
offered: its signature does not verify`) and the downloaded file is deleted.
The signature does not cover the tag, so the verified file's own product
version must equal the tag too, or it is not offered (`<tag> not offered: the
signed file is another version`): an old signed release served under a new tag
is refused (with `SSH_UPDATE_KEY`, a test key signing dev builds, this is skipped).

**Where it asks:** the latest release on GitHub (`api.github.com/repos/grajsor/glitchpipe`) first. Only when nothing comes of that, the one
on `scm.safehex.se`: GitHub cannot be reached, refuses (it takes 60 requests an hour from one address), does not answer within 30 s, has no
release, or has one that is not signed, whose download fails or stands still for 30 s, or whose signature does not verify. An answer from GitHub that this version is the latest, or a good newer
release, settles it, and the second is not asked. An unsigned or badly signed newer release there stays what is said when the second, behind it, calls this version the latest. With no good release from either, the app says what a site that answered said, GitHub's word before the
other's, else that the check failed. What is trusted is the signature, never the site: the same checks hold for both. The app names itself to both as `GlitchPipe`,
without its version; they see the address it asks from. Copies up to 261227.2 know only `scm.safehex.se`.
A release is made on `scm.safehex.se` and signed there; CI then copies it to GitHub as it is, where it is seen only once all its files are there, the signature among them.

A release's build time (About's `built`) is the time of its commit, so that every machine builds the same exe from it.

A copy with a test's instance name (`SSH_INSTANCE_NAME`) checks by itself only with an `SSH_UPDATE_URL`: a test never asks a site unasked.
The tests' switches cannot move a user's updates: `SSH_UPDATE_URL` counts only for a server on this PC (a loopback address)
or for one of the two built-in addresses, which is then the only one asked, `SSH_UPDATE_KEY` only with one on this PC, and `SSH_UPDATE_VERSION` with one on this PC or in a development build. A server on this PC is asked without
any proxy, which would send even that request to another machine. While a switch is set that says
whom the app trusts (`SSH_UPDATE_URL`, `SSH_UPDATE_KEY`, `SSH_UPDATE_VERSION`, `SSH_KNOWN_HOSTS`, `SSH_RDP_KNOWN_HOSTS`, `SSH_PUTTY_HOST_KEYS`, `SSH_FOLDERS`),
or any other variable that the app reads for its tests (`SSH_KEY_TRACE` writes down every key), About names it in a row of its own, `switches`, in `Warn`:
`SSH_KNOWN_HOSTS · set outside the app, meant for its tests`. `SSH_AUTH_SOCK` is not one of them (2.3).

A ready update shows a pill `update <tag>` in every window's title bar before
its menu button; the pill shows only while a newer signed release is ready.
Clicking a window's pill opens the update card in that window: title
`GlitchPipe <tag> is ready`, detail `downloaded and signature checked · you
have <current> · your tabs reconnect after the restart`, with file copies running in any window
also ` · 1 copy is running: the restart stops it` for one or ` · <n> copies are running: the restart stops them` for more (counted as the card opens), and `Restart Now`
(the default), `Later` and `What's New` (the release page in the browser).
Escape, a click outside or `Later` closes the card; `Later` hides the pill in
every window until the next start. An update once ready stays offered when a later
check fails or finds a release without a good signature; only the answer that this
version is the latest takes the pill and the card away. When the exe's folder is not writable (tried by
creating and deleting a file there when the card opens), the detail says
`can't replace <exe path>: no write access · download it from the releases
page`, and only `What's New` and `Later` show.

`Restart Now` (disabled while it runs) writes the tabs record as a close does.
Then, off the window's thread, it copies the downloaded exe to `<exe>.new`
(always a new file; one already there is deleted first),
hashing exactly the bytes it writes, and checks that hash against the
release's signature again. A copy that does not verify is deleted, and the
card shows `the update's signature does not verify` in `Bad`. Only then does
it delete an older `<exe>.old`, rename the running exe to `<exe>.old` and
`<exe>.new` to `<exe>`, start it with `--after-update` and the environment a local tab gets (3.15), and record and close
every window without the close question. Until the renames, `<exe>` is never touched. A
failed step puts the old exe back (trying for 5 s while another program, such as a virus scanner, holds one of the files), and the card shows the error in `Bad`. When it
cannot be put back the card says so, `the app is now <exe>.old: rename it back`, and the next `Restart Now` begins with putting it back.
While a copy of the app still runs from an older `<exe>.old` (another login's, say), the card says `<exe>.old is still in use · close every GlitchPipe and start it again`.
The windows close only once the new copy says that it runs: it says so (an event named after its process) as soon as it waits for the old
one to go. Until then the pill says `starting <tag>`, the card `starting <tag> · this copy closes once that one runs`. A new copy that ends before that is taken away again, the old exe is put back, and the
card, opened again if it was closed (without the keyboard, which may be in a terminal), says `<tag> ended as it started (code <n>) · the app is as it was`. One that has said nothing for 10 minutes and has no
window is ended, with `<tag> did not come up in 10 minutes`. The reason stays in every window's card until the next `Restart Now`.
Its windows closed and its lock released, the old copy waits, unseen, until the new one has drawn its first window (a second event). When the new
one ends before that, however it ends, or has no window after 2 minutes (it is then ended), the old exe is put back (trying for up to 2 minutes, as the user may have started the app meanwhile) and started again, with the tabs. A notice says so at once,
`<tag> ended before its window was up (code <n>) · this is the version you had` (or `<tag> had no window after 2 minutes · …`), and the update's card as well. At a logoff the new version stays. One that fails later than its first window is not taken back.
The new instance deletes `<exe>.old` (retrying for up to
5 s while the old process ends) and reopens the recorded tabs as a crash
reopen does, with the layout kept, whatever `reopenTabs` says. It never
hands itself to the closing window as a second start would: with
`--after-update` it waits up to 30 s for the old copy to exit and release the
single-instance lock, and only then carries on; after 30 s it opens its window
without handing itself over, and takes the lock and the handoff pipe once the
old copy exits.

Settings → Startup has both in a card of their own, `updates`.
Opening About runs a check at once, even with both off (a dev
build and a missing key still check nothing). With both off it only asks whether there is a newer
release and downloads nothing: the note says so and is a link, and the click downloads and verifies the exe as
any check does. The pill comes, and the note becomes `click to update`, once that is done; no card opens by itself. An update that
was ready before stays offered. About has no `updates` row; the
note after the version, right after it, is:

| State | Note after `v261214.2` | Tooltip |
|---|---|---|
| checking | `(checking…)` | none |
| up to date | `(up to date)` | none |
| a newer signed release is ready | `click to update` (the link) | none |
| a newer signed release is out, both settings are off | `click to download <tag>` (the link) | none |
| that click's download | `(downloading <tag>…)` | none |
| that download failed | `(download failed)` | the failure's message |
| the check failed (network, disk) | `(couldn't check for updates)` | the failure's message |
| the newest release has no `.sig` yet | `(update <tag> not signed yet)` | none |
| the `.sig` does not verify, or the signed file is another version | `(update <tag> refused: bad signature)` | the `not offered` reason above |
| dev build, no key built in, no `YYMMDD.N` release | nothing | |

The link closes About and opens the update card, the same as the pill, also
after Later hid the pill; `click to download` leaves About open.

About's row `contains` names the parts others made (`SSH.NET, Windows Terminal, BouncyCastle, .NET`) with the link `licences`, which shows their notices
in the same window (`THIRD-PARTY-NOTICES.txt`, built into the exe so that it goes along with every copy); Escape or `Back` goes back to About.

Releases are signed with the user's own key, which neither the release server
nor CI holds. The signing Pi signs a release as soon as it is published, but only the exe whose SHA-256 the CI box told it over a key of its own: what somebody else
puts on the release page gets no signature. The build itself is trusted: who can push a release tag, or controls the CI box or the build machine, can still get
one. Or the user signs by hand (TOOLING.md, "Signing a release":
`tools/release-signing/new-update-key.ps1` makes the key pair and prints the
public key for `src/Ssh.App/UpdateKey.cs`;
`tools/release-signing/sign-release.ps1 -Tag <YYMMDD.N> -Sha256 <hash>` signs and uploads). A
key's passphrase is asked and never stored, the token is never printed, and
every request checks the server's TLS certificate.
