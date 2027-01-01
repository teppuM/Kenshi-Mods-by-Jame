r"""Draws the mod's icon: art/unified-food-storage.svg, then renders art/unified-food-storage.png and workshop/_UnifiedFoodStorage.img via headless Edge.
Run: python art/make_icon.py
"""
import os
import subprocess
import tempfile
from PIL import Image

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__))).replace("\\", "/")
INK = "#1a110d"
DARK = "#120b09"
RIM = "#4d2a19"
HOOP = "#3a2015"
AMBER = "#d8843f"
GOLD = "#e3b45a"
CREAM = "#eee5d2"

parts = []


def add(s):
    parts.append(s)


def rect(x, y, w, h, f=INK, r=0, **kw):
    extra = "".join(f' {k.replace("_", "-")}="{v}"' for k, v in kw.items())
    add(f'<rect x="{x:g}" y="{y:g}" width="{w:g}" height="{h:g}" rx="{r:g}" fill="{f}"{extra}/>')


def path(d, f=INK, **kw):
    extra = "".join(f' {k.replace("_", "-")}="{v}"' for k, v in kw.items())
    add(f'<path d="{d}" fill="{f}"{extra}/>')


def circle(cx, cy, r, f=INK, **kw):
    extra = "".join(f' {k.replace("_", "-")}="{v}"' for k, v in kw.items())
    add(f'<circle cx="{cx:g}" cy="{cy:g}" r="{r:g}" fill="{f}"{extra}/>')


def ellipse(cx, cy, rx, ry, f=INK, **kw):
    extra = "".join(f' {k.replace("_", "-")}="{v}"' for k, v in kw.items())
    add(f'<ellipse cx="{cx:g}" cy="{cy:g}" rx="{rx:g}" ry="{ry:g}" fill="{f}"{extra}/>')


# Subtle warm unifying halo ring behind the main Food Store
add('<g opacity="0.28">')
circle(512, 600, 260, "none", stroke=GOLD, stroke_width=6, stroke_dasharray="18 12")
circle(512, 600, 212, "none", stroke=AMBER, stroke_width=3)
add("</g>")

# Three food icons above, with clean converging flow arcs into the central Food Store
add('<g opacity="0.78" fill="none" stroke="#f0b865" stroke-width="5" stroke-linecap="round" stroke-linejoin="round">')
# Left arc -> center barrel
path("M295 426 Q 368 434 428 492", "none")
path("M411 490 L430 494 L426 475", "none")
# Center arrow straight down -> center barrel
path("M512 424 L512 486", "none")
path("M500 474 L512 488 L524 474", "none")
# Right arc -> center barrel
path("M729 426 Q 656 434 596 492", "none")
path("M613 490 L594 494 L598 475", "none")
add("</g>")

# Floating food silhouettes inside warm medallions (representing meals from different mods)
for cx, cy in ((250, 412), (512, 372), (774, 412)):
    circle(cx, cy, 48, "#2a160f", stroke=GOLD, stroke_width=3.5, opacity="0.94")

# Left medallion (250, 412): Steaming rice bowl with chopsticks
path("M218 416 h64 c-3 20 -14 29 -24 29 h-16 c-10 0 -21 -9 -24 -29 Z", CREAM)
path("M224 414 Q250 392 276 414 Z", GOLD)
path("M238 402 L274 378", "none", stroke=CREAM, stroke_width=3.5, stroke_linecap="round")
path("M248 405 L280 388", "none", stroke=CREAM, stroke_width=3.5, stroke_linecap="round")

# Center medallion (512, 372): Wrapped Kenshi ration pack with tied straps
rect(482, 350, 60, 44, CREAM, 7)
rect(507, 349, 10, 46, GOLD, 1)
rect(481, 367, 62, 10, GOLD, 1)
rect(504, 364, 16, 16, "#2a160f", 3)
circle(512, 372, 4, GOLD)

