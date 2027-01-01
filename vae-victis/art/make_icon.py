r"""Draws the mod's icon: art/vae-victis.svg, then renders art/vae-victis.png and workshop/_VaeVictis.img via headless Edge.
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
MID = "#3a2015"
AMBER = "#d8843f"
GOLD = "#e3b45a"
CREAM = "#eee5d2"
CRIMSON = "#9e2d22"
WINDOW = "#ffcf6b"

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


def line(x1, y1, x2, y2, stroke=GOLD, width=4, **kw):
    extra = "".join(f' {k.replace("_", "-")}="{v}"' for k, v in kw.items())
    add(f'<line x1="{x1:g}" y1="{y1:g}" x2="{x2:g}" y2="{y2:g}" stroke="{stroke}" stroke-width="{width:g}"{extra}/>')


B = 806  # Ground horizon line

# Subtle world-state compass ring behind the central city
add('<g opacity="0.26">')
circle(512, 586, 266, "none", stroke=GOLD, stroke_width=6, stroke_dasharray="18 12")
circle(512, 586, 222, "none", stroke=AMBER, stroke_width=3)
add("</g>")

# Distant canyon mesas along the horizon (low opacity desert silhouette)
path("M0 740 L84 686 L192 690 L262 726 L340 726 L420 676 L512 688 L620 668 L744 714 L856 672 L958 682 L1024 730 L1024 806 L0 806 Z",
     "#2c160f", opacity="0.52")

# --- LEFT: Distant refuge town & retreating travelers ---
# Small refuge town silhouette on the far left horizon
path("M66 806 L66 738 L92 726 L132 726 L146 742 L146 806 Z", "#24130d")
path("M138 806 L138 712 L182 712 L186 738 L200 738 L200 806 Z", "#24130d")
rect(152, 728, 12, 16, WINDOW, 2, opacity="0.7")
rect(94, 748, 14, 14, WINDOW, 2, opacity="0.65")

# Gentle golden refuge arc from the city toward the refuge town
add('<g opacity="0.74" fill="none" stroke="#f0b865" stroke-width="5" stroke-linecap="round" stroke-linejoin="round">')
path("M314 612 Q 232 544 156 646", "none", stroke_dasharray="12 10")
path("M150 628 L154 649 L174 642", "none")
add("</g>")

# Two retreating traveler silhouettes heading left toward the refuge town
# Traveler 1 (with pack and walking staff)
circle(236, 738, 10, INK)
path("M224 750 L248 750 L254 780 L244 806 L236 806 L234 784 L228 806 L218 806 L220 778 Z", INK)
rect(244, 750, 12, 22, MID, 4)  # travel pack
line(214, 734, 222, 806, stroke=INK, width=4, stroke_linecap="round")
# Traveler 2 (smaller, hooded cloak)
circle(272, 744, 9, INK)
path("M260 755 L284 755 L292 786 L280 806 L273 806 L271 786 L266 806 L258 806 Z", INK)

# --- CENTER HERO: Fortified Kenshi City Gate Changing Hands (x = 304..720) ---
# Warm glow behind gate archway
ellipse(512, 668, 134, 118, "url(#glow)")

# Inner town skyline peeking behind the walls (clean centered dome behind the curtain wall)
path("M426 620 Q 456 560 512 558 Q 568 560 598 620 Z", "#23140e")
rect(488, 594, 48, 24, INK, 3)  # central parapet flagstaff plinth

# Main curtain walls & flanking battlements
rect(310, 616, 404, B - 616, INK)
# Wall iron plate seams
rect(318, 668, 388, 4, MID)
rect(318, 728, 388, 4, MID)
# Battlement crenellations across curtain wall
for cx in (314, 344, 374, 622, 652, 682):
    rect(cx, 598, 22, 22, INK, 2)

# Left & Right heavy gatehouse towers
rect(368, 540, 88, B - 540, INK, 4)
rect(568, 540, 88, B - 540, INK, 4)
# Tower upper caps / parapets
rect(358, 526, 108, 20, INK, 4)
rect(558, 526, 108, 20, INK, 4)
rect(364, 531, 96, 3.5, AMBER, 1.5, opacity="0.5")
rect(564, 531, 96, 3.5, AMBER, 1.5, opacity="0.5")
# Tower merlons
for tx in (362, 396, 430, 562, 596, 630):
    rect(tx, 506, 26, 24, INK, 2)
# Tower vertical iron straps & narrow arrow slits
rect(384, 548, 8, B - 548, MID)
rect(432, 548, 8, B - 548, MID)
rect(584, 548, 8, B - 548, MID)
rect(632, 548, 8, B - 548, MID)
rect(406, 580, 10, 32, AMBER, 3, opacity="0.72")
rect(608, 580, 10, 32, AMBER, 3, opacity="0.72")

# Silhouetted sentinel guard on left tower with polearm
circle(412, 482, 10, INK)
path("M396 482 Q 412 468 428 482 Z", INK)  # iconic desert straw/iron hat
path("M400 492 L424 492 L428 526 L396 526 Z", INK)
line(432, 456, 424, 526, stroke=INK, width=4.5, stroke_linecap="round")

# Silhouetted sentinel guard on right tower with katana/sabre
circle(612, 482, 10, INK)
path("M596 482 Q 612 468 628 482 Z", INK)
path("M600 492 L624 492 L628 526 L596 526 Z", INK)
line(584, 462, 600, 508, stroke=INK, width=4.5, stroke_linecap="round")

# Central gatehouse arch cutout (warm backlit desert passage)
path("M456 806 L456 672 A 56 56 0 0 1 568 672 L568 806 Z", "#b8602f")
path("M456 806 L456 672 A 56 56 0 0 1 568 672 L568 806 Z", "url(#glow)", opacity="0.75")
# Open heavy iron gate doors folded inward + raised portcullis teeth
path("M456 676 L482 686 L482 806 L456 806 Z", INK)
path("M568 676 L542 686 L542 806 L568 806 Z", INK)
rect(460, 720, 18, 4, MID)
rect(460, 760, 18, 4, MID)
rect(546, 720, 18, 4, MID)
rect(546, 760, 18, 4, MID)
# Portcullis grate clipped cleanly inside the gate arch
add('<clipPath id="arch-clip"><path d="M456 806 L456 672 A 56 56 0 0 1 568 672 L568 806 Z"/></clipPath>')
add('<g clip-path="url(#arch-clip)">')
rect(456, 650, 112, 6, INK)
for gx in (472, 488, 504, 520, 536, 552):
    rect(gx, 616, 5, 48, INK)
add("</g>")
# Stone arch rim accent
path("M452 674 A 60 60 0 0 1 572 674", "none", stroke=AMBER, stroke_width=4, opacity="0.55")

# --- HERO TAKEOVER BANNERS ---
# Tall victorious conquering banner rising high over the center gatehouse
line(512, 324, 512, 600, stroke=GOLD, width=8, stroke_linecap="round")
circle(512, 320, 11, GOLD)
# Flowing crimson-and-gold war pennant waving right
path("M516 334 Q 584 322 652 350 L628 386 L658 418 Q 586 398 516 420 Z", CRIMSON, stroke=INK, stroke_width=5, stroke_linejoin="round")
# Bold geometric Kenshi faction sigil (diamond + horizontal war bars) on the banner
path("M568 352 L592 376 L568 400 L544 376 Z", GOLD)
circle(568, 376, 8, CRIMSON)
line(530, 376, 540, 376, stroke=GOLD, width=5, stroke_linecap="round")
line(596, 376, 612, 376, stroke=GOLD, width=5, stroke_linecap="round")
# Banner crossbar & rigging
line(512, 336, 524, 336, stroke=GOLD, width=5)

# Fallen broken old banner lying in the dust across the lower gate foreground
line(412, 804, 566, 774, stroke=AMBER, width=7, stroke_linecap="round")
path("M450 796 Q 496 764 548 776 L532 802 Q 486 798 446 806 Z", "#6e2c1a", stroke=INK, stroke_width=3.5, stroke_linejoin="round")

# --- RIGHT: Preserved Player-Owned House (Storm House with warm glowing hearth) ---
ellipse(846, 684, 112, 84, "url(#glow)", opacity="0.6")
# Sloped-wall Kenshi Storm House silhouette
path("M754 806 L770 656 L922 656 L938 806 Z", INK)
# Heavy flat roof rim & rooftop parapet
rect(758, 640, 176, 22, INK, 5)
rect(766, 646, 160, 4, GOLD, 2, opacity="0.62")
# Rooftop small wind-vane / antenna & crate
rect(780, 616, 40, 24, INK, 3)
line(894, 594, 894, 640, stroke=INK, width=5)
path("M894 598 L918 606 L894 614 Z", GOLD)
# Warm lit doorway & upper windows (safe preserved player home!)
rect(828, 728, 36, 78, WINDOW, 4, opacity="0.88")
rect(832, 732, 28, 74, AMBER, 3, opacity="0.45")
rect(786, 684, 24, 24, WINDOW, 3, opacity="0.9")
rect(882, 684, 24, 24, WINDOW, 3, opacity="0.9")
# Subtle gold protective shield badge floating above the player house
path("M846 534 L880 546 L876 582 Q 872 606 846 618 Q 820 606 816 582 L812 546 Z",
     "#2a160f", stroke=GOLD, stroke_width=4, stroke_linejoin="round")
# Small house emblem inside shield (with clear doorway cutout)
path("M827 577 L846 558 L865 577 L859 577 L859 595 L833 595 L833 577 Z", CREAM)
rect(842, 581, 8, 14, "#2a160f", 1)

# Ground band
rect(0, B, 1024, 1024 - B, DARK)
rect(0, B, 1024, 4, RIM)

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
  <stop offset="0" stop-color="#ffd98a" stop-opacity=".72"/>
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
<text x="512" y="122" font-size="118" letter-spacing="8" fill="{CREAM}">VAE VICTIS</text>
<text x="512" y="196" font-size="56" letter-spacing="5" fill="{CREAM}">WORLD STATE OVERHAUL</text>
<text x="512" y="252" font-size="38" fill="{GOLD}">[ MeitouClient ]</text>
<text x="512" y="906" font-size="44" fill="{CREAM}">Towns change hands, people endure</text>
<text x="512" y="966" font-size="30" fill="{GOLD}">refugees, captives, aftermath and kept houses</text>
</g></svg>
'''

os.makedirs(ROOT + "/art", exist_ok=True)
os.makedirs(ROOT + "/workshop", exist_ok=True)
svg_path = ROOT + "/art/vae-victis.svg"
png_path = ROOT + "/art/vae-victis.png"
img_path = ROOT + "/workshop/_VaeVictis.img"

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
