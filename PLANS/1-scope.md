# 1. Scope

GlitchPipe is a Windows SSH and RDP client: one session per tab, an SSH
session in a native terminal (the Windows Terminal control) and an RDP session
in Windows' own Remote Desktop control, with saved sessions, a deliberately
modern algorithm allow-list and nothing to install.

**In the app:** key (with or without an OpenSSH certificate), SSH agent,
password, keyboard-interactive and Kerberos authentication; saved sessions in
folders, with passwords in Windows Credential Manager; import from
`~/.ssh/config`, PuTTY, KiTTY, SecureCRT, WinSCP, `.rdp` files and an export file, and export; sessions
that connect at startup, and reopening last time's tabs; reconnect after a
lost connection; per-session keepalive, compression, environment variables,
commands after login, port forwarding, a proxy, a jump host, agent and X11
forwarding, Kerberos delegation, terminal type and font, a session log and
wake-on-LAN; RDP sessions, directly or through an SSH jump host; a file tab on
an SSH tab's own connection; local programs in tabs (3.15); input sent to
several tabs; the session drawer with its folders; `ssh://` links (3.17); the Settings dialog for the
defaults and the look.

**Not in the app:** host certificates
(`@cert-authority`), `Match` blocks. Adding anything is a change
to the plan first.
