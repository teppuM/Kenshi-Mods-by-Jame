# The Shellfish Trap: an original shoreline trap on the game's own furniture sheet (props_atlas_regular, material furniture_atlas_modular).
# Shore/worker end is Blender -Y (game +Z), where a braced timber haul frame and sorting crate sit at working height; a rope runs out to
# Blender +Y (game -Z), where a slatted wooden shellfish cage weighted with stones sits in the shallows with a wooden marker float.
# Every shore stake extends to z = -25 so nothing floats on sloped banks.
# Run: D:\Steam\steamapps\common\Blender\blender.exe -b --factory-startup --python build_shellfish_trap.py -- [export] [render]
import bpy, bmesh, math, os, random, sys, addon_utils
from mathutils import Vector, Matrix, noise
from mathutils.bvhtree import BVHTree

addon_utils.enable('bl_ext.user_default.kenshi_io_tools', default_set=True)
IMP = getattr(bpy.ops, 'import')
EXP = getattr(bpy.ops, 'export')
HERE = os.path.dirname(os.path.dirname(os.path.abspath(__file__))).replace(chr(92), '/') + '/'
DATA = os.environ.get('KENSHI_PATH', 'E:/SteamLibrary/steamapps/common/Kenshi').replace(chr(92), '/') + '/data/'
OUT = HERE + 'out/AgeOfIndustry/buildings/'
REN = HERE + 'model/renders/'
ARGS = sys.argv[sys.argv.index('--') + 1:] if '--' in sys.argv else ['render']
for o in list(bpy.data.objects):
    bpy.data.objects.remove(o)

rnd = random.Random(29)
SW, SH = 512.0, 4096.0
R = {
    'plate': (6, 6, 226, 480), 'band': (0, 988, 512, 1020), 'patch': (228, 524, 338, 604),
    'board0': (2, 1538, 510, 1563), 'board1': (2, 1568, 510, 1592), 'board2': (2, 1597, 510, 1621), 'wood': (2, 1630, 510, 1788),
    'cloth': (4, 1798, 508, 2044), 'burlap': (4, 2110, 360, 2540), 'rust': (4, 2800, 508, 3066),
    'clay': (6, 3500, 402, 3700), 'cream': (6, 3724, 400, 3976), 'grey': (418, 3724, 508, 4000), 'tan': (418, 3210, 508, 3700),
}
PARTS = []

WOOD = (.76, .66, .55)
DARKWOOD = (.58, .50, .42)
WETWOOD = (.46, .42, .37)
ROPE = (.74, .66, .52)
IRON = (.56, .53, .50)
STONE = (.54, .53, .50)
PEARL = (.86, .84, .76)
SHELL = (.42, .41, .40)
FLOAT = (.72, .48, .34)


class Piece:
    def __init__(self, name, tint=(1, 1, 1), wear=0.55):
        self.name, self.tint, self.wear = name, tint, wear
        self.bm = bmesh.new()
        self.uv = self.bm.loops.layers.uv.new('UVMap')
        PARTS.append(self)

    def on(self, region):
        if R[region][1] >= 1792:
            self.wear = None
        return self

    def move(self, at=(0, 0, 0), rot=(0, 0, 0)):
        m = (Matrix.Translation(Vector(at))
             @ Matrix.Rotation(math.radians(rot[2]), 4, 'Z')
             @ Matrix.Rotation(math.radians(rot[1]), 4, 'Y')
             @ Matrix.Rotation(math.radians(rot[0]), 4, 'X'))
        bmesh.ops.transform(self.bm, matrix=m, verts=self.bm.verts[:])
        return self


def region_uv(region, spans, density):
    x0, y0, x1, y1 = R[region]
    w, h = x1 - x0, y1 - y0
    d = min(density, w / max(spans[0], 1e-3), h / max(spans[1], 1e-3))
    ox = x0 + rnd.random() * max(0.0, w - spans[0] * d)
    oy = y0 + rnd.random() * max(0.0, h - spans[1] * d)
    return lambda u, v: ((ox + u * d) / SW, 1 - (oy + v * d) / SH)


