# Future ideas and questions

Ideas and open questions that are not planned yet. Each one becomes a plan, or
a decision in PLAN.md, when it is picked up; until then it lives here.

## Ideas

- **Test agent forwarding in real environments and make the setting more
  intuitive.** Today it is proven against the fixture (`LiveTests`
  `A_forwarded_agent_signs_for_the_server`, acceptance
  `Agent_forwarding_needs_the_global_switch` and
  `Agent_forwarding_is_scoped_unless_every_key_is_chosen`). Try it through a
  real jump host and against real servers (git over ssh, a second hop), and
  rework how the global switch, the per-session `forward agent` box and the
  scoped/all-keys choice read together in the form and in settings.

- **`check-updates.ps1` checks upstream SSH.NET.** Today it filters SSH.NET
  out of `dotnet list package --outdated` (`check-updates.ps1:161-166`: an
  `fkshh` prerelease always sorts below nuget.org's stable), and nothing else
  looks for a newer upstream release. Add a section like the terminal
  control's: the base version from `$Version` in `external/sshnet/build.ps1`
  (before `-fkshh`) against the newest stable on
  `https://api.nuget.org/v3-flatcontainer/ssh.net/index.json`. A newer one
  gives an `[update]` line: move `$Commit` to the new tag, check that
  `fkshh.patch` still applies, and bump to `<new>-fkshh.1` in the three pins.
  On 2026-11-29 the latest stable was 2026.0.1, our base. Goes into the next
  plan written after HARDENING (not added there: that round was already
  running).

- **Order the sessions yourself in the drawer, with auto-sort on/off.** Today
  the drawer always sorts sessions and folders by name, ignoring case
  (`SessionTree.cs:59, 69, 148`); dragging only moves a session between
  folders (`Drawer_drags_sessions_between_folders`). Idea: an `auto-sort`
  switch, on by default (today's behaviour); off, the drawer keeps the order
  you give it: drag a session or a folder up or down to place it, and the
  order is saved in `sessions.json`. Also look at organising more generally
  (moving several sessions at once, folder order, where new and imported
  sessions land). Raised by the user on 2026-11-30.

## Questions
