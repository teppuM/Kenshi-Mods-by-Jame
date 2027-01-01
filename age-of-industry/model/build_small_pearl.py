# Small Pearl: an original small shoreline pearl item mesh (on Kenshi's pearl material 5263-lanterns_otto.mod) plus its 64x64 RGBA icon.
# Built from a subdivided icosphere (zero degenerate pole rings!) with gentle organic irregularity so it reads like a natural river/coastal pearl.
# Run: D:\Steam\steamapps\common\Blender\blender.exe -b --factory-startup --python build_small_pearl.py -- [export] [icon]
import bpy, bmesh, math, os, sys, addon_utils
from mathutils import Vector, noise

addon_utils.enable('bl_ext.user_default.kenshi_io_tools', default_set=True)
EXP = getattr(bpy.ops, 'export')
HERE = os.path.dirname(os.path.dirname(os.path.abspath(__file__))).replace(chr(92), '/') + '/'
OUT = HERE + 'out/AgeOfIndustry/items/'
REN = HERE + 'model/renders/'
ARGS = sys.argv[sys.argv.index('--') + 1:] if '--' in sys.argv else ['export', 'icon']
for o in list(bpy.data.objects):
    bpy.data.objects.remove(o)


def make_pearl_mesh():
    # Three small clustered river pearls (one main ~0.85 radius, two smaller beside it) so it sits cleanly on the ground and reads distinctly from Leviathan Pearl!
    bm = bmesh.new()
    uv = bm.loops.layers.uv.new('UVMap')

    def add_bead(center, radius, seed):
        sub = bmesh.new()
        bmesh.ops.create_icosphere(sub, subdivisions=3, radius=radius)
        for v in sub.verts:
            bump = 1.0 + 0.06 * noise.noise(v.co * 2.2 + Vector((seed, seed * 1.7, seed * 0.5)))
            v.co = Vector((v.co.x * bump, v.co.y * bump, v.co.z * bump * 0.94)) + Vector(center)
        # Copy into main bmesh with spherical UVs
        vmap = {}
        for v in sub.verts:
            vmap[v.index] = bm.verts.new(v.co)
        for f in sub.faces:
            nf = bm.faces.new([vmap[v.index] for v in f.verts])
            nf.smooth = True
            for l in nf.loops:
                d = (l.vert.co - Vector(center)).normalized()
                su = 0.5 + math.atan2(d.y, d.x) / (2 * math.pi)
                sv = 0.5 + math.asin(max(-1.0, min(1.0, d.z))) / math.pi
                # Map strictly inside Item_Leviathan_Pearl's nacre patch on Item_Atlas_ottos (5263-lanterns_otto.mod): u=[0.175,0.420], v=[0.034,0.084]
                l[uv].uv = (0.175 + su * (0.420 - 0.175), 0.034 + sv * (0.084 - 0.034))
        sub.free()

    # Asymmetric trio of small river pearls nestled together (reads clearly at 1x1 without looking like ears)
    add_bead((-0.30, -0.10, 0.68), 0.72, 1.3)
    add_bead((0.68, -0.18, 0.50), 0.52, 4.7)
    add_bead((0.12, 0.58, 0.44), 0.46, 8.2)

    me = bpy.data.meshes.new('aoi_small_pearl')
    bm.to_mesh(me)
    bm.free()

    o = bpy.data.objects.new('aoi_small_pearl', me)
    bpy.context.scene.collection.objects.link(o)
    mat = bpy.data.materials.new('pearl_mat')
    me.materials.append(mat)
    print('PEARL_MESH', len(me.polygons), 'triangles', len(me.vertices), 'verts')
    return o


def export_mesh(o):
    os.makedirs(OUT, exist_ok=True)
    bpy.ops.object.select_all(action='DESELECT')
    o.select_set(True)
    bpy.context.view_layer.objects.active = o
    print('EXPORT', EXP.kenshi_ogre_objects(
        filepath=OUT + 'aoi_small_pearl.mesh',
        export_version='V_1_10',
        tangent_format='TANGENT_4',
        export_colour=False),
        os.path.getsize(OUT + 'aoi_small_pearl.mesh'))