def box(name, size, at, region, rot=(0, 0, 0), tint=(1, 1, 1), bevel=0.08, density=16, wear=0.72, cuts=0, jitter=0.0):
    p = Piece(name, tint, wear).on(region)
    bm = p.bm
    bmesh.ops.create_cube(bm, size=1.0)
    for v in bm.verts:
        v.co = Vector((v.co.x * size[0], v.co.y * size[1], v.co.z * size[2]))
        if jitter:
            v.co += Vector([rnd.uniform(-jitter, jitter) for _ in range(3)])
    if bevel:
        bmesh.ops.bevel(bm, geom=bm.edges[:], offset=min(bevel, min(size) * 0.28), segments=1, affect='EDGES')
    ax = max(range(3), key=lambda i: size[i])
    for k in range(1, cuts):
        co = Vector((0, 0, 0))
        co[ax] = -size[ax] / 2 + size[ax] * k / cuts
        no = Vector((0, 0, 0))
        no[ax] = 1
        bmesh.ops.bisect_plane(bm, geom=bm.verts[:] + bm.edges[:] + bm.faces[:], plane_co=co, plane_no=no)
    maps = {}
    for f in bm.faces:
        n = max(range(3), key=lambda i: abs(f.normal[i]))
        s = f.normal[n] > 0
        if (n, s) not in maps:
            axes = [i for i in range(3) if i != n]
            if size[axes[1]] > size[axes[0]]:
                axes.reverse()
            maps[(n, s)] = (axes, region_uv(region, (size[axes[0]] + 0.02 + 2 * jitter, size[axes[1]] + 0.02 + 2 * jitter), density))
        axes, uv = maps[(n, s)]
        for l in f.loops:
            l[p.uv].uv = uv(l.vert.co[axes[0]] + size[axes[0]] / 2 + jitter, l.vert.co[axes[1]] + size[axes[1]] / 2 + jitter)
        f.smooth = False
    return p.move(at, rot)


def cyl(name, a, b, r0, r1=None, region='wood', seg=8, tint=WOOD, wear=0.65):
    if r1 is None:
        r1 = r0
    a, b = Vector(a), Vector(b)
    d = b - a
    length = d.length
    p = Piece(name, tint, wear).on(region)
    bm = p.bm
    ring0 = [bm.verts.new((r0 * math.cos(2 * math.pi * i / seg), r0 * math.sin(2 * math.pi * i / seg), 0)) for i in range(seg)]
    ring1 = [bm.verts.new((r1 * math.cos(2 * math.pi * i / seg), r1 * math.sin(2 * math.pi * i / seg), length)) for i in range(seg)]
    rmax = max(r0, r1)
    uv = region_uv(region, (2 * math.pi * rmax, length), 16)
    for i in range(seg):
        j = (i + 1) % seg
        f = bm.faces.new((ring0[i], ring0[j], ring1[j], ring1[i]))
        f.smooth = True
        for l, (u, v) in zip(f.loops, ((i, 0), (i + 1, 0), (i + 1, 1), (i, 1))):
            l[p.uv].uv = uv(2 * math.pi * rmax * u / seg, length * v)
    for ring, flip in ((ring0, True), (ring1, False)):
        f = bm.faces.new(ring[::-1] if flip else ring)
        f.smooth = False
        r = max(v.co.xy.length for v in ring)
        cap = region_uv(region, (2 * r + 0.02, 2 * r + 0.02), 16)
        for l in f.loops:
            l[p.uv].uv = cap(l.vert.co.x + r, l.vert.co.y + r)
    q = Vector((0, 0, 1)).rotation_difference(d.normalized()).to_matrix().to_4x4()
    bmesh.ops.transform(bm, matrix=Matrix.Translation(a) @ q, verts=bm.verts[:])
    return p


