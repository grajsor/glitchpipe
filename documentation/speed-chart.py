# Draws documentation/images/speed.svg, the README's throughput chart.
# python documentation/speed-chart.py '[["GlitchPipe",53.5,78.7],["Windows Terminal",52.5,76.1],...]' documentation/images/speed.svg
# Each row is (name, plain MB/s, colour MB/s); the first is drawn in blue.
import sys, json
# rows: (name, plain MB/s, colour MB/s); GlitchPipe first and highlighted
rows = json.loads(sys.argv[1])
out = sys.argv[2]
W, H = 800, 236
panel_w = 380; gap = 40; label_w = 150; bar_max = panel_w - label_w - 62
top = 46; row_h = 34; bar_h = 14
ink = '#6E7781'; strong = '#2F6FF0'; other = '#9AA4B2'; head = '#6E7781'
font = "font-family=\"Cascadia Mono, Consolas, 'Courier New', monospace\""
def panel(x0, title, idx):
    vmax = max(r[idx] for r in rows)
    s = [f'<text x="{x0}" y="22" {font} font-size="14" font-weight="bold" fill="{head}">{title}</text>']
    for i, r in enumerate(rows):
        y = top + i*row_h
        v = r[idx]; w = max(4, bar_max * v / vmax)
        me = i == 0
        col = strong if me else other
        weight = ' font-weight="bold"' if me else ''
        s.append(f'<text x="{x0+label_w-10}" y="{y+bar_h-2}" {font} font-size="13" text-anchor="end" fill="{ink}"{weight}>{r[0]}</text>')
        bx = x0 + label_w
        # bar anchored at the baseline, 4px rounded data end
        s.append(f'<path d="M{bx},{y} H{bx+w-4} Q{bx+w},{y} {bx+w},{y+4} V{y+bar_h-4} Q{bx+w},{y+bar_h} {bx+w-4},{y+bar_h} H{bx} Z" fill="{col}"><title>{r[0]}: {v:g} MB/s</title></path>')
        s.append(f'<text x="{bx+w+8}" y="{y+bar_h-2}" {font} font-size="13" fill="{ink}"{weight}>{v:g}</text>')
    s.append(f'<line x1="{x0+label_w}" y1="{top-6}" x2="{x0+label_w}" y2="{top+len(rows)*row_h-12}" stroke="{other}" stroke-width="1"/>')
    return '\n  '.join(s)
svg = f'''<svg xmlns="http://www.w3.org/2000/svg" width="{W}" height="{H}" viewBox="0 0 {W} {H}" role="img" aria-label="Throughput in MB/s, higher is better">
  {panel(0, 'plain text, 96 MB · MB/s', 1)}
  {panel(panel_w+gap, 'colour output, 21 MB · MB/s', 2)}
  <text x="0" y="{H-6}" {font} font-size="11" fill="{ink}">higher is better · timed on the server (time cat), median of three or four</text>
</svg>
'''
open(out, 'w', encoding='utf-8', newline='\n').write(svg)
