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

## Done

- **`check-updates.ps1` checks upstream SSH.NET** (on master in `649cf20`,
  the tab-menu round): the base version in `external/sshnet/build.ps1` against
  the newest stable on nuget.org, with an `[update]` line and the steps.