def rock(name, at, scale=(1.5, 1.2, 0.9), region='grey', tint=STONE):
    p = Piece(name, tint, 0.7).on(region)
    bm = p.bm
    bmesh.ops.create_icosphere(bm, subdivisions=2, radius=1.0)
    for v in bm.verts:
        n = 0.85 + 0.3 * noise.noise(v.co * 1.4 + Vector(at) * 0.2)
        v.co = Vector((v.co.x * scale[0] * n, v.co.y * scale[1] * n, v.co.z * scale[2] * n))
    uv = region_uv(region, (max(scale) * 3, max(scale) * 3), 16)
    for f in bm.faces:
        f.smooth = True
        for l in f.loops:
            l[p.uv].uv = uv(l.vert.co.x + scale[0], l.vert.co.y + scale[1])
    return p.move(at)


def build_shore_frame():
    # Four sturdy corner posts driven deep below ground (-25) so sloped shorelines never leave gaps.
    # Front posts stop cleanly at the sorting table height so the worker has open reach to the tray; rear posts rise to hold the haul winch.
    posts = [(-8.2, -10.4, 10.8), (8.2, -10.4, 10.8), (-8.2, -2.4, 15.2), (8.2, -2.4, 15.2)]
    for idx, (x, y, h) in enumerate(posts):
        cyl(f'post_{idx}', (x, y, -25.0), (x, y, h), 0.78, 0.66, 'wood', seg=7, tint=DARKWOOD)

    # Haul-winch drum and axle across the two taller rear posts
    cyl('winch_drum', (-5.5, -2.4, 13.6), (5.5, -2.4, 13.6), 0.78, 0.78, 'burlap', seg=10, tint=ROPE)
    cyl('winch_axle', (-9.4, -2.4, 13.6), (9.6, -2.4, 13.6), 0.42, 0.42, 'rust', seg=7, tint=IRON)
    # Hand crank on the right side of the winch
    box('crank_arm', (0.45, 0.55, 2.8), (9.6, -2.4, 14.8), 'rust', tint=IRON, bevel=0.05)
    cyl('crank_grip', (9.6, -2.4, 16.0), (11.4, -2.4, 16.0), 0.34, 0.32, 'wood', seg=7, tint=WOOD)

    # Side stringers supporting the slatted sorting table at z = 9.8
    for sx in (-8.2, 8.2):
        box(f'rail_{sx}', (0.8, 9.2, 1.0), (sx, -6.4, 9.3), 'board1', tint=DARKWOOD, cuts=2)
    box('rail_front', (16.8, 0.8, 1.0), (0, -10.4, 9.3), 'board0', tint=DARKWOOD, cuts=3)
    box('rail_back', (16.8, 0.8, 1.0), (0, -2.4, 9.3), 'board2', tint=DARKWOOD, cuts=3)

    # Slatted tabletop planks (5 boards across y = -10.2..-2.6 at z = 10.0)
    for i in range(5):
        py = -9.6 + i * 1.6
        reg = ('board0', 'board1', 'board2')[i % 3]
        box(f'deck_{i}', (17.2, 1.42, 0.52), (0, py, 10.05), reg, tint=WOOD, cuts=4, jitter=0.03)

    # Low wooden sorting tray on the tabletop containing freshly pried shells and a few pale pearls
    box('tray_base', (7.8, 5.4, 0.38), (-2.2, -6.6, 10.45), 'board1', tint=DARKWOOD, bevel=0.04)
    for sx, sy, w, d in ((-6.0, -6.6, 0.45, 5.6), (1.6, -6.6, 0.45, 5.6), (-2.2, -9.2, 8.0, 0.45), (-2.2, -4.0, 8.0, 0.45)):
        box('tray_wall', (w, d, 1.35), (sx, sy, 11.05), 'board0', tint=WOOD, bevel=0.04)

    # Shells and small pearls in the sorting tray
    shell_spots = [(-4.4, -7.8, 10.9, 22), (-3.1, -5.6, 10.9, -35), (-1.4, -7.4, 10.9, 65),
                   (-0.2, -5.8, 10.9, -15), (-3.6, -6.9, 10.95, 110), (-1.8, -5.4, 10.9, 48)]
    for idx, (x, y, z, yaw) in enumerate(shell_spots):
        rock(f'shell_{idx}', (x, y, z), (0.85, 0.62, 0.32), 'rust', tint=(.30, .29, .28))
    pearl_spots = [(-3.9, -7.2, 11.12), (-2.2, -6.3, 11.10), (-0.9, -7.1, 11.12), (-2.8, -5.9, 11.10)]
    for idx, (x, y, z) in enumerate(pearl_spots):
        rock(f'pearl_{idx}', (x, y, z), (0.34, 0.32, 0.30), 'cream', tint=PEARL)

    # Open wooden wash bucket (rim + recessed water interior) and pry knife on the right half of the table
    cyl('bucket_outer', (4.8, -6.4, 10.32), (4.8, -6.4, 13.45), 1.55, 1.85, 'wood', seg=12, tint=DARKWOOD)
    cyl('bucket_rim', (4.8, -6.4, 13.38), (4.8, -6.4, 13.68), 1.85, 1.88, 'wood', seg=12, tint=WOOD)
    cyl('bucket_water', (4.8, -6.4, 13.52), (4.8, -6.4, 13.70), 1.58, 1.58, 'grey', seg=12, tint=(.24, .30, .30))
    cyl('bucket_band1', (4.8, -6.4, 11.1), (4.8, -6.4, 11.45), 1.66, 1.69, 'rust', seg=12, tint=IRON)
    cyl('bucket_band2', (4.8, -6.4, 12.7), (4.8, -6.4, 13.05), 1.80, 1.83, 'rust', seg=12, tint=IRON)
    box('knife_handle', (0.42, 1.4, 0.35), (2.7, -8.3, 10.48), 'wood', rot=(0, 0, 28), tint=DARKWOOD, bevel=0.04)
    box('knife_blade', (0.32, 1.5, 0.12), (3.35, -7.1, 10.44), 'plate', rot=(0, 0, 28), tint=IRON, bevel=0.02)

    # Angled diagonal braces on the sides for sturdy Kenshi look
    for sx in (-8.2, 8.2):
        cyl(f'brace_{sx}', (sx, -10.2, 3.0), (sx, -2.6, 9.0), 0.38, 0.38, 'wood', seg=6, tint=DARKWOOD)


