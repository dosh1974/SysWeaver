"""
SysWeaver Blender worker.

Runs inside a headless Blender ("blender -b --factory-startup --python sw_blender_server.py -- --port P --token T").
Connects back to the BlenderService on 127.0.0.1:P, sends a hello message containing the token, then executes
commands until the connection closes (Blender exits when the service goes away).

Protocol: one JSON object per line (UTF-8) in both directions.
Request:  {"id": n, "cmd": "name", "scene": "path to the .blend of the scene or null", "out": "output folder", "params": {...}}
Response: {"id": n, "ok": true, "result": ...} or {"id": n, "ok": false, "error": "message", "trace": "traceback"}

The scene of a request is loaded before the command is run (unless it's already loaded and unchanged on disc),
a command that changes the scene has it saved afterwards. Files written to the output folder are collected by the service.
"""

import contextlib
import io
import json
import math
import os
import shutil
import socket
import sys
import traceback

import bpy
import mathutils


#   Max number of chars of captured output returned to the caller
MAX_OUTPUT_CHARS = 20000

#   Max number of files that executed code can write to the output folder (every one becomes a file of the chat)
MAX_OUTPUT_FILES = 64

#   Max number of objects listed by scene_info
MAX_SCENE_OBJECTS = 200


def parse_args():
    """Get the arguments after "--" as a dictionary ("--port 123" => {"port": "123"})."""
    argv = sys.argv
    args = argv[argv.index("--") + 1:] if "--" in argv else []
    d = {}
    i = 0
    while i < len(args):
        a = args[i]
        if a.startswith("--") and (i + 1) < len(args):
            d[a[2:]] = args[i + 1]
            i += 2
        else:
            i += 1
    return d


# --------------------------------------------------------------------------------------------------------------------
#   Helpers
# --------------------------------------------------------------------------------------------------------------------

def r3(v, digits=4):
    """A vector (or any iterable of numbers) as a list of rounded floats."""
    return [round(float(x), digits) for x in v]


def vec3(v, name):
    """Validate and convert a list of 3 numbers."""
    if v is None:
        return None
    if (not isinstance(v, (list, tuple))) or (len(v) != 3):
        raise ValueError(f"{name} must be an array of 3 numbers")
    return mathutils.Vector([float(x) for x in v])


def color4(v, name):
    """Validate and convert a color, 3 or 4 numbers in the range [0, 1] (alpha defaults to 1)."""
    if v is None:
        return None
    if (not isinstance(v, (list, tuple))) or (len(v) not in (3, 4)):
        raise ValueError(f"{name} must be an array of 3 or 4 numbers (RGB or RGBA in the range 0 to 1)")
    c = [float(x) for x in v]
    if len(c) == 3:
        c.append(1.0)
    return c


def get_object(name):
    """Get an object by name, raises a descriptive error if not found."""
    o = bpy.data.objects.get(name)
    if o is None:
        names = [x.name for x in bpy.data.objects][:50]
        raise ValueError(f"No object named {name!r} exists, objects: {names}")
    return o


def look_at(obj, target):
    """Rotate an object so that its -Z axis points at the target (cameras and lights)."""
    direction = target - obj.matrix_world.translation
    if direction.length < 1e-6:
        return
    obj.rotation_mode = "XYZ"
    obj.rotation_euler = direction.to_track_quat("-Z", "Y").to_euler()


def world_bounds(objects):
    """The world space bounding box (min, max) of the objects, None if there are no objects with geometry."""
    mn = None
    mx = None
    for o in objects:
        if o.type not in ("MESH", "CURVE", "SURFACE", "META", "FONT", "VOLUME", "POINTCLOUD", "CURVES", "GREASEPENCIL"):
            continue
        for c in o.bound_box:
            w = o.matrix_world @ mathutils.Vector(c)
            if mn is None:
                mn = w.copy()
                mx = w.copy()
            else:
                mn = mathutils.Vector((min(mn.x, w.x), min(mn.y, w.y), min(mn.z, w.z)))
                mx = mathutils.Vector((max(mx.x, w.x), max(mx.y, w.y), max(mx.z, w.z)))
    if mn is None:
        return None
    return (mn, mx)