# Right medallion (774, 412): Hearty dried meat / drumstick shank
ellipse(764, 408, 22, 16, CREAM, transform="rotate(-24 764 408)")
path("M778 416 L798 426", "none", stroke=GOLD, stroke_width=7, stroke_linecap="round")
circle(800, 422, 5.5, GOLD)
circle(796, 431, 5.5, GOLD)

# Ground band
B = 806
rect(0, B, 1024, 1024 - B, DARK)
rect(0, B, 1024, 4, RIM)

# --- LEFT: Modded wooden food pantry crate (x = 104..332) ---
rect(112, 610, 212, B - 610, INK, 6)
# Lid overhang
rect(102, 594, 232, 22, INK, 5)
# Subtle wood slats & iron corner straps
for sy in (654, 704, 754):
    rect(120, sy, 196, 4, HOOP)
rect(112, 616, 18, B - 616, HOOP)
rect(306, 616, 18, B - 616, HOOP)
# Stacked jar, nested bowls, and ration box on top of crate
path("M142 594 c-6 -14 -4 -28 4 -34 v-8 h22 v8 c8 6 10 20 4 34 Z", INK)
rect(144, 548, 26, 7, HOOP, 2)
path("M188 570 h60 c-3 17 -13 24 -20 24 h-20 c-7 0 -17 -7 -20 -24 Z", INK)
path("M192 556 h52 c-2 14 -11 20 -17 20 h-18 c-6 0 -15 -6 -17 -20 Z", INK)
rect(258, 562, 52, 32, INK, 5)
rect(270, 560, 6, 36, HOOP)
rect(294, 560, 6, 36, HOOP)

# --- CENTER HERO: Stock Kenshi Food Store Barrel (x = 376..648) ---
# Warm glow behind open rim
ellipse(512, 548, 128, 34, "url(#glow)")
# Stacked provisions peeking above the open Food Store rim (kept cleanly below arrows)
path("M416 550 c0 -22 16 -32 40 -32 c24 0 40 10 40 32 Z", INK)  # bowl mound / meal
rect(492, 514, 62, 38, INK, 6)  # ration pack
rect(508, 514, 7, 38, HOOP)
rect(530, 514, 7, 38, HOOP)
path("M560 550 c-8 -16 -3 -32 10 -38 v-8 h22 v8 c13 6 18 22 10 38 Z", INK)  # stew jug
# Main barrel body (slight sturdy bulge)
path("M392 552 h240 c12 80 12 174 0 254 h-240 c-12 -80 -12 -174 0 -254 Z", INK)
# Heavy top lip rim
rect(378, 544, 268, 22, INK, 7)
rect(384, 550, 256, 4, AMBER, 2, opacity="0.55")
# Metal reinforcement hoops with rivets
for hy in (614, 682, 750):
    rect(381, hy, 262, 16, HOOP, 4)
    rect(385, hy + 2, 254, 3, AMBER, 1.5, opacity="0.38")
    for rx in (406, 458, 512, 566, 618):
        circle(rx, hy + 8, 3.5, GOLD, opacity="0.55")
# Vertical seam highlight lines
rect(448, 566, 3, 238, HOOP, 1, opacity="0.55")
rect(573, 566, 3, 238, HOOP, 1, opacity="0.55")

# --- RIGHT: Animal Feeder Trough (x = 682..924) ---
# Mound of feed inside trough
path("M714 676 Q758 634 804 654 Q852 630 896 676 Z", INK)
path("M734 672 Q768 648 804 662 Q842 644 878 672 Z", HOOP, opacity="0.7")
# Angled trough body
path("M686 674 h236 l-22 82 h-192 Z", INK)
rect(680, 668, 248, 16, INK, 4)
rect(688, 673, 232, 3, AMBER, 1.5, opacity="0.45")
# Trough plank seam and iron brackets
rect(700, 712, 208, 4, HOOP)
rect(726, 684, 10, 72, HOOP)
rect(872, 684, 10, 72, HOOP)
# Splayed sturdy legs down to ground B=806
path("M720 752 h22 l-12 54 h-22 Z", INK)
path("M866 752 h22 l12 54 h-22 Z", INK)
rect(724, 774, 160, 12, INK, 3)

