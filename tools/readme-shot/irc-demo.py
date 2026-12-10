#!/usr/bin/env python3
"""A made-up IRC client screen for the README's hero picture (tools/readme-shot).

Draws a static screen in the look of a terminal IRC client: a buffer list, a
chat, a nick list, two status bars and an input line, sized to the terminal,
then waits. Every network, channel, nick and line is invented.
usage: irc-demo.py 1|2   (two different windows for two tmux panes)
"""
import os
import signal
import sys

ESC = "\x1b["
RESET = ESC + "0m"


# The terminal's own 16 colours, as weechat's defaults use them, so the screen
# takes the terminal's colour scheme: 0-7 normal, 8-15 bright.
def fg(n):
    return f"{ESC}{30 + n if n < 8 else 82 + n}m"


def bg(n):
    return f"{ESC}{40 + n if n < 8 else 92 + n}m"


SEP = fg(4) + "│" + RESET

# (number, name, colour): servers white, green or magenta (a highlight), a
# channel with new messages yellow, the rest white.
BUFFERS = [
    ("1.", "weechat", 7), ("2.", "libera", 13), ("3.", "  #rust", 7), ("4.", "  #linux", 3),
    ("5.", "  #homelab", 7), ("6.", "  #retro", 7), ("7.", "  #demoscene", 3), ("8.", "  #nixos", 7),
    ("9.", "oftc", 2), ("10.", "  #debian", 7), ("11.", "  #kernel-dev", 3), ("12.", "  #c64", 7),
    ("13.", "hackint", 7), ("14.", "  #ham-radio", 7), ("15.", "  #3dprint", 3), ("16.", "  #coffee", 7),
    ("17.", "  #vim", 7), ("18.", "  #synth", 3), ("19.", "  #ctf", 7), ("20.", "  #selfhosted", 7),
    ("21.", "  #weather", 7),
]

