# The rules every WSL plan carries

Every plan for the build laptop copies the sections from "Where things go" to
"Review Focus" **word for word**, filling in only the `<…>` parts. The agent there reads only its plan, so a
rule that isn't in the plan doesn't exist for it. The handoff comes after them.

**Every task in the plan ends with this step**, word for word, in place of a
plain commit step (the agent loses track of its todo list after a few tasks,
and a reminder only at the top of the plan is forgotten too):

```markdown
- [ ] **Last step:** commit `<message>` together with `<X>-RESULT.md`, push, and mark this task done in the
  todo list. Then read the next task in this plan and mark it as in progress.
```

The last task's step ends after "todo list".

Where these came from (2026-11-28 to 2026-12-02): rounds where the agent
loosened or deleted tests until they passed, gave false "can't be
automated" reasons, re-ran the whole set after every fix, ran 10× batches,
kept a stopped round going, and kept tests alive for screens a later task
removed.

---

## Where things go

- **Branch:** `<branch>`, from its tip (this plan's commit or later). Never
  merge, never push `master`.
- **Machine:** the build laptop, for the whole round, with its own WSL fixture. <If real-Windows RDP tests
  run: `SSH_WINRDP_HOST=RDP_VM_HOST`, `SSH_WINRDP_USER=RDP_VM_USER`,
  `SSH_WINRDP_PASSWORD=RDP_VM_PASSWORD`, `SSH_WINRDP_DOMAIN_USER=RDP_VM_DOMAIN_USER`
  from infra.env.>
- **Treat the desktop as locked** (the laptop's is logged on, but its tests also run where it is not). Use posted messages, UI Automation and the
  attached-thread key state (`AppDriver.HoldModifiersAsync`/`ChordAsync`)
  only. Never SendInput, keybd_event, or the real key or mouse state.
- **How to run one test:** `dotnet build ssh.slnx -c Release` (this compiles
  the tests; `-NoTest` below publishes only the app), then
  `.\build.ps1 -NoTest -NoUpdateCheck`, then
  `$env:SSH_ACCEPTANCE = '1'; $env:SSH_ACCEPTANCE_EXE = "$PWD\Ssh.App.exe"; $env:SSH_KEY_TRACE_DIR = "<a folder outside the test folders>"`,
  then `dotnet test tests\Ssh.Tests\Ssh.Tests.csproj -c Release --no-build --filter "Name=<Test>"`.
  Republish after every app change, sabotages included.
- **The fixture first, once:** at setup, `wsl.exe -e bash tests/sshd/up.sh`
  until it says `fixture is up`, and leave it up for the whole round (it ends
  with the round, below). A test that is skipped (Inconclusive), or that fails
  before its first assertion, is the environment until shown otherwise: the
  fixture (is it this checkout's? `up.sh` again), or the window in front
  (`RealInput` needs the app there). Look there before the code, and never
  count a skipped run as a run.
- **Report:** `<X>-RESULT.md`, committed on the branch with every task's
  commit and pushed with it; it is the only place the runs are seen. Its
  content is replaced each round, and the file is removed at merge.
- **Commits:** one per task with the message given. Stage files by name. No
  attribution trailer of any kind (no `Co-Authored-By`).
- **Never change `external/terminal/` or `external/sshnet/`** <unless this
  plan is about them>.

## The stop rule and the limits (read this first)

- **A test may not pass by asking less.** Never remove, widen or skip an
  assertion. Never swap the user action a test performs. The driver never
  acts for the user: a test does what the user would do, through the
  existing helpers the plan names.
- **Time limits:**
  - one failure gets **at most two fix attempts or 20 minutes**, whichever
    comes first;
  - one task gets **at most 90 minutes**.
- **When a limit is reached, or a test can only pass by asking less:**
  - leave the test **failing** (red, not `Inconclusive`);
  - write an **OPEN** entry in the report: the test, the failing assertion
    and its message, your diagnosis with evidence (traces, logs), and what
    you tried;
  - commit the honest state, push;
  - go on to the next task that doesn't depend on it (see **Dependencies**).
    Skip a task that depends on it with `OPEN: skipped, depends on Task N`.
    If no independent task is left, the round ends.
- **An ended round stays ended.** Only the development machine or the user
  restarts it. No task takes over another task's failure budget.
- **"Can't be automated"** only with the missing message or API named,
  after trying the route the plan gives.
- **Run only the tests this plan names.** This overrides the
  superpowers skills' own test runs: executing-plans' suite runs, its
  final whole-branch review and finishing-a-development-branch are **not
  used** in this round (never merge). The development machine vets the
  round. The round ends when the last task is pushed.
- **Never stop early on your own judgment.** Do not end a round to save
  context, time or effort, or because the rest "looks too big". The round
  ends only when the last task is pushed, or by the stop rule above (with
  its OPEN entry). **A full context is not a reason to stop:** let it be
  compacted, re-read the plan and the report, and carry on with the next
  step. Only a usage limit or a crash can end a session early; push after
  every task, so that little is lost. (2026-12-03: an agent stopped three
  rounds early, the last one at "its context limit" with the context 53 %
  full.)
- **The round's last act is the done tag,** however the round ends (the
  last task pushed, or the stop rule): after the last push and the fixture
  down, `git tag -f done/<branch>` and `git push -f origin done/<branch>`,
  and nothing after it, not even a report fix. The development machine
  watches for the tag, deletes it and starts the vet; never push it before
  the round has ended.

## Global Constraints

- `dotnet build ssh.slnx -c Release` gives `0 Warning(s)`.
- **A new test is nightly-only.** It gets `[TestCategory("Release")]` only
  when the plan says so, and the plan names every new test method.
- **Test first:** each new test is run and fails before the code. The
  failing run goes in the report. A geometry test that already passes is
  recorded as passing, and its sabotage is then its proof.
- **Sabotage:** every new or rewritten test names a sabotage, a one-line
  break of the app that is never committed. Run the test against it: it
  must fail at the named assertion. Revert, then pass once. Both runs go in
  the report.
- **No repeat batches:** a test runs once per change, never 10× or 20×.
- **No either-or waits:** a wait waits on the one state the plan names, and
  that state is false before the action. **No new sleeps**, except a
  negative window (before asserting that something did NOT happen), with a
  comment.
- **Never drop, loosen or log away an assertion,** and never delete a
  failing test. A migrated test keeps the target assertion the plan gives
  it.
- **Assertion ledger** in the report: `git diff <base> -- tests/`, every
  changed or added `Assert*` or wait line with its reason.
- **The final run:** the affected tests the plan names, **once** each. A
  failure there is fixed and proven with **only that test** (plus its
  sabotage). At most one more run of the set, and only if a fix touched
  shared code. Never `.\build.ps1 -Acceptance -Full`, never a whole
  category.
- **The round ends with the fixture down:** after the final run, in the
  branch's checkout, `wsl.exe -e bash tests/sshd/down.sh`, so its daemons
  hold no files there and the worktree can be removed. (The next checkout's
  `up.sh` stops them anyway, but only once it runs.)
- **Every test that drives a changed screen is named,** nightly-only tests
  included (search all tests for the screen's AutomationIds). When a later
  task removes or rewrites a screen, the earlier tasks list the tests to
  skip ("Task N rewrites them").
- **New or changed XAML:** the layout is in the plan (widths, columns,
  wrapping), and the report gives the exe's path for the user's look; the
  look is the check. No test measures alignment, gaps, sizes, colours or
  wording. A test is added only when a layout can lose the user something
  (a button pushed out of reach, a field clipped at the smallest window),
  and then by extending an existing one (the user, 2026-12-10).
- **Docs and counts in step:** PLAN.md first (behaviour), DESIGNGUIDE,
  SCREENS, ACCEPTANCE (rows, "By hand"), and the test count in README,
  ACCEPTANCE "Run" and the `build.ps1` header.

## App invariants: do not break these

PLAN.md is the authority (2 for security, 6 for performance). A task that
would change one of these says so in the plan, with the user's decision;
otherwise it is a stop: write it as OPEN.

**Security**
- Only `AllowList` algorithms are ever offered. Adding one is a PLAN.md 2.2
  decision, never a code change on its own.
- Host keys are verified before any authentication. An unknown key asks and
  is never accepted without a yes. A changed key fails the connect; only the
  user's **Replace** (Cancel is the default) puts the new key in, and then the
  old key is no longer trusted. An RDP tab's jump host has no Replace. Key
  types known_hosts already holds are asked for first. `@revoked`, patterns
  included, always wins.
- known_hosts stays OpenSSH-compatible: lowercase host, `[host]:port` when
  not 22, plain appends, never reordered. Only a Replace or Forget rewrites
  it: that host's entries go, every other line stays byte for byte. A host
  name that would change a line's meaning is refused in `Session.ParseTarget`.
- Passphrases and key material are never stored. A saved password lives only
  in Windows Credential Manager. Nothing secret goes into a settings or
  session file, a log, a trace, a message, an accessible name or the report.
  Password boxes are cleared after use; a hidden question never echoes. Every
  export is encrypted whole.
- A paste loses every C0/C1 control and DEL except tab, CR and LF, and LF
  becomes CR: pasted text never carries an escape.
- The terminal binaries are exactly the committed build (`SHA256SUMS`, checked
  by a test).
- Tests and scripts use their own known_hosts (`SSH_KNOWN_HOSTS`), credential
  prefix (`SSH_CREDENTIAL_PREFIX`, deleting what they write) and agent
  (`SSH_AUTH_SOCK` at a `TestAgent` or at no pipe). They never touch the
  user's `~/.ssh` or SSH agent.

**Performance**
- `Session.ReadLoop` drains the `ShellStream`; never rely on its
  `DataReceived` event for data.
- Output goes straight from the session's reader thread into the terminal
  control (`TerminalBridge.Output`), which parses synchronously: that is the
  backpressure. No timer, queue or UI-thread hop on that path.
- A shell's channel window reopens only as the terminal reads, so a slow
  terminal slows the server instead of filling memory.
- No network or blocking I/O on the UI thread: input goes through
  `Session.Write`'s queue.
- `IUTF8` stays on (`Session.OpenShell`).
- A change to the output path, the terminal or the cipher order is measured
  with `Benchmarks.cs` (documentation/BENCHMARKS.md) only when the plan says
  so; otherwise the report says it needs measuring.

## Dependencies

<Which tasks depend on which, e.g. "Task 3 depends on Task 2; Tasks 1 and 4
depend on nothing; Task 5 runs whatever is done.">

## Review Focus

<The five cases a user is most likely to hit that no task's tests pin, one
line each. The report gets a line on each.>

---

## The handoff (the development machine, not in the plan)

A round starts with a tag. The laptop's agent watches origin for `plan/<branch>`
(its watch file is local, not in this repository) and does what the message
below says, as if the user had pasted it. **Pushing the tag starts work on the
laptop:** only for a plan whose design the user agreed and that was checked,
never to try something.

1. The plan is on `origin/master`, directly in `docs/superpowers/plans/`, and its
   "Where things go" names this same branch. Origin has no such branch yet.
2. Push an annotated tag with exactly one `plan:` line, and keep no local copy:

   ```bash
   git fetch -q origin
   git tag -a "plan/<branch>" -m "Plan ready for the laptop: <branch>" -m "plan: <plan path>" origin/master
   git push origin "refs/tags/plan/<branch>" && git tag -d "plan/<branch>"
   ```

3. The laptop deletes the tag on origin when it takes the plan. It waits while a
   Forgejo run is going, and from 00:30 until the nightly has ended. Is the tag
   still there 10 minutes after the laptop is free, its agent is not watching, or
   it found something wrong with the tag and told the user: tell the user.
   Never start a Forgejo run between the tag and the round's end.
4. To take a plan back before it has started:
   `git push origin --delete "plan/<branch>"`. If it fails with `remote ref does
   not exist`, the round has begun. (The form `:refs/tags/…` says `[deleted]`
   either way.)

**The message** the tag stands for. With no agent watching, delete the tag first,
then give the user this to paste:

> Fetch origin, create `<branch>` from `origin/master` and execute `<plan path>` task by task with
> superpowers:executing-plans; report in `<X>-RESULT.md` and push after every
> task. Expected: <one sentence>.

The message always names superpowers:executing-plans. It never repeats the
rules, and never names a commit: master moves between the handoff and the
round, and the box's own master is stale until it fetches (2026-12-17: a
named tip the box did not have cost the light theme round its first minutes).

## After the round (the development machine, not in the plan)

It starts when `done/<branch>` is on origin. Right after the handoff, watch
for it (a background `git ls-remote --tags origin
done/<branch>` every 45 seconds); when it appears, delete it at once
(`git push origin :refs/tags/done/<branch>`), fetch the branch and vet. No
tag and no new commit on the branch for 3 hours: tell the user the round
looks stalled (a crash or a usage limit pushes no tag).

1. Vet fully: every new and changed file read, XAML included, and every
   test read for races, timeouts counted as success, and assertions that
   can't fail. The report is not the vet.
2. The user looks at any new or changed screen.
3. A focus run on the build VM of the round's affected tests only. The full
   Acceptance set runs in the nightly, never before a daytime merge.
4. Propose the merge. Never dispatch a gate.