svg = f'''<svg xmlns="http://www.w3.org/2000/svg" width="1024" height="1024" viewBox="0 0 1024 1024"><defs>
<linearGradient id="sky" x1="0" y1="0" x2="0" y2="1">
  <stop offset="0" stop-color="#1c120f"/>
  <stop offset=".42" stop-color="#4a2618"/>
  <stop offset=".79" stop-color="#b8602f"/>
</linearGradient>
<radialGradient id="sun" cx=".5" cy=".63" r=".45">
  <stop offset="0" stop-color="#f0a860" stop-opacity=".75"/>
  <stop offset="1" stop-color="#f0a860" stop-opacity="0"/>
</radialGradient>
<radialGradient id="glow">
  <stop offset="0" stop-color="#ffd98a" stop-opacity=".65"/>
  <stop offset="1" stop-color="#ffb84a" stop-opacity="0"/>
</radialGradient>
<filter id="lift" x="-20%" y="-20%" width="140%" height="150%">
  <feDropShadow dx="0" dy="7" stdDeviation="5" flood-color="#000" flood-opacity=".7"/>
</filter>
</defs>
<rect width="1024" height="1024" fill="url(#sky)"/>
<rect width="1024" height="1024" fill="url(#sun)"/>
{chr(10).join(parts)}
<g font-family="Georgia, 'Times New Roman', serif" font-weight="bold" text-anchor="middle" filter="url(#lift)" stroke="#170d09" stroke-width="10" paint-order="stroke" stroke-linejoin="round">
<text x="512" y="114" font-size="96" letter-spacing="6" fill="{CREAM}">UNIFIED</text>
<text x="512" y="218" font-size="100" letter-spacing="3" fill="{CREAM}">FOOD STORAGE</text>
<text x="512" y="274" font-size="38" fill="{GOLD}">[ MeitouClient ]</text>
<text x="512" y="908" font-size="44" fill="{CREAM}">One store for every food mod</text>
<text x="512" y="968" font-size="30" fill="{GOLD}">food stores and animal feeders unified automatically</text>
</g></svg>
'''

os.makedirs(ROOT + "/art", exist_ok=True)
os.makedirs(ROOT + "/workshop", exist_ok=True)
svg_path = ROOT + "/art/unified-food-storage.svg"
png_path = ROOT + "/art/unified-food-storage.png"
img_path = ROOT + "/workshop/_UnifiedFoodStorage.img"

with open(svg_path, "w", encoding="utf-8", newline="\n") as f:
    f.write(svg)

with tempfile.TemporaryDirectory() as tmp:
    res = subprocess.run(
        [
            "C:/Program Files (x86)/Microsoft/Edge/Application/msedge.exe",
            "--headless=new",
            "--disable-gpu",
            "--hide-scrollbars",
            "--no-first-run",
            "--user-data-dir=" + tmp,
            "--window-size=1024,1024",
            "--screenshot=" + png_path,
            "file:///" + svg_path,
        ],
        capture_output=True,
        text=True,
        timeout=60,
    )
    if res.returncode != 0:
        raise RuntimeError(f"Edge render failed ({res.returncode}): {res.stderr}")

im = Image.open(png_path).convert("RGB")
im.save(img_path, "JPEG", quality=92, subsampling=0)
print(f"Wrote {svg_path} ({os.path.getsize(svg_path)} bytes)")
print(f"Wrote {png_path} ({im.size}, {os.path.getsize(png_path)} bytes)")
print(f"Wrote {img_path} ({os.path.getsize(img_path)} bytes)")