# Nick colours: weechat's light blue, green and cyan.
NICK_COLOURS = [12, 2, 6, 14, 10, 12, 2]
WINDOWS = {
    "1": {
        "current": 4,
        "active": True,
        "network": "libera",
        "channel": "#homelab",
        "modes": "+nt",
        "count": 214,
        "topic": "home servers, racks and the wiring nobody admits to | rules: be kind, no pastes over 5 lines, use a pastebin",
        "me": "pipewalker",
        "lines": [
            ("23:38:12", "rackmount", "", "finally labelled every cable in the cupboard", ""),
            ("23:38:40", "uplink", "", "rackmount: pics or it didn't happen", "hl"),
            ("23:39:05", "rackmount", "", "pics are in the wiki, page \"cable shame\"", ""),
            ("23:39:51", "solderbot", "", "my switch fan died, ordered a new one", ""),
            ("23:40:33", "zfsfan", "", "scrub done, 0 errors, 41 TB", ""),
            ("23:41:07", "--", "", "kernelkat (~kat@203.0.113.18) has joined #homelab", "join"),
            ("23:41:22", "@tinkerbelle", "", "anyone running the new low-power boards as a router yet?", ""),
            ("23:41:40", "byteblaster", "", "two of them, one as router, one as dns + backups", ""),
            ("23:41:58", "byteblaster", "", "idles at 4 W, which beats the old tower by a mile", ""),
            ("23:42:13", "@tinkerbelle", "", "nice. what do you back up to?", ""),
            ("23:42:31", "byteblaster", "", "a 2 TB ssd, then off-site once a week over ssh", ""),
            ("23:42:31", "", "", "[ https://example.org/homelab/backup-notes ]", "url"),
            ("23:43:02", "nullpointer", "", "rsync or something fancier?", ""),
            ("23:43:20", "byteblaster", "", "nullpointer: restic, snapshots are cheap", "hl"),
            ("23:44:05", "+mossyrock", "", "restic + a second copy you never touch is the way", ""),
            ("23:44:41", "quietstorm", "", "my rack is at 31 °C, that's fine right", ""),
            ("23:44:58", "@tinkerbelle", "", "quietstorm: for the gear yes, for you in summer no :)", "hl"),
            ("23:45:16", "kernelkat", "", "just moved everything to one compose file, 14 services", ""),
            ("23:45:33", "nullpointer", "", "and one typo away from 14 outages", ""),
            ("23:45:47", "kernelkat", "", "that's what the staging box is for", ""),
            ("23:46:10", "+mossyrock", "", "staging box = the laptop under the desk", ""),
            ("23:46:29", "pixelpusher", "", "has anyone got the 10 GbE cards working without the fan screaming", ""),
            ("23:46:52", "byteblaster", "", "swap the fan for a 40 mm quiet one, two screws", ""),
            ("23:47:20", "pixelpusher", "", "ordered, thanks", ""),
            ("23:48:03", "--", "", "segfaulty is now known as segfault", "nick"),
            ("23:48:31", "segfault", "", "the power cut last night was a good test of the ups", ""),
            ("23:48:49", "@tinkerbelle", "", "did it pass?", ""),
            ("23:49:07", "segfault", "", "everything stayed up, except the coffee machine", ""),
        ],
        "nicks": ["@tinkerbelle", "@routerqueen", "+mossyrock", "+lowwatt", " byteblaster", " kernelkat",
                  " nullpointer", " pixelpusher", " quietstorm", " segfault", " rackmount", " solderbot",
                  " uplink", " vlan42", " zfsfan", " ziggy"],
        "hot": [("4:#linux", None), ("7:#demoscene", None), ("11", ("31", "8")), ("15", ("12", "4")), ("18", ("6", "2"))],
    },
    "2": {
        "current": 11,
        "active": False,
        "network": "oftc",
        "channel": "#c64",
        "modes": "+nt",
        "count": 98,
        "topic": "Commodore 64: demos, hardware, emulators and SID tunes | party season is on",
        "me": "pipewalker",
        "lines": [
            ("22:51:02", "tapeloader", "", "the datasette still loads after 40 years", ""),
            ("22:51:40", "spriteman", "", "mine needs the head aligned every other week", ""),
            ("22:52:18", "tapeloader", "", "spriteman: a tiny screwdriver and patience", "hl"),
            ("22:53:47", "zeropage", "", "who has the fastest loader these days?", ""),
            ("22:54:30", "bitplane", "", "depends if you count the ones that crash :)", ""),
            ("22:56:09", "+rasterbar", "", "new raster split in my intro, finally no flicker", ""),
            ("22:57:31", "spriteman", "", "rasterbar: link?", "hl"),
            ("22:58:14", "sidwizard", "", "new tune is up, 3 voices and one of them is drums", ""),
            ("22:58:14", "", "", "[ https://example.org/sid/night-drive.sid ]", "url"),
            ("22:59:02", "+rasterbar", "", "that bass line is lovely", ""),
            ("23:00:37", "bitplane", "", "does it run on the 6581 or only the 8580?", ""),
            ("23:00:55", "sidwizard", "", "bitplane: both, the filter just sounds darker on the old one", "hl"),
            ("23:02:10", "--", "", "loadstar (~ls@198.51.100.7) has joined #c64", "join"),
            ("23:02:44", "loadstar", "", "finally fixed the power supply, the board lives", ""),
            ("23:03:01", "+rasterbar", "", "recapped or replaced?", ""),
            ("23:03:20", "loadstar", "", "replaced, the old brick was running hot", ""),
            ("23:04:12", "bitplane", "", "good call, those take the chips with them", ""),
            ("23:05:30", "zeropage", "", "anyone at the party this weekend?", ""),
            ("23:05:48", "sidwizard", "", "entering the music compo, wish me luck", ""),
        ],
        "nicks": ["@ChanBot", "+rasterbar", "+sidwizard", " bitplane", " loadstar", " pipewalker",
                  " spriteman", " tapeloader", " zeropage"],
        "hot": [("4:#linux", None), ("7:#demoscene", None), ("11", ("31", "8")), ("15", ("12", "4"))],
    },
}


def colour_of(nick):
    bare = nick.lstrip("@+ ")
    return NICK_COLOURS[sum(map(ord, bare)) % len(NICK_COLOURS)]


def cut(text, width):
    return text if len(text) <= width else text[: max(0, width - 1)] + "»"