def build_water_trap():
    # Slatted wooden & burlap shellfish basket cage extending into the water (y = +8..+24)
    # Slightly submerged below z = 0 (-3.2 to +5.8) so it rests naturally in shoreline shallows.
    cx, cy, cz = 0.0, 15.5, 1.2
    w, l, h = 11.2, 14.8, 7.6

    # Four corner skids/posts extending slightly below the cage into the mud
    for sx in (-w / 2, w / 2):
        for sy in (-l / 2, l / 2):
            cyl('cage_post', (cx + sx, cy + sy, -18.0), (cx + sx, cy + sy, cz + h / 2 + 0.6), 0.48, 0.44, 'wood', seg=6, tint=WETWOOD)

    # Horizontal frame rails around bottom and top of the cage
    for rz in (cz - h / 2 + 0.4, cz + h / 2 - 0.3):
        for sx in (-w / 2, w / 2):
            box('cage_rail_y', (0.65, l + 0.4, 0.65), (cx + sx, cy, rz), 'board2', tint=WETWOOD, cuts=3)
        for sy in (-l / 2, l / 2):
            box('cage_rail_x', (w + 0.4, 0.65, 0.65), (cx, cy + sy, rz), 'board1', tint=WETWOOD, cuts=2)

    # Vertical wooden slats along left, right, and far ends (gaps between slats so water flows through)
    for k in range(-3, 4):
        sy = cy + k * 2.0
        for sx in (-w / 2, w / 2):
            box('slat_side', (0.28, 0.95, h - 0.6), (cx + sx, sy, cz), 'board0', tint=WETWOOD, bevel=0.03)
    for k in range(-2, 3):
        sx = cx + k * 2.1
        box('slat_back', (0.95, 0.28, h - 0.6), (sx, cy + l / 2, cz), 'board1', tint=WETWOOD, bevel=0.03)

    # Top slatted lid + angled funnel entrance on the water side
    for k in range(-2, 3):
        sx = cx + k * 2.15
        box('slat_top', (1.05, l - 0.4, 0.28), (sx, cy, cz + h / 2), 'board2', tint=WOOD, bevel=0.03, cuts=3)
    # Burlap net lining draped over the middle of the cage
    box('net_drape', (w - 0.6, l - 1.2, 0.45), (cx, cy, cz - h / 2 + 0.65), 'burlap', tint=ROPE, bevel=0.05)

    # Stone sinker weights lashed at the front corners of the trap
    rock('sinker_l', (cx - w / 2 - 1.1, cy - l / 2 + 1.4, -1.6), (1.7, 1.3, 1.0), 'grey', tint=STONE)
    rock('sinker_r', (cx + w / 2 + 1.1, cy - l / 2 + 1.8, -1.5), (1.5, 1.4, 0.95), 'grey', tint=STONE)

    # Two taut haul ropes connecting the winch drum at y = -2.4, z = 13.6 down to the front of the cage at y = +8.1, z = 4.6
    cyl('haul_rope_l', (-3.4, -2.2, 13.3), (-4.2, 8.2, 4.7), 0.22, 0.22, 'burlap', seg=6, tint=ROPE)
    cyl('haul_rope_r', (3.4, -2.2, 13.3), (4.2, 8.2, 4.7), 0.22, 0.22, 'burlap', seg=6, tint=ROPE)

    # Wooden marker buoy tethered past the far end of the trap (y = +27.5)
    cyl('buoy_line', (0.0, cy + l / 2, cz + 1.5), (1.6, 26.8, 0.6), 0.16, 0.16, 'burlap', seg=5, tint=ROPE)
    cyl('buoy_body', (1.6, 26.8, -1.8), (1.6, 26.8, 3.2), 1.35, 1.15, 'wood', seg=9, tint=FLOAT)
    cyl('buoy_band', (1.6, 26.8, 0.4), (1.6, 26.8, 1.1), 1.32, 1.30, 'rust', seg=9, tint=IRON)