def set_engine(render, name):
    """Set the render engine from a friendly name (EEVEE, CYCLES, WORKBENCH) or an engine identifier.
    The engine enum is dynamic (add-on engines like Cycles register themselves), so the identifiers are tried."""
    if not name:
        return
    n = name.strip().upper()
    candidates = {
        "EEVEE": ["BLENDER_EEVEE", "BLENDER_EEVEE_NEXT"],
        "CYCLES": ["CYCLES"],
        "WORKBENCH": ["BLENDER_WORKBENCH"],
    }.get(n, [n])
    for c in candidates:
        try:
            render.engine = c
            return
        except TypeError:
            pass
    raise ValueError(f"Unknown render engine {name!r}, use one of: EEVEE, CYCLES, WORKBENCH")


def safe_filename(name, default):
    """A file name without folders or characters that are invalid on common file systems."""
    if not name:
        return default
    name = os.path.basename(str(name))
    bad = '<>:"/\\|?*'
    name = "".join("_" if (c in bad or ord(c) < 32) else c for c in name).strip(" .")
    return name or default


def principled(mat):
    """Get (creating if needed) the Principled BSDF node of a material."""
    try:
        if hasattr(mat, "use_nodes") and not mat.use_nodes:
            mat.use_nodes = True
    except Exception:
        pass
    nt = mat.node_tree
    for n in nt.nodes:
        if n.type == "BSDF_PRINCIPLED":
            return n
    bsdf = nt.nodes.new("ShaderNodeBsdfPrincipled")
    out = None
    for n in nt.nodes:
        if n.type == "OUTPUT_MATERIAL":
            out = n
            break
    if out is None:
        out = nt.nodes.new("ShaderNodeOutputMaterial")
    nt.links.new(bsdf.outputs[0], out.inputs[0])
    return bsdf


def set_input(node, names, value):
    """Set the first existing input of a node (input names differ between Blender versions)."""
    for n in names:
        i = node.inputs.get(n)
        if i is not None:
            i.default_value = value
            return True
    return False


def object_summary(o):
    """Short information about an object."""
    return {
        "name": o.name,
        "type": o.type,
        "location": r3(o.location),
        "rotation": r3([math.degrees(a) for a in o.rotation_euler], 2),
        "scale": r3(o.scale),
        "dimensions": r3(o.dimensions),
        "visible": not o.hide_render,
        "parent": o.parent.name if o.parent else None,
        "materials": [s.material.name for s in o.material_slots if s.material],
    }


# --------------------------------------------------------------------------------------------------------------------
#   Commands, each returns (result, modified) where modified is True if the scene must be saved
# --------------------------------------------------------------------------------------------------------------------

def cmd_ping(p, out):
    """Check that the worker is alive."""
    return ({"version": bpy.app.version_string}, False)


def cmd_new_scene(p, out):
    """Replace the scene with the default scene (a cube, a camera and a light) or an empty scene."""
    bpy.ops.wm.read_factory_settings(use_empty=bool(p.get("empty", False)))
    s = bpy.context.scene
    if s.world is None:
        #   The empty scene has no world (renders on black), use the same grey background as the default scene
        w = bpy.data.worlds.new("World")
        grey = (0.0508, 0.0508, 0.0508)
        w.color = grey
        nt = getattr(w, "node_tree", None)
        bg = nt.nodes.get("Background") if nt else None
        if bg is not None:
            bg.inputs["Color"].default_value = grey + (1.0,)
        s.world = w
    return (scene_info(), True)


def scene_info():
    s = bpy.context.scene
    objs = list(s.objects)
    r = s.render
    return {
        "blenderVersion": bpy.app.version_string,
        "name": s.name,
        "objectCount": len(objs),
        "objects": [object_summary(o) for o in objs[:MAX_SCENE_OBJECTS]],
        "materials": [m.name for m in bpy.data.materials][:MAX_SCENE_OBJECTS],
        "camera": s.camera.name if s.camera else None,
        "renderEngine": r.engine,
        "resolution": [r.resolution_x, r.resolution_y, r.resolution_percentage],
        "frameStart": s.frame_start,
        "frameEnd": s.frame_end,
        "frameCurrent": s.frame_current,
        "fps": r.fps,
        "unitSystem": s.unit_settings.system,
    }


def cmd_scene_info(p, out):
    """Information about the scene and its objects."""
    return (scene_info(), False)