def render_icon(o):
    os.makedirs(OUT, exist_ok=True)
    os.makedirs(REN, exist_ok=True)
    mat = o.data.materials[0]
    mat.use_nodes = True
    nt = mat.node_tree
    bsdf = nt.nodes['Principled BSDF']
    # Warm creamy-ivory Kenshi nacre look matching Leviathan Pearl's palette
    tex = nt.nodes.new('ShaderNodeTexNoise')
    tex.inputs['Scale'].default_value = 6.0
    tex.inputs['Detail'].default_value = 4.0
    ramp = nt.nodes.new('ShaderNodeValToRGB')
    ramp.color_ramp.elements[0].position = 0.22
    ramp.color_ramp.elements[0].color = (0.48, 0.42, 0.30, 1.0)
    ramp.color_ramp.elements[1].position = 0.76
    ramp.color_ramp.elements[1].color = (0.94, 0.89, 0.76, 1.0)
    nt.links.new(tex.outputs['Fac'], ramp.inputs['Fac'])
    nt.links.new(ramp.outputs['Color'], bsdf.inputs['Base Color'])
    bsdf.inputs['Roughness'].default_value = 0.24
    if 'Coat Weight' in bsdf.inputs:
        bsdf.inputs['Coat Weight'].default_value = 0.65
        bsdf.inputs['Coat Roughness'].default_value = 0.14

    sc = bpy.context.scene
    sc.render.film_transparent = True
    sc.render.engine = 'CYCLES'
    sc.cycles.samples = 64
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

    # Key + warm rim lighting so the small cluster pops sharply on dark Kenshi inventory slots
    key = bpy.data.lights.new('key', 'AREA')
    key.energy = 85
    key.size = 3.0
    ko = bpy.data.objects.new('key', key)
    ko.location = (-2.6, -3.2, 4.2)
    ko.rotation_euler = (Vector((0.1, 0.2, 0.6)) - ko.location).to_track_quat('-Z', 'Y').to_euler()
    sc.collection.objects.link(ko)

    rim = bpy.data.lights.new('rim', 'AREA')
    rim.energy = 45
    rim.size = 2.5
    ro = bpy.data.objects.new('rim', rim)
    ro.location = (3.0, 2.8, 2.2)
    ro.rotation_euler = (Vector((0.1, 0.2, 0.6)) - ro.location).to_track_quat('-Z', 'Y').to_euler()
    sc.collection.objects.link(ro)

    w = bpy.data.worlds.new('w')
    w.use_nodes = True
    w.node_tree.nodes['Background'].inputs[0].default_value = (0.35, 0.34, 0.30, 1)
    w.node_tree.nodes['Background'].inputs[1].default_value = 0.65
    sc.world = w

    cam = bpy.data.cameras.new('c')
    co = bpy.data.objects.new('c', cam)
    sc.collection.objects.link(co)
    sc.camera = co
    cam.lens = 70
    co.location = (0.12, -3.6, 3.1)
    co.rotation_euler = (Vector((0.12, 0.06, 0.56)) - co.location).to_track_quat('-Z', 'Y').to_euler()

    sc.view_settings.view_transform = 'Standard'
    sc.view_settings.exposure = 0.3
    sc.render.image_settings.file_format = 'PNG'
    sc.render.image_settings.color_mode = 'RGBA'

    # Render 256x256 preview and 64x64 game icon
    sc.render.resolution_x = sc.render.resolution_y = 256
    sc.render.filepath = REN + 'small_pearl_preview.png'
    bpy.ops.render.render(write_still=True)

    sc.render.resolution_x = sc.render.resolution_y = 64
    sc.render.filepath = OUT + 'aoi_small_pearl.png'
    bpy.ops.render.render(write_still=True)
    print('ICON_DONE', os.path.getsize(OUT + 'aoi_small_pearl.png'))


obj = make_pearl_mesh()
if 'export' in ARGS:
    export_mesh(obj)
if 'icon' in ARGS:
    render_icon(obj)
print('DONE')