def join():
    me = bpy.data.meshes.new('aoi_shellfish_trap')
    all_v, all_f, info = [], [], []
    for p in PARTS:
        bmesh.ops.triangulate(p.bm, faces=p.bm.faces[:])
        off = len(all_v)
        p.bm.verts.ensure_lookup_table()
        for v in p.bm.verts:
            all_v.append(v.co.copy())
        for f in p.bm.faces:
            all_f.append([v.index + off for v in f.verts])
            info.append((p, [l[p.uv].uv.copy() for l in f.loops], f.smooth))
        p.bm.free()

    me.from_pydata(all_v, [], all_f)
    uv = me.uv_layers.new(name='UVMap')
    cc = me.color_attributes.new('Colour0', 'BYTE_COLOR', 'CORNER')
    ca = me.color_attributes.new('Alpha0', 'BYTE_COLOR', 'CORNER')

    bvh = BVHTree.FromPolygons(all_v, all_f)
    dirs = []
    for k in range(18):
        z = 0.15 + 0.85 * (k + 0.5) / 18
        r = math.sqrt(max(0.0, 1 - z * z))
        a = k * 2.3999632
        dirs.append(Vector((r * math.cos(a), r * math.sin(a), z)))

    memo = {}
    for fi, poly in enumerate(me.polygons):
        p, fuvs, smooth = info[fi]
        poly.use_smooth = smooth
        for k, li in enumerate(poly.loop_indices):
            uv.data[li].uv = fuvs[k]
            vi = me.loops[li].vertex_index
            co = me.vertices[vi].co
            key = (round(co.x, 1), round(co.y, 1), round(co.z, 1))
            if key not in memo:
                hit = 0.0
                for d in dirs:
                    h = bvh.ray_cast(co + d * 0.15, d, 8.0)
                    if h[0] is not None:
                        hit += 1 - h[3] / 8.0 * 0.65
                memo[key] = 1 - hit / len(dirs)
            shade = 0.45 + 0.55 * (memo[key] ** 0.9)
            grime = 0.90 + 0.16 * noise.noise(co * 0.35)
            # Darken near and below the waterline for wet-wood shoreline realism
            wet = 0.68 + 0.32 * min(1.0, max(0.0, (co.z + 2.0) / 8.0))
            v = [max(0.06, min(1.0, c * shade * grime * wet)) for c in p.tint]
            cc.data[li].color_srgb = (*[c ** 1.75 for c in v], 1.0)
            a = 1.0 if p.wear is None else max(0.0, min(1.0, 1.0 - p.wear + 0.42 * noise.noise(co * 0.45 + Vector((7, 2, 4)))))
            ca.data[li].color_srgb = (a, a, a, 1.0)

    me.set_sharp_from_angle(angle=math.radians(42))
    o = bpy.data.objects.new('aoi_shellfish_trap', me)
    bpy.context.scene.collection.objects.link(o)
    me.materials.append(bpy.data.materials.new('furniture_atlas_modular'))
    lo = [round(min(v.co[i] for v in me.vertices), 2) for i in range(3)]
    hi = [round(max(v.co[i] for v in me.vertices), 2) for i in range(3)]
    print('MESH', len(me.polygons), 'triangles', len(me.vertices), 'points', lo, hi)
    return o


