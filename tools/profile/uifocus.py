"""UI-thread busy time around one frame of a Speedscope trace: its total, its callers and its callees.
usage: uifocus.py trace.json "substring of the frame" [more substrings ...]"""
import json, sys
from collections import defaultdict

path, targets = sys.argv[1], sys.argv[2:]
data = json.load(open(path, encoding="utf-8"))
frames = [f["name"] for f in data["shared"]["frames"]]
IDLE = ("IntGetMessageW", "IntMsgWaitForMultipleObjectsEx")
p = next(p for p in data["profiles"] if any("App.Main" in frames[e["frame"]] for e in p.get("events", [])[:2000]))

for target in targets:
    total = 0.0
    callers = defaultdict(float)
    callees = defaultdict(float)
    stack, last = [], None
    for e in p["events"]:
        at = e["at"]
        if stack and last is not None:
            names = [frames[f] for f in stack]
            if not any(any(i in n for i in IDLE) for n in names):
                idx = next((i for i, n in enumerate(names) if target in n), None)
                if idx is not None:
                    dt = at - last
                    total += dt
                    callers[names[idx - 1] if idx > 0 else "-"] += dt
                    callees[names[idx + 1] if idx + 1 < len(names) else "(self)"] += dt
        last = at
        if e["type"] == "O":
            stack.append(e["frame"])
        else:
            for i in range(len(stack) - 1, -1, -1):
                if stack[i] == e["frame"]:
                    del stack[i:]
                    break
    short = lambda n: n if len(n) <= 140 else n[:137] + "..."
    print(f"===== {target}: {total:.0f} ms busy")
    print("  called from:")
    for n, t in sorted(callers.items(), key=lambda kv: -kv[1])[:6]:
        print(f"    {t:8.0f}  {short(n)}")
    print("  spends in:")
    for n, t in sorted(callees.items(), key=lambda kv: -kv[1])[:14]:
        print(f"    {t:8.0f}  {short(n)}")
