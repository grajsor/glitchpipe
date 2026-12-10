"""Busy time on the UI thread of a Speedscope (evented) trace: inclusive and self time per frame,
leaving out the time the thread sat in GetMessage (idle)."""
import json, sys
from collections import defaultdict

path, top = sys.argv[1], int(sys.argv[2]) if len(sys.argv) > 2 else 40
data = json.load(open(path, encoding="utf-8"))
frames = [f["name"] for f in data["shared"]["frames"]]
IDLE = ("IntGetMessageW", "IntMsgWaitForMultipleObjectsEx")

def ui_profile():
    for p in data["profiles"]:
        if any("App.Main" in frames[e["frame"]] for e in p.get("events", [])[:2000]):
            return p
    raise SystemExit("no UI thread")

p = ui_profile()
inclusive = defaultdict(float)
selftime = defaultdict(float)
stack = []  # (frame, opened_at)
last = None
busy = 0.0
span = p["endValue"] - p["startValue"]
for e in p["events"]:
    at = e["at"]
    if stack and last is not None:
        names = [frames[f] for f, _ in stack]
        idle = any(any(i in n for i in IDLE) for n in names)
        if not idle:
            dt = at - last
            busy += dt
            selftime[names[-1]] += dt
            for n in set(names):
                inclusive[n] += dt
    last = at
    if e["type"] == "O":
        stack.append((e["frame"], at))
    else:
        # close the matching frame (pop to it)
        for i in range(len(stack) - 1, -1, -1):
            if stack[i][0] == e["frame"]:
                del stack[i:]
                break

unit = p.get("unit", "milliseconds")
print(f"{p['name']}: span {span:.0f} {unit}, busy (not in GetMessage) {busy:.0f} {unit}")
def short(n):
    return n if len(n) <= 150 else n[:147] + "..."
print("--- inclusive (busy)")
for n, t in sorted(inclusive.items(), key=lambda kv: -kv[1])[:top]:
    print(f"{t:9.0f}  {100*t/busy:5.1f}%  {short(n)}")
print("--- self (busy)")
for n, t in sorted(selftime.items(), key=lambda kv: -kv[1])[:25]:
    print(f"{t:9.0f}  {100*t/busy:5.1f}%  {short(n)}")