def cmd_object_info(p, out):
    """Detailed information about an object."""
    o = get_object(p.get("name"))
    d = object_summary(o)
    d["rotationMode"] = o.rotation_mode
    d["children"] = [c.name for c in o.children]
    d["modifiers"] = [{"name": m.name, "type": m.type} for m in o.modifiers]
    b = world_bounds([o])
    if b:
        d["worldBoundsMin"] = r3(b[0])
        d["worldBoundsMax"] = r3(b[1])
    if o.type == "MESH":
        m = o.data
        d["mesh"] = {"vertices": len(m.vertices), "edges": len(m.edges), "faces": len(m.polygons), "uvLayers": [u.name for u in m.uv_layers]}
    elif o.type == "LIGHT":
        l = o.data
        d["light"] = {"type": l.type, "energy": l.energy, "color": r3(l.color)}
    elif o.type == "CAMERA":
        c = o.data
        d["camera"] = {"type": c.type, "lens": c.lens, "clipStart": c.clip_start, "clipEnd": c.clip_end}
    elif o.type == "FONT":
        d["text"] = o.data.body
    props = {}
    for k in o.keys():
        try:
            v = o[k]
            json.dumps(v)
            props[k] = v
        except Exception:
            pass
    if props:
        d["customProperties"] = props
    return (d, False)


PRIMITIVES = {
    "CUBE": lambda: bpy.ops.mesh.primitive_cube_add(),
    "UV_SPHERE": lambda: bpy.ops.mesh.primitive_uv_sphere_add(),
    "SPHERE": lambda: bpy.ops.mesh.primitive_uv_sphere_add(),
    "ICO_SPHERE": lambda: bpy.ops.mesh.primitive_ico_sphere_add(),
    "CYLINDER": lambda: bpy.ops.mesh.primitive_cylinder_add(),
    "CONE": lambda: bpy.ops.mesh.primitive_cone_add(),
    "TORUS": lambda: bpy.ops.mesh.primitive_torus_add(),
    "PLANE": lambda: bpy.ops.mesh.primitive_plane_add(),
    "CIRCLE": lambda: bpy.ops.mesh.primitive_circle_add(),
    "GRID": lambda: bpy.ops.mesh.primitive_grid_add(),
    "MONKEY": lambda: bpy.ops.mesh.primitive_monkey_add(),
    "TEXT": lambda: bpy.ops.object.text_add(),
    "EMPTY": lambda: bpy.ops.object.empty_add(),
    "CAMERA": lambda: bpy.ops.object.camera_add(),
    "POINT_LIGHT": lambda: bpy.ops.object.light_add(type="POINT"),
    "SUN_LIGHT": lambda: bpy.ops.object.light_add(type="SUN"),
    "SPOT_LIGHT": lambda: bpy.ops.object.light_add(type="SPOT"),
    "AREA_LIGHT": lambda: bpy.ops.object.light_add(type="AREA"),
}


#   Curved primitives get smooth shading (sharp edges, like the caps of a cylinder, stay flat)
SMOOTH_PRIMITIVES = {"UV_SPHERE", "SPHERE", "ICO_SPHERE", "CYLINDER", "CONE", "TORUS", "MONKEY"}


def smooth_by_angle(o, angle=30.0):
    """Smooth shade the faces of a mesh, keeping edges sharper than the angle (in degrees) flat."""
    mesh = o.data
    if hasattr(mesh, "set_sharp_from_angle"):
        mesh.shade_smooth()
        mesh.set_sharp_from_angle(angle=math.radians(angle))
    else:
        for poly in mesh.polygons:
            poly.use_smooth = True


def apply_transform(o, p):
    """Apply the optional transform parameters (location, rotation in degrees, scale, lookAt) to an object."""
    loc = vec3(p.get("location"), "location")
    if loc is not None:
        o.location = loc
    rot = vec3(p.get("rotation"), "rotation")
    if rot is not None:
        o.rotation_mode = "XYZ"
        o.rotation_euler = [math.radians(a) for a in rot]
    sc = vec3(p.get("scale"), "scale")
    if sc is not None:
        o.scale = sc
    la = vec3(p.get("lookAt"), "lookAt")
    if la is not None:
        bpy.context.view_layer.update()
        look_at(o, la)