def look(o):
    m = o.data.materials[0]
    m.use_nodes = True
    nt = m.node_tree
    bsdf = nt.nodes['Principled BSDF']

    def tex(f, data=False):
        t = nt.nodes.new('ShaderNodeTexImage')
        t.image = bpy.data.images.load(DATA + 'buildings/materials/' + f)
        t.image.alpha_mode = 'CHANNEL_PACKED'
        if data:
            t.image.colorspace_settings.name = 'Non-Color'
        return t

    def attr(n, power=0.4545):
        a = nt.nodes.new('ShaderNodeAttribute')
        a.attribute_name = n
        g = nt.nodes.new('ShaderNodeGamma')
        g.inputs[1].default_value = power
        nt.links.new(a.outputs['Color'], g.inputs[0])
        return g

    mix = nt.nodes.new('ShaderNodeMixRGB')
    nt.links.new(attr('Alpha0').outputs[0], mix.inputs[0])
    nt.links.new(tex('props_atlas_worn_diffuse.dds').outputs[0], mix.inputs[1])
    nt.links.new(tex('props_atlas_regular_diffuse.dds').outputs[0], mix.inputs[2])
    mul = nt.nodes.new('ShaderNodeMixRGB')
    mul.blend_type = 'MULTIPLY'
    mul.inputs[0].default_value = 1
    nt.links.new(mix.outputs[0], mul.inputs[1])
    nt.links.new(attr('Colour0', 0.2066).outputs[0], mul.inputs[2])
    nt.links.new(mul.outputs[0], bsdf.inputs['Base Color'])
    bsdf.inputs['Roughness'].default_value = 0.8
    nm = nt.nodes.new('ShaderNodeNormalMap')
    nt.links.new(tex('props_atlas_regular_normal.dds', True).outputs[0], nm.inputs[1])
    nt.links.new(nm.outputs[0], bsdf.inputs['Normal'])


