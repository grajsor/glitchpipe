# 9. Tests

The plan's items that have a test are in [ACCEPTANCE.md](../ACCEPTANCE.md), with the test. Each
of those is proven once, at the cheapest level that can prove it; UI tests
stay only for what only the window shows:

- **Unit** for pure logic: `known_hosts`, the allow-list, parsers (config,
  environment, forwards), the stores.
- **Live,** against the sshd fixture (`tests/sshd/up.sh`, in WSL or the
  fixture container; its instances and Kerberos realm are in TOOLING.md, "The
  fixture"). Kerberos live tests make their tokens with MIT GSS-API there
  (`tests/sshd/gss_client.sh`, `AuthRequest.KerberosContext`). On 2222, `sshtest2fa` is asked for the key and then keyboard-interactive
  (password and code), and `sshtest2step` for the password and then
  keyboard-interactive (the password again).
- **Acceptance,** the real exe driven through UI Automation and posted window
  messages, never OS input, never a changed system setting.
- **Windows host,** opt-in: `WindowsRdpTests` drive the RDP side against a
  real Windows RDP host, which the xrdp fixture cannot stand in for
  (ACCEPTANCE.md, "Against a real Windows host").
- **Internals:** the app gives `Ssh.Tests` its internals (`InternalsVisibleTo`),
  so a member only a test needs can stay `internal` (`BellSignal.Tone`); most
  tested types are public.
- **Running them** (commands, the fixture, switches, the machines):
  [TOOLING.md](../TOOLING.md#tests).
- **Isolation:** tests point `SSH_KNOWN_HOSTS`, `SSH_SESSIONS`,
  `SSH_SETTINGS`, `SSH_CONFIG`, `SSH_KEY_DIR` and `SSH_CREDENTIAL_PREFIX` at
  their own folder, `SSH_PUTTY_HOST_KEYS` at no key and `SSH_AUTH_SOCK` at their own agent (`TestAgent`) or at
  none, restore `recent.json`, and never touch the user's
  `~/.ssh`. `SSH_RECONNECT_INTERVAL` and `SSH_RECONNECT_GIVEUP` (seconds)
  shorten reconnect.
- **Performance** changes are measured against Windows Terminal + `ssh.exe`
  (`documentation/BENCHMARKS.md`); GlitchPipe uses less CPU and must stay so.

**Old unpacked copies:** a single-file build unpacks itself into
`%TEMP%\.net\<the exe's name>\<hash>` on its first start (about 162 MB, TOOLING.md
"Publish"), and .NET never deletes the old ones. Each start of the app deletes
the copies of an exe of that name that no one has started for a day. By the same
rule it deletes those of `Ssh.App.exe`, the exe's former name, and those of
releases started under the name they are downloaded with, `GlitchPipe-<tag>.exe`
and `Ssh.App-<tag>.exe`. A folder goes once it is empty; one of any other name
stays (`GlitchPipe-look`).