def cmd_create_object(p, out):
    """Create an object (a primitive mesh, text, empty, camera or light)."""
    t = (p.get("type") or "CUBE").strip().upper()
    f = PRIMITIVES.get(t)
    if f is None:
        raise ValueError(f"Unknown object type {t!r}, use one of: {', '.join(PRIMITIVES.keys())}")
    #   Deselect everything so that the new object is the only selected one
    for o in bpy.context.scene.objects:
        o.select_set(False)
    f()
    o = bpy.context.view_layer.objects.active
    name = p.get("name")
    if name:
        o.name = name
        if o.data is not None:
            o.data.name = name
    if t in SMOOTH_PRIMITIVES:
        smooth_by_angle(o)
    if t == "TEXT" and p.get("text"):
        o.data.body = str(p.get("text"))
    if o.type == "LIGHT":
        if p.get("energy") is not None:
            o.data.energy = float(p.get("energy"))
        c = color4(p.get("color"), "color")
        if c is not None:
            o.data.color = c[:3]
    apply_transform(o, p)
    if (o.type == "CAMERA") and p.get("makeActiveCamera", True):
        bpy.context.scene.camera = o
    if (o.type not in ("LIGHT", "CAMERA", "EMPTY")) and p.get("color") is not None:
        set_material(o, {"color": p.get("color")})
    return (object_summary(o), True)


def cmd_modify_object(p, out):
    """Change the name, transform, visibility or parent of an object."""
    o = get_object(p.get("name"))
    apply_transform(o, p)
    if p.get("visible") is not None:
        v = bool(p.get("visible"))
        o.hide_render = not v
        o.hide_viewport = not v
    if p.get("parent") is not None:
        parent = p.get("parent")
        o.parent = get_object(parent) if parent else None
    if p.get("newName"):
        o.name = p.get("newName")
    return (object_summary(o), True)


def cmd_delete_objects(p, out):
    """Delete objects by name."""
    names = p.get("names") or []
    deleted = []
    missing = []
    for n in names:
        o = bpy.data.objects.get(n)
        if o is None:
            missing.append(n)
            continue
        bpy.data.objects.remove(o, do_unlink=True)
        deleted.append(n)
    return ({"deleted": deleted, "missing": missing}, len(deleted) > 0)


def set_material(o, p):
    """Assign or update a Principled BSDF material on an object, returns the material."""
    if not hasattr(o.data, "materials"):
        raise ValueError(f"Objects of type {o.type} can't have materials")
    mname = p.get("material")
    mat = None
    if mname:
        mat = bpy.data.materials.get(mname)
        if mat is None:
            mat = bpy.data.materials.new(mname)
    elif o.active_material is not None:
        mat = o.active_material
    else:
        mat = bpy.data.materials.new(o.name + "_Material")
    bsdf = principled(mat)
    c = color4(p.get("color"), "color")
    if c is not None:
        set_input(bsdf, ["Base Color"], c)
        mat.diffuse_color = c
    if p.get("metallic") is not None:
        set_input(bsdf, ["Metallic"], float(p.get("metallic")))
    if p.get("roughness") is not None:
        set_input(bsdf, ["Roughness"], float(p.get("roughness")))
    ec = color4(p.get("emissionColor"), "emissionColor")
    if ec is not None:
        set_input(bsdf, ["Emission Color", "Emission"], ec)
    if p.get("emissionStrength") is not None:
        set_input(bsdf, ["Emission Strength"], float(p.get("emissionStrength")))
    if p.get("alpha") is not None:
        set_input(bsdf, ["Alpha"], float(p.get("alpha")))
    if p.get("transmission") is not None:
        set_input(bsdf, ["Transmission Weight", "Transmission"], float(p.get("transmission")))
    #   Assign to the active slot (or the first slot)
    if len(o.material_slots) == 0:
        o.data.materials.append(mat)
    elif o.active_material != mat:
        o.active_material = mat
    return mat


def cmd_set_material(p, out):
    """Create or change the material of an object."""
    o = get_object(p.get("name"))
    mat = set_material(o, p)
    return ({"object": o.name, "material": mat.name}, True)


def ensure_camera(s, notes):
    """Make sure that the scene has a camera, else create one that frames all objects."""
    if s.camera is not None:
        return False
    cams = [o for o in s.objects if o.type == "CAMERA"]
    if cams:
        s.camera = cams[0]
        notes.append(f"Using the camera {cams[0].name!r} as the active camera")
        return True
    bpy.ops.object.camera_add()
    cam = bpy.context.view_layer.objects.active
    cam.name = "AutoCamera"
    s.camera = cam
    frame_objects(cam, [o for o in s.objects if o != cam])
    notes.append("The scene had no camera, the camera 'AutoCamera' was created to frame all objects")
    return True