def render(o):
    os.makedirs(REN, exist_ok=True)
    look(o)
    sc = bpy.context.scene
    # Ground plane + translucent shallow water plane at z = -0.2 for shoreline visualization
    bpy.ops.mesh.primitive_plane_add(size=300, location=(0, 0, -0.5))
    g = bpy.data.materials.new('g')
    g.use_nodes = True
    g.node_tree.nodes['Principled BSDF'].inputs['Base Color'].default_value = (.16, .13, .10, 1)
    bpy.context.object.data.materials.append(g)

    bpy.ops.mesh.primitive_plane_add(size=300, location=(0, 150, -0.1))
    wm = bpy.data.materials.new('water')
    wm.use_nodes = True
    wb = wm.node_tree.nodes['Principled BSDF']
    wb.inputs['Base Color'].default_value = (.06, .14, .16, 1)
    wb.inputs['Roughness'].default_value = 0.15
    wb.inputs['Alpha'].default_value = 0.55
    bpy.context.object.data.materials.append(wm)

    sun = bpy.data.lights.new('s', 'SUN')
    sun.energy = 5
    sun.angle = 0.05
    so = bpy.data.objects.new('s', sun)
    so.rotation_euler = (math.radians(48), 0, math.radians(-38))
    sc.collection.objects.link(so)
    w = bpy.data.worlds.new('w')
    w.use_nodes = True
    w.node_tree.nodes['Background'].inputs[0].default_value = (.55, .6, .7, 1)
    w.node_tree.nodes['Background'].inputs[1].default_value = 0.9
    sc.world = w
    sc.render.engine = 'CYCLES'
    sc.cycles.samples = 32
    sc.cycles.use_denoising = True
    try:
        pr = bpy.context.preferences.addons['cycles'].preferences
        pr.compute_device_type = 'OPTIX'
        pr.get_devices()
        for d in pr.devices:
            d.use = True
        sc.cycles.device = 'GPU'
    except Exception:
        pass
    sc.view_settings.view_transform = 'Standard'
    sc.view_settings.exposure = 0.8
    cam = bpy.data.cameras.new('c')
    co = bpy.data.objects.new('c', cam)
    sc.collection.objects.link(co)
    sc.camera = co
    cam.lens = 50
    cam.clip_end = 2000

    def shot(tag, eye, target, res=(1200, 800)):
        co.location = eye
        co.rotation_euler = (Vector(target) - Vector(eye)).to_track_quat('-Z', 'Y').to_euler()
        sc.render.resolution_x, sc.render.resolution_y = res
        sc.render.filepath = REN + tag + '.png'
        bpy.ops.render.render(write_still=True)

    shot('trap_3q', (-34, -36, 26), (0, 6, 5))
    shot('trap_side', (46, 6, 18), (0, 6, 4))
    shot('trap_close', (-10, -24, 20), (-1, -6, 11))


def export(o):
    os.makedirs(OUT, exist_ok=True)
    bpy.ops.object.select_all(action='DESELECT')
    o.select_set(True)
    bpy.context.view_layer.objects.active = o
    print('EXPORT', EXP.kenshi_ogre_objects(
        filepath=OUT + 'aoi_shellfish_trap.mesh',
        export_version='V_1_10',
        tangent_format='TANGENT_4',
        export_colour=True),
        os.path.getsize(OUT + 'aoi_shellfish_trap.mesh'))

    bpy.ops.rigidbody.world_add()
    boxes = []
    # Two clean passive collision boxes: shore sorting table/frame and water cage
    for lo, hi in (((-9.0, -11.0, 0.0), (9.0, -1.8, 15.5)), ((-6.0, 7.8, -3.5), (6.0, 23.2, 5.5))):
        bpy.ops.mesh.primitive_cube_add(size=1, location=[(a + b) / 2 for a, b in zip(lo, hi)])
        b = bpy.context.object
        b.name = 'aoi_shellfish_trap_COL%d' % len(boxes)
        b.scale = [q - p for p, q in zip(lo, hi)]
        bpy.ops.object.transform_apply(location=False, rotation=False, scale=True)
        bpy.ops.rigidbody.object_add()
        b.rigid_body.type = 'PASSIVE'
        b.rigid_body.collision_shape = 'BOX'
        boxes.append(b)
    bpy.ops.object.select_all(action='DESELECT')
    for b in boxes:
        b.select_set(True)
    bpy.context.view_layer.objects.active = boxes[0]
    print('EXPORT', EXP.kenshi_physx_objects(filepath=OUT + 'aoi_shellfish_trap_COL.xml', objects='SELECTED', transform='SCENE'))
    for b in boxes:
        bpy.data.objects.remove(b)


build_shore_frame()
build_water_trap()
obj = join()
if 'export' in ARGS:
    export(obj)
if 'render' in ARGS:
    render(obj)
print('DONE')