def main():
    window = WINDOWS.get(sys.argv[1] if len(sys.argv) > 1 else "1", WINDOWS["1"])
    size = os.get_terminal_size()
    width, height = size.columns, size.lines
    left = 18
    right = 15
    middle = max(20, width - left - right - 2)
    rows = max(3, height - 3)
    nick_width = 12
    text_width = max(10, middle - 9 - nick_width - 3)

    import datetime
    now = datetime.datetime.now()
    last = datetime.datetime.strptime(window["lines"][-1][0], "%H:%M:%S")
    shift = (now - datetime.timedelta(minutes=1)).replace(microsecond=0) - now.replace(
        hour=last.hour, minute=last.minute, second=last.second, microsecond=0)
    lines = []
    for time, *rest in window["lines"]:
        at = datetime.datetime.strptime(time, "%H:%M:%S")
        moved = now.replace(hour=at.hour, minute=at.minute, second=at.second, microsecond=0) + shift
        lines.append((moved.strftime("%H:%M:%S"), *rest))
    window = dict(window, lines=lines, clock=now.strftime("%H:%M"))

    # Bars: blue in the active window, grey in the other, as weechat draws them.
    bar_bg, bar_fg = (4, 15) if window["active"] else (8, 7)

    def bar(parts):
        """A full-width bar from (colour, text) parts, the bar's background kept."""
        text, used = [], 0
        for colour, piece in parts:
            piece = piece[: max(0, width - used)]
            text.append(bg(bar_bg) + fg(colour if window["active"] else bar_fg) + piece)
            used += len(piece)
        return "".join(text) + bg(bar_bg) + " " * (width - used) + RESET

    out = [ESC + "?25l", ESC + "2J", ESC + "H"]

    # The title bar: the channel's topic.
    out.append(bar([(bar_fg, " " + window["topic"])]) + "\r\n")

    chat = []
    for time, nick, _, text, kind in window["lines"]:
        if kind == "join":
            who = fg(10) + "-->".rjust(nick_width)
            body = cut(text, text_width)
        elif kind == "nick":
            who = fg(5) + "--".rjust(nick_width)
            body = cut(text, text_width)
        elif kind == "url":
            who = " " * nick_width
            body = fg(9) + cut(text, text_width) + RESET
        else:
            mark = nick[0] if nick[0] in "@+" else ""
            name = nick.lstrip("@+")[: nick_width - len(mark)]
            pad = " " * (nick_width - len(mark) - len(name))
            who = pad + (fg(10 if mark == "@" else 11) + mark + RESET if mark else "") + fg(colour_of(name)) + name
            body = cut(text, text_width)
            if kind == "hl":
                head, _, rest = text.partition(":")
                body = fg(colour_of(head)) + head + RESET + ":" + cut(rest, text_width - len(head) - 1)
        chat.append(f"{time} {who}{RESET} {fg(2)}│{RESET} {body}")
    chat = chat[-rows:]
    chat = [""] * (rows - len(chat)) + chat

    for row in range(rows):
        # The buffer list.
        if row < len(BUFFERS):
            number, name, colour = BUFFERS[row]
            if row == window["current"]:
                cell = bg(4) + fg(15) + (number + name).ljust(left)[:left] + RESET
            else:
                cell = fg(2) + number + RESET + fg(colour) + name.ljust(left - len(number))[: left - len(number)] + RESET
        else:
            cell = " " * left
        # The nick list.
        if row < len(window["nicks"]):
            nick = window["nicks"][row]
            mark = nick[0]
            name = nick[1:]
            nick_cell = fg(10 if mark == "@" else 11) + mark + RESET + name.ljust(right - 1)[: right - 1]
        else:
            nick_cell = " " * right
        line = chat[row]
        visible = len(strip(line))
        out.append(cell + SEP + line + " " * max(0, middle - visible) + SEP + nick_cell + "\r\n")

    # The status bar: brackets in cyan, the hotlist's counts in yellow.
    parts = [(6, " ["), (bar_fg, window["clock"]), (6, "] ["), (bar_fg, "21"), (6, "] ["),
             (bar_fg, "irc/" + window["network"]), (6, "] "),
             (bar_fg, f"{window['current'] + 1}:{window['channel']}"), (6, "("), (bar_fg, window["modes"]),
             (6, "){"), (bar_fg, str(window["count"])), (6, "} ["), (bar_fg, "H: ")]
    for i, (number, counts) in enumerate(window["hot"]):
        if ":" in number:
            head, name = number.split(":", 1)
            parts += [(13, head + ":"), (bar_fg, name)]
        else:
            parts += [(bar_fg, number)]
        if counts:
            first, second = counts
            parts += [(6, "("), (11, first), (6, ","), (11, second), (6, ")")]
        if i < len(window["hot"]) - 1:
            parts += [(bar_fg, ", ")]
    parts += [(6, "]")]
    out.append(bar(parts) + "\r\n")
    # The input line.
    out.append(fg(6) + "[" + fg(14) + window["me"] + fg(6) + "(" + RESET + "i" + fg(6) + ")]" + RESET + " " + ESC + "?25h")
    sys.stdout.write("".join(out))
    sys.stdout.flush()
    signal.signal(signal.SIGINT, lambda *_: sys.exit(0))
    while True:
        signal.pause()


def strip(text):
    result = []
    i = 0
    while i < len(text):
        if text[i] == "\x1b":
            end = text.find("m", i)
            i = end + 1 if end >= 0 else len(text)
            continue
        result.append(text[i])
        i += 1
    return "".join(result)


if __name__ == "__main__":
    main()