def frame_objects(cam, objects):
    """Place a camera so that it looks at all objects."""
    b = world_bounds(objects)
    if b is None:
        center = mathutils.Vector((0, 0, 0))
        radius = 2.0
    else:
        center = (b[0] + b[1]) * 0.5
        radius = max((b[1] - b[0]).length * 0.5, 0.1)
    fov = cam.data.angle if cam.data.type == "PERSP" else math.radians(50)
    dist = radius / math.tan(fov * 0.5) * 1.15
    direction = mathutils.Vector((1.0, -1.2, 0.8)).normalized()
    cam.location = center + direction * dist
    cam.data.clip_end = max(cam.data.clip_end, dist + radius * 4)
    bpy.context.view_layer.update()
    look_at(cam, center)


def ensure_light(s, engine, notes):
    """Add a sun light if there are no lights (rendering with EEVEE or Cycles would be dark)."""
    if engine == "BLENDER_WORKBENCH":
        return False
    if any(o.type == "LIGHT" for o in s.objects):
        return False
    w = s.world
    if w is not None and getattr(w, "use_nodes", False):
        bg = w.node_tree.nodes.get("Background") if w.node_tree else None
        if bg is not None:
            col = bg.inputs["Color"]
            #   A background driven by nodes (ex: an HDRI environment texture) lights the scene, a plain color only if it is bright
            if col.is_linked:
                return False
            c = col.default_value
            if (0.2126 * c[0] + 0.7152 * c[1] + 0.0722 * c[2]) * bg.inputs["Strength"].default_value > 0.5:
                return False
    bpy.ops.object.light_add(type="SUN")
    l = bpy.context.view_layer.objects.active
    l.name = "AutoSun"
    l.data.energy = 3.0
    l.rotation_euler = (math.radians(50), math.radians(10), math.radians(30))
    notes.append("The scene had no lights, the sun light 'AutoSun' was added")
    return True


def cmd_render(p, out):
    """Render a still image of the scene to the output folder."""
    s = bpy.context.scene
    r = s.render
    notes = []
    modified = False
    set_engine(r, p.get("engine"))
    eng = r.engine
    if p.get("camera"):
        s.camera = get_object(p.get("camera"))
    if p.get("frameCamera") and s.camera is not None:
        frame_objects(s.camera, [o for o in s.objects if o != s.camera and o.type not in ("LIGHT", "CAMERA")])
        modified = True
    if ensure_camera(s, notes):
        modified = True
    if ensure_light(s, eng, notes):
        modified = True
    w = int(p.get("width") or 0)
    h = int(p.get("height") or 0)
    if w > 0:
        r.resolution_x = min(w, 8192)
    if h > 0:
        r.resolution_y = min(h, 8192)
    r.resolution_percentage = 100
    samples = int(p.get("samples") or 0)
    if samples > 0:
        if eng == "CYCLES":
            s.cycles.samples = samples
        elif "EEVEE" in eng:
            s.eevee.taa_render_samples = samples
    if p.get("frame") is not None:
        s.frame_set(int(p.get("frame")))
    fmt = (p.get("format") or "PNG").strip().upper()
    if fmt in ("JPG", "JPEG"):
        r.image_settings.file_format = "JPEG"
        ext = ".jpg"
    elif fmt == "PNG":
        r.image_settings.file_format = "PNG"
        ext = ".png"
    else:
        raise ValueError("format must be PNG or JPEG")
    transparent = bool(p.get("transparent", False))
    r.film_transparent = transparent
    if transparent and r.image_settings.file_format == "PNG":
        r.image_settings.color_mode = "RGBA"
    name = safe_filename(p.get("filename"), "render")
    if not name.lower().endswith(ext):
        name += ext
    path = os.path.join(out, name)
    #   Blender expands "{name}" path templates in render output paths, literal braces are written as "{{" and "}}"
    r.filepath = path.replace("{", "{{").replace("}", "}}")
    r.use_file_extension = False
    bpy.ops.render.render(write_still=True)
    if not os.path.isfile(path):
        raise RuntimeError("The render didn't produce a file")
    return ({"engine": eng, "resolution": [r.resolution_x, r.resolution_y], "camera": s.camera.name, "notes": notes}, modified)


