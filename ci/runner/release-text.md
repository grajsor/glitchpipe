# Writing a release's text

For whoever writes it, and for the agents that do (TOOLING.md, "To publish a
release"). The page is read by people who use the app and never saw its code.

## Each line

1. What can I do now, or what no longer goes wrong? Not how it works inside.
2. Where? In the exact words on the screen: Settings → Files, a tab's menu.
3. What was it like before? Only if it helps.

- Nobody would be glad of it: drop the line, or join it with others.
- Explain a technical word or do without it. Short sentences, three at most.
- 20 to 30 lines in all. The two opening sentences name the best new things,
  never one that was not tried for real.
- "Please read first" holds what many people meet or what needs a hand. A rare
  fault goes further down, however bad, without telling how to attack it.

## What readers asked

| Line | What was wrong | Better |
|---|---|---|
| A line like `rm old.log> new.log` is refused. | Refused where? In a shell, on the server, in the app? | On the file tab's command line, … |
| A server that stops answering is noticed after three keepalives, 90 seconds as the app is set at first. | Where is that set? What is a keepalive? | A dead connection is noticed after 90 seconds. Settings → Connections changes that. |
| A session can name the command that serves its files, such as `sudo /usr/lib/openssh/sftp-server`. | Why would anybody want to know? | Edit system files: the file tab can work as root on servers where you log in as an ordinary user, for example to change files in `/etc`. |
| 0.53 ms from a keystroke to its parsed echo. | A number without a meaning. | No delay you can feel when typing. |
| Pasted text is filtered, so it can't smuggle in an escape sequence. | Inner workings. | Safer pasting: hidden control characters in text you copied, from a web page for example, are removed. |
| A forward with `localhost` in front of the port now listens on both `127.0.0.1` and `::1`. | Inner workings. | If you typed `localhost` in a forward, some programs could not connect to it. Now they can. |

Add a row when a reader stumbles over a published line.

## The steps, with agents

1. **Collect** (several, one per group of merges): what a user notices, from the
   code and the documents: where, now, before, how much it matters, the merge.
2. **Write** (Sonnet): reads this file, README.md, the last two release pages,
   the collected changes, and SCREENS.md for the screens it mentions. Ends each
   line with its merges in square brackets, and lists what it left out.
3. **Truth** (a stronger model): tries to prove each line wrong against the code
   of the release and of the last one. Never leave this out: the first trial's
   draft had six wrong or misleading lines. Facts only, not style.
4. **Reader** (a fresh Sonnet that reads only README.md and the text): asks of
   every line: where? what is that? why should I care?
5. **Finish** (Sonnet): takes over every truth finding, and the reader's where
   the line stays true. A line that changed its meaning is checked once more.
6. The user gets the text and the list of what was left out, before the push.
