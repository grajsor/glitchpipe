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

## Questions