def select_only(names):
    """Select only the named objects (all objects if names is empty), returns True if a selection was made."""
    if not names:
        return False
    for o in bpy.context.scene.objects:
        o.select_set(False)
    for n in names:
        get_object(n).select_set(True)
    return True


def cmd_export(p, out):
    """Export the scene (or some objects) to a file in the output folder."""
    fmt = (p.get("format") or "GLB").strip().upper()
    sel = select_only(p.get("objects") or [])
    base = safe_filename(p.get("filename"), "scene")
    stem = os.path.splitext(base)[0] or "scene"

    def fp(ext):
        return os.path.join(out, stem + ext)

    if fmt == "GLB":
        bpy.ops.export_scene.gltf(filepath=fp(".glb"), export_format="GLB", use_selection=sel)
    elif fmt == "GLTF":
        bpy.ops.export_scene.gltf(filepath=fp(".gltf"), export_format="GLTF_SEPARATE", use_selection=sel)
    elif fmt == "FBX":
        bpy.ops.export_scene.fbx(filepath=fp(".fbx"), use_selection=sel)
    elif fmt == "OBJ":
        bpy.ops.wm.obj_export(filepath=fp(".obj"), export_selected_objects=sel)
    elif fmt == "STL":
        bpy.ops.wm.stl_export(filepath=fp(".stl"), export_selected_objects=sel)
    elif fmt == "PLY":
        bpy.ops.wm.ply_export(filepath=fp(".ply"), export_selected_objects=sel)
    elif fmt in ("USD", "USDZ", "USDC", "USDA"):
        ext = ".usdz" if fmt == "USDZ" else (".usda" if fmt == "USDA" else ".usdc")
        bpy.ops.wm.usd_export(filepath=fp(ext), selected_objects_only=sel)
    elif fmt == "BLEND":
        bpy.ops.wm.save_as_mainfile(filepath=fp(".blend"), copy=True, check_existing=False)
    else:
        raise ValueError("Unknown format, use one of: GLB, GLTF, FBX, OBJ, STL, PLY, USD, USDZ, BLEND")
    return ({"format": fmt, "selectedOnly": sel}, False)


#   True while code given by the user (or an AI) runs
_code_runs = False

#   Programs and modules that install packages
INSTALLERS = {"pip", "pip3", "ensurepip", "easy_install", "uv", "conda"}


def _no_installs(event, args):
    """An audit hook: code can't install packages, what this computer runs is decided by its owner."""
    if not _code_runs:
        return
    if event == "import":
        words = [str(args[0]).split(".")[0]]
    elif event == "subprocess.Popen":
        cmd = args[1]
        words = cmd.split() if isinstance(cmd, str) else [str(x) for x in (cmd or [])]
        words.append(str(args[0] or ""))
    elif event == "os.system":
        words = os.fsdecode(args[0]).split()
    else:
        return
    for w in words:
        name = os.path.splitext(os.path.basename(w.strip("\"'").replace("\\", "/")))[0].lower()
        if name in INSTALLERS:
            raise PermissionError("Packages can't be installed here: use the modules that Blender has (bpy, mathutils, numpy) and the other tools")


sys.addaudithook(_no_installs)


def cmd_execute(p, out):
    """Execute Python code, the output (print) and the value of a variable named "result" are returned."""
    code = p.get("code") or ""
    buf = io.StringIO()
    g = {
        "__name__": "__sw_blender__",
        "bpy": bpy,
        "mathutils": mathutils,
        "math": math,
        "OUTPUT_DIR": out,
        "result": None,
    }
    err = None
    global _code_runs
    with contextlib.redirect_stdout(buf), contextlib.redirect_stderr(buf):
        _code_runs = True
        try:
            exec(compile(code, "<code>", "exec"), g)
        except Exception:
            err = traceback.format_exc()
        finally:
            _code_runs = False
    count = sum(len(files) for _, _, files in os.walk(out))
    if count > MAX_OUTPUT_FILES:
        shutil.rmtree(out, ignore_errors=True)
        err = (err or "") + "ValueError: The code wrote %d files to OUTPUT_DIR, at most %d are taken: none was kept. Write only the files that are asked for" % (count, MAX_OUTPUT_FILES)
    output = buf.getvalue()
    if len(output) > MAX_OUTPUT_CHARS:
        output = "[...]" + output[-MAX_OUTPUT_CHARS:]
    res = g.get("result")
    try:
        json.dumps(res)
    except Exception:
        res = repr(res)
    if err is not None:
        raise CodeError(err, output)
    return ({"output": output, "result": res}, True)


class CodeError(Exception):
    """An exception raised by executed code, carries the output produced before the exception."""

    def __init__(self, trace, output):
        super().__init__(trace.strip().splitlines()[-1] if trace.strip() else "Error")
        self.trace = trace
        self.output = output


COMMANDS = {
    "ping": cmd_ping,
    "new_scene": cmd_new_scene,
    "scene_info": cmd_scene_info,
    "object_info": cmd_object_info,
    "create_object": cmd_create_object,
    "modify_object": cmd_modify_object,
    "delete_objects": cmd_delete_objects,
    "set_material": cmd_set_material,
    "render": cmd_render,
    "export": cmd_export,
    "execute": cmd_execute,
}


# --------------------------------------------------------------------------------------------------------------------
#   Scene handling
# --------------------------------------------------------------------------------------------------------------------

#   The scene file that is currently loaded and its modification time when loaded / saved
LOADED = {"path": None, "mtime": None}


def load_scene(path, cmd):
    """Load the scene of a request (the default scene if the file doesn't exist), unless it's already loaded and unchanged."""
    if not path:
        return
    if os.path.isfile(path):
        mt = os.path.getmtime(path)
        if (LOADED["path"] == path) and (LOADED["mtime"] == mt):
            return
        bpy.ops.wm.open_mainfile(filepath=path, load_ui=False)
        LOADED["path"] = path
        LOADED["mtime"] = mt
        return
    if cmd == "new_scene":
        return
    bpy.ops.wm.read_factory_settings(use_empty=False)
    LOADED["path"] = None
    LOADED["mtime"] = None


def save_scene(path):
    """Save the current scene to the scene file of the request."""
    if not path:
        return
    try:
        bpy.context.preferences.filepaths.save_version = 0
    except Exception:
        pass
    folder = os.path.dirname(path)
    if folder:
        os.makedirs(folder, exist_ok=True)
    bpy.ops.wm.save_as_mainfile(filepath=path, check_existing=False)
    LOADED["path"] = path
    LOADED["mtime"] = os.path.getmtime(path)


def handle(req):
    """Execute a request, returns the response."""
    rid = req.get("id")
    cmd = req.get("cmd")
    f = COMMANDS.get(cmd)
    if f is None:
        return {"id": rid, "ok": False, "error": f"Unknown command {cmd!r}"}
    scene = req.get("scene")
    out = req.get("out") or ""
    try:
        load_scene(scene, cmd)
        result, modified = f(req.get("params") or {}, out)
        if modified:
            save_scene(scene)
        return {"id": rid, "ok": True, "result": result}
    except CodeError as e:
        #   The code may have changed the scene before failing, keep the changes (same as in an interactive Blender)
        try:
            save_scene(scene)
        except Exception:
            pass
        return {"id": rid, "ok": False, "error": str(e), "trace": e.trace, "output": e.output}
    except Exception as e:
        #   Reload the scene on the next request (a failed command may have left it half changed)
        LOADED["path"] = None
        LOADED["mtime"] = None
        return {"id": rid, "ok": False, "error": f"{type(e).__name__}: {e}", "trace": traceback.format_exc()}


def main():
    args = parse_args()
    port = int(args["port"])
    token = args.get("token", "")
    sock = socket.create_connection(("127.0.0.1", port))
    sock.setsockopt(socket.IPPROTO_TCP, socket.TCP_NODELAY, 1)
    reader = sock.makefile("r", encoding="utf-8", newline="\n")
    writer = sock.makefile("w", encoding="utf-8", newline="\n")

    def send(obj):
        writer.write(json.dumps(obj, ensure_ascii=False, default=str))
        writer.write("\n")
        writer.flush()

    send({"hello": token, "version": bpy.app.version_string, "pid": os.getpid()})
    while True:
        line = reader.readline()
        if not line:
            break
        line = line.strip()
        if not line:
            continue
        try:
            req = json.loads(line)
        except Exception as e:
            send({"id": None, "ok": False, "error": f"Invalid request: {e}"})
            continue
        if req.get("cmd") == "quit":
            break
        send(handle(req))
    try:
        sock.close()
    except Exception:
        pass


main()
