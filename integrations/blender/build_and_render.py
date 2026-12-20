"""
ChiralPacker -> Blender 4.x / 5.x automated scene builder & per-clip SMD animation renderer.

Usage (normally invoked via render_bundle.py):
  blender --background --python integrations/blender/build_and_render.py -- --bundle out/bb_pod
  blender --background existing.blend --python integrations/blender/build_and_render.py -- --bundle out/bb_pod --reuse-scene
"""

from __future__ import annotations

import argparse
import json
import math
import os
import re
import sys
from pathlib import Path
from typing import Any

import addon_utils
import bpy
from mathutils import Vector


# ============================================================
# CLI argument parsing (after Blender's `--`)
# ============================================================

def parse_args() -> argparse.Namespace:
    argv = sys.argv
    if "--" in argv:
        argv = argv[argv.index("--") + 1:]
    else:
        argv = []

    p = argparse.ArgumentParser(description="Build textured Blender scene from ChiralPacker bundle and render SMD animations.")
    p.add_argument("--bundle", required=True, help="Path to ChiralPacker exported bundle directory (contains model/, materials/, textures/, animations/).")
    p.add_argument("--cast", default=None, help="Explicit .cast model path (defaults to first model/*.cast in bundle).")
    p.add_argument("--out-dir", default=None, help="Output directory for .blend, clips, and manifest (defaults to <bundle>/blender).")
    p.add_argument("--reuse-scene", action="store_true", help="Keep currently opened .blend scene (skip .cast import, material build, camera/light setup).")
    p.add_argument("--build-only", action="store_true", help="Only build and save the .blend project without rendering animations.")
    p.add_argument("--res", default="1280x720", help="Render resolution WxH (default: 1280x720).")
    p.add_argument("--fps", type=int, default=30, help="Render FPS (default: 30).")
    p.add_argument("--samples", type=int, default=4, help="EEVEE TAA render samples (default: 4).")
    p.add_argument("--frame-step", type=int, default=0, help="Frame step (0 = auto: 2 for >=50fps source clips rendered at <=35fps, else 1).")
    p.add_argument("--no-shadows", action="store_true", help="Disable EEVEE shadows for extra render speed.")
    p.add_argument("--show-untextured", action="store_true", help="Keep untextured/helper white-card meshes visible (hidden by default).")
    p.add_argument("--cam-azimuth", type=float, default=32.0, help="Camera horizontal azimuth angle in degrees (default: 32).")
    p.add_argument("--cam-elevation", type=float, default=18.0, help="Camera elevation angle in degrees (default: 18).")
    p.add_argument("--cam-distance-scale", type=float, default=1.0, help="Multiplier on auto-fitted camera distance (default: 1.0, targets ~70%% frame fill).")
    p.add_argument("--lens", type=float, default=50.0, help="Camera focal length in mm (default: 50).")
    p.add_argument("--no-orbit", action="store_true", help="Disable camera Z-axis turntable orbit during animation renders.")
    p.add_argument("--orbit-min-dps", type=float, default=18.0, help="Minimum camera Z-orbit speed in deg/sec (default: 18).")
    p.add_argument("--orbit-max-dps", type=float, default=45.0, help="Maximum camera Z-orbit speed in deg/sec for short clips (default: 45).")
    p.add_argument("--max-clips", type=int, default=0, help="Optional cap on number of animation clips to render (0 = all).")
    p.add_argument("--filter", default="", help="Optional case-insensitive substring filter on SMD filenames.")
    p.add_argument("--skip-existing", action="store_true", help="Skip clips whose rendered .mkv already exists.")
    p.add_argument("--shard-index", type=int, default=0, help="Zero-based worker shard index for parallel rendering.")
    p.add_argument("--shard-count", type=int, default=1, help="Total worker shard count for parallel rendering.")
    p.add_argument("--manifest-out", default=None, help="Optional explicit manifest JSON path (used by multi-worker sharding).")
    return p.parse_args(argv)


# ============================================================
# Addon helpers
# ============================================================

def ensure_addon(op_paths: tuple[str, ...], keywords: tuple[str, ...], friendly_name: str) -> bool:
    for op_path in op_paths:
        try:
            op = bpy.ops
            for part in op_path.split("."):
                op = getattr(op, part)
            if hasattr(op, "get_rna_type"):
                op.get_rna_type()
            return True
        except Exception:
            pass

    for mod in addon_utils.modules():
        name = mod.__name__
        bl_info = getattr(mod, "bl_info", {}) or {}
        title = str(bl_info.get("name", ""))
        hay = (name + " " + title).lower()
        if any(k in hay for k in keywords):
            try:
                addon_utils.enable(name, default_set=False, persistent=False)
                print(f"[INFO] Enabled addon '{name}' ({title})")
                return True
            except Exception as exc:
                print(f"[WARN] Failed enabling addon '{name}': {exc}")

    print(f"[ERROR] Could not find or enable Blender addon: {friendly_name}")
    return False


def clear_scene() -> None:
    """Clear objects and orphan data blocks without resetting registered addons."""
    for obj in list(bpy.data.objects):
        bpy.data.objects.remove(obj, do_unlink=True)
    for col in (bpy.data.meshes, bpy.data.armatures, bpy.data.cameras, bpy.data.lights, bpy.data.materials, bpy.data.actions):
        for item in list(col):
            if item.users == 0:
                col.remove(item)


# ============================================================
# Cast import & PBR material builder
# ============================================================

def find_cast_file(bundle_dir: Path, explicit_cast: str | None) -> Path:
    if explicit_cast:
        p = Path(explicit_cast).resolve()
        if not p.exists():
            raise FileNotFoundError(f"Cast file not found: {p}")
        return p
    model_dir = bundle_dir / "model"
    casts = sorted(model_dir.glob("*.cast")) if model_dir.exists() else []
    if not casts:
        raise FileNotFoundError(f"No .cast model found in {model_dir}")
    return casts[0]


def import_cast(cast_path: Path) -> None:
    if not ensure_addon(("import_scene.cast",), ("io_scene_cast", "cast"), "io_scene_cast"):
        raise RuntimeError("io_scene_cast addon is required to import .cast models.")
    print(f"[Step 1] Importing Cast model: {cast_path}")
    bpy.ops.import_scene.cast(filepath=str(cast_path))
    meshes = [o for o in bpy.data.objects if o.type == "MESH"]
    arms = [o for o in bpy.data.objects if o.type == "ARMATURE"]
    print(f"  Imported {len(meshes)} mesh(es), {len(arms)} armature(s), {len(bpy.data.materials)} material(s).")


def load_image_cached(path: Path, colorspace: str, cache: dict[tuple[str, str], bpy.types.Image]) -> bpy.types.Image | None:
    if not path.exists():
        return None
    key = (str(path.resolve()).lower(), colorspace)
    if key in cache:
        return cache[key]
    img = bpy.data.images.load(str(path.resolve()), check_existing=True)
    try:
        img.colorspace_settings.name = colorspace
    except Exception:
        pass
    cache[key] = img
    return img


def get_bsdf_input(bsdf: bpy.types.Node, *names: str) -> bpy.types.NodeSocket | None:
    for n in names:
        sock = bsdf.inputs.get(n)
        if sock is not None:
            return sock
    return None


def is_placeholder_texture_path(rel_path: str | None) -> bool:
    if not rel_path:
        return True
    name = Path(rel_path).name.lower()
    return "placeholder" in name


def resolve_slot_path(bundle_dir: Path, rel_path: str | None) -> Path | None:
    if not rel_path or is_placeholder_texture_path(rel_path):
        return None
    p = (bundle_dir / rel_path).resolve()
    return p if p.exists() else None


def normalize_mat_key(name: str) -> str:
    # Strip Blender numeric suffixes like ".001"
    s = re.sub(r"\.\d{3}$", "", name.strip())
    return s.lower()


def setup_materials_from_json(bundle_dir: Path) -> int:
    mat_json = bundle_dir / "materials" / "materials.json"
    if not mat_json.exists():
        print(f"[WARN] materials.json not found at {mat_json}; keeping imported Cast materials as-is.")
        return 0

    data = json.loads(mat_json.read_text(encoding="utf-8"))
    mat_records = data.get("materials", [])
    packed_size_by_id: dict[str, int] = {}
    packed_size_by_png: dict[str, int] = {}
    for pt in data.get("packed_textures", []):
        w = int(pt.get("width") or 0)
        h = int(pt.get("height") or 0)
        dim = max(w, h)
        if pt.get("object_id"):
            packed_size_by_id[pt["object_id"]] = dim
        if pt.get("png_path"):
            packed_size_by_png[pt["png_path"]] = dim
    for ut in data.get("unpacked_textures", []):
        w = int(ut.get("width") or 0)
        h = int(ut.get("height") or 0)
        dim = max(w, h)
        if ut.get("png_path"):
            packed_size_by_png[ut["png_path"]] = max(packed_size_by_png.get(ut["png_path"], 0), dim)

    by_exact: dict[str, dict[str, Any]] = {}
    by_norm: dict[str, dict[str, Any]] = {}
    for rec in mat_records:
        name = rec.get("name") or ""
        if not name:
            continue
        by_exact[name] = rec
        by_norm[normalize_mat_key(name)] = rec

    img_cache: dict[tuple[str, str], bpy.types.Image] = {}
    updated = 0

    for mat in bpy.data.materials:
        rec = by_exact.get(mat.name) or by_norm.get(normalize_mat_key(mat.name))
        if rec is None:
            continue

        pbr = dict(rec.get("pbr_slots") or {})
        const_slots = rec.get("constant_slots") or {}
        # Fallback / upgrade: if Color is missing or only a tiny <=16px constant dummy texture
        # (e.g. 4x4 white ts_*_Color.png), prefer the highest-res non-placeholder sRGB TextureBinding.
        cur_color = pbr.get("Color")
        cur_color_dim = packed_size_by_png.get(cur_color, 0) if cur_color else 0
        need_better_color = (not cur_color) or is_placeholder_texture_path(cur_color) or (0 < cur_color_dim <= 16) or ("Color" in const_slots)
        best_srgb_path = None
        best_srgb_dim = cur_color_dim if not need_better_color else 16
        for slot in rec.get("texture_slots") or []:
            sp = slot.get("png_path")
            if not sp or is_placeholder_texture_path(sp):
                continue
            name_low = Path(sp).name.lower()
            sdim = packed_size_by_id.get(slot.get("texture_object_id") or "", packed_size_by_png.get(sp, 0))
            if need_better_color and str(slot.get("color_space", "")).lower() == "srgb" and not slot.get("is_normal_map"):
                if not name_low.startswith("cm_") and sdim > best_srgb_dim:
                    best_srgb_dim = sdim
                    best_srgb_path = sp
            elif "Normal" not in pbr and slot.get("is_normal_map"):
                pbr["Normal"] = sp
        if best_srgb_path:
            pbr["Color"] = best_srgb_path
        if not pbr and not const_slots:
            continue

        if not mat.use_nodes:
            mat.use_nodes = True
        nt = mat.node_tree
        nt.nodes.clear()

        out_node = nt.nodes.new("ShaderNodeOutputMaterial")
        out_node.location = (520, 0)

        bsdf = nt.nodes.new("ShaderNodeBsdfPrincipled")
        bsdf.location = (180, 0)
        nt.links.new(bsdf.outputs["BSDF"], out_node.inputs["Surface"])

        def add_tex_node(slot_key: str, colorspace: str, loc: tuple[int, int]) -> bpy.types.Node | None:
            rel = pbr.get(slot_key)
            p = resolve_slot_path(bundle_dir, rel)
            if p is None:
                return None
            img = load_image_cached(p, colorspace, img_cache)
            if img is None:
                return None
            node = nt.nodes.new("ShaderNodeTexImage")
            node.image = img
            node.location = loc
            node.label = slot_key
            return node

        # --- Base Color + optional AO multiply ---
        color_node = add_tex_node("Color", "sRGB", (-480, 320))
        ao_node = add_tex_node("AO", "Non-Color", (-480, 40))
        base_sock = get_bsdf_input(bsdf, "Base Color")
        if base_sock is not None:
            if color_node and ao_node:
                mix = nt.nodes.new("ShaderNodeMix")
                mix.data_type = "RGBA"
                mix.blend_type = "MULTIPLY"
                mix.inputs["Factor"].default_value = 0.65
                mix.location = (-140, 220)
                nt.links.new(color_node.outputs["Color"], mix.inputs["A"])
                nt.links.new(ao_node.outputs["Color"], mix.inputs["B"])
                nt.links.new(mix.outputs["Result"], base_sock)
            elif color_node:
                nt.links.new(color_node.outputs["Color"], base_sock)
            elif "Color" in const_slots and len(const_slots["Color"]) >= 3:
                c = const_slots["Color"]
                base_sock.default_value = (c[0] / 255.0, c[1] / 255.0, c[2] / 255.0, 1.0)

        # --- Roughness ---
        rgh_node = add_tex_node("Roughness", "Non-Color", (-480, -220))
        rgh_sock = get_bsdf_input(bsdf, "Roughness")
        if rgh_sock is not None:
            if rgh_node:
                nt.links.new(rgh_node.outputs["Color"], rgh_sock)
            elif "Roughness" in const_slots and len(const_slots["Roughness"]) >= 1:
                rgh_sock.default_value = const_slots["Roughness"][0] / 255.0

        # --- Reflectance -> Specular IOR Level ---
        rfl_node = add_tex_node("Reflectance", "Non-Color", (-480, -480))
        spec_sock = get_bsdf_input(bsdf, "Specular IOR Level", "Specular")
        if spec_sock is not None and rfl_node:
            nt.links.new(rfl_node.outputs["Color"], spec_sock)

        # --- Normal (ChiralPacker PNG already has reconstructed unit Z) ---
        nrm_node = add_tex_node("Normal", "Non-Color", (-480, -760))
        nrm_sock = get_bsdf_input(bsdf, "Normal")
        if nrm_node and nrm_sock is not None:
            nmap = nt.nodes.new("ShaderNodeNormalMap")
            nmap.location = (-140, -720)
            nmap.inputs["Strength"].default_value = 1.0
            nt.links.new(nrm_node.outputs["Color"], nmap.inputs["Color"])
            nt.links.new(nmap.outputs["Normal"], nrm_sock)

        # --- Alpha ---
        alp_node = add_tex_node("Alpha", "Non-Color", (-480, -1040))
        alp_sock = get_bsdf_input(bsdf, "Alpha")
        if alp_node and alp_sock is not None:
            nt.links.new(alp_node.outputs["Color"], alp_sock)
            if hasattr(mat, "blend_method"):
                try:
                    mat.blend_method = "HASHED"
                except Exception:
                    pass

        # --- Emission / Incandescence ---
        emi_node = add_tex_node("Incandescence", "sRGB", (-480, -1320)) or add_tex_node("Emissive", "sRGB", (-480, -1320))
        emi_sock = get_bsdf_input(bsdf, "Emission Color", "Emission")
        if emi_node and emi_sock is not None:
            nt.links.new(emi_node.outputs["Color"], emi_sock)
            emi_str = get_bsdf_input(bsdf, "Emission Strength")
            if emi_str is not None:
                emi_str.default_value = 1.5

        updated += 1

    print(f"[Step 2] Built PBR shader nodes for {updated}/{len(bpy.data.materials)} material(s) from materials.json.")
    return updated


# ============================================================
# Auto bounding-box camera & studio lighting
# ============================================================

def hide_untextured_helper_meshes() -> int:
    """
    Hide meshes whose materials have no image texture nodes (typically Decima shadow/depth proxies,
    PackedColorMask=0 occluders, or HLSL-only VFX/tar cards). Safety guard: skip if no textured mesh exists.
    """
    meshes = [o for o in bpy.data.objects if o.type == "MESH"]
    if not meshes:
        return 0

    def mat_has_image(mat: bpy.types.Material | None) -> bool:
        if mat is None or not mat.node_tree:
            return False
        return any(n.type == "TEX_IMAGE" and n.image is not None for n in mat.node_tree.nodes)

    textured_meshes = []
    untextured_meshes = []
    for m in meshes:
        mats = [s.material for s in m.material_slots if s.material is not None]
        if any(mat_has_image(mt) for mt in mats):
            textured_meshes.append(m)
        else:
            untextured_meshes.append(m)

    if not textured_meshes or not untextured_meshes:
        return 0

    for m in untextured_meshes:
        m.hide_viewport = True
        m.hide_render = True
        try:
            m.hide_set(True)
        except Exception:
            pass
    print(f"[Step 2.5] Auto-hid {len(untextured_meshes)}/{len(meshes)} untextured helper/FX mesh(es) (pass --show-untextured to keep visible).")
    return len(untextured_meshes)


def compute_mesh_bounds() -> tuple[Vector, Vector, Vector, float, list[Vector]]:
    bpy.context.view_layer.update()
    sampled_verts: list[Vector] = []
    for obj in bpy.data.objects:
        if obj.type != "MESH" or obj.hide_render or obj.hide_viewport or obj.hide_get():
            continue
        verts = obj.data.vertices
        n = len(verts)
        if n == 0:
            continue
        # Sample proportionally (up to 4000 verts per mesh) so tiny-vertex giant helper/fx planes
        # cannot hijack the bounding box of dense main geometry.
        step = max(1, n // 4000)
        mw = obj.matrix_world
        for i in range(0, n, step):
            sampled_verts.append(mw @ verts[i].co)

    if not sampled_verts:
        fallback = [Vector((-1, -1, 0)), Vector((1, 1, 2))]
        return Vector((-1, -1, 0)), Vector((1, 1, 2)), Vector((0, 0, 1)), 1.5, fallback

    xs = sorted(p.x for p in sampled_verts)
    ys = sorted(p.y for p in sampled_verts)
    zs = sorted(p.z for p in sampled_verts)

    if len(sampled_verts) >= 200:
        lo = int(len(sampled_verts) * 0.01)
        hi = min(len(sampled_verts) - 1, int(len(sampled_verts) * 0.99))
    else:
        lo, hi = 0, len(sampled_verts) - 1

    min_v = Vector((xs[lo], ys[lo], zs[lo]))
    max_v = Vector((xs[hi], ys[hi], zs[hi]))
    center = (min_v + max_v) * 0.5
    radius = max((max_v - min_v).length * 0.5, 0.05)

    # Filter sampled points to the robust box for accurate projected framing
    robust_pts = [
        Vector((x, y, z))
        for x in (min_v.x, max_v.x)
        for y in (min_v.y, max_v.y)
        for z in (min_v.z, max_v.z)
    ]
    return min_v, max_v, center, radius, robust_pts


def setup_world_lights_and_camera(
    azimuth_deg: float,
    elevation_deg: float,
    distance_scale: float,
    lens_mm: float,
    res_w: int,
    res_h: int,
) -> bpy.types.Object:
    scene = bpy.context.scene
    min_v, max_v, center, radius, bound_pts = compute_mesh_bounds()
    size = max_v - min_v
    print(f"[Step 3] Scene bounds: center=({center.x:.3f}, {center.y:.3f}, {center.z:.3f}), size=({size.x:.3f}, {size.y:.3f}, {size.z:.3f}), radius={radius:.3f}")

    # --- World background (neutral dark studio gray) ---
    world = bpy.data.worlds.new("ChiralStudioWorld")
    scene.world = world
    if not world.use_nodes:
        world.use_nodes = True
    bg = world.node_tree.nodes.get("Background")
    if bg is not None:
        bg.inputs["Color"].default_value = (0.045, 0.055, 0.072, 1.0)
        bg.inputs["Strength"].default_value = 0.75

    # --- Pick primary model anchor (Armature preferred, fallback to largest Mesh) ---
    armatures = sorted(
        [o for o in bpy.data.objects if o.type == "ARMATURE"],
        key=lambda o: len(o.data.bones),
        reverse=True,
    )
    meshes = sorted(
        [o for o in bpy.data.objects if o.type == "MESH" and not o.hide_render],
        key=lambda o: len(o.data.vertices),
        reverse=True,
    )
    anchor_obj = armatures[0] if armatures else (meshes[0] if meshes else None)

    # --- Camera & lighting target attached to the model ---
    target = bpy.data.objects.new("CameraTarget", None)
    target.location = center
    scene.collection.objects.link(target)
    if anchor_obj is not None:
        target.parent = anchor_obj
        target.matrix_parent_inverse = anchor_obj.matrix_world.inverted()
        if anchor_obj.type == "ARMATURE" and len(anchor_obj.data.bones) > 0:
            root_bone = next((b for b in anchor_obj.data.bones if b.parent is None), anchor_obj.data.bones[0])
            copy_loc = target.constraints.new(type="COPY_LOCATION")
            copy_loc.target = anchor_obj
            copy_loc.subtarget = root_bone.name
            copy_loc.use_offset = True
            print(f"  Attached CameraTarget to armature '{anchor_obj.name}' (root bone '{root_bone.name}')")
        else:
            print(f"  Attached CameraTarget to model object '{anchor_obj.name}'")

    # --- Orbit rig parented to CameraTarget so camera orbits smoothly around Z while following model ---
    orbit_rig = bpy.data.objects.new("CameraOrbitRig", None)
    orbit_rig.location = center
    orbit_rig.rotation_mode = "XYZ"
    scene.collection.objects.link(orbit_rig)
    orbit_rig.parent = target
    orbit_rig.matrix_parent_inverse = target.matrix_world.inverted()

    # --- Auto-fitted Camera (projected bounding-box framing targeting ~70% viewport fill) ---
    cam_data = bpy.data.cameras.new("PreviewCamera")
    cam_data.lens = lens_mm
    cam_data.sensor_width = 36.0
    fov_h = 2.0 * math.atan(cam_data.sensor_width / (2.0 * cam_data.lens))
    aspect = res_w / max(res_h, 1)
    fov_v = 2.0 * math.atan(math.tan(fov_h * 0.5) / aspect)

    az = math.radians(azimuth_deg)
    el = math.radians(elevation_deg)
    # In Blender Z-up, -Y is front
    cam_dir = Vector((
        math.cos(el) * math.sin(az),
        -math.cos(el) * math.cos(az),
        math.sin(el),
    )).normalized()
    world_up = Vector((0.0, 0.0, 1.0))
    cam_right = world_up.cross(cam_dir)
    if cam_right.length < 1e-5:
        cam_right = Vector((1.0, 0.0, 0.0))
    else:
        cam_right.normalize()
    cam_up = cam_dir.cross(cam_right).normalized()

    # Project all visible mesh bounding points onto camera basis (right, up, forward)
    half_w = max(abs((p - center).dot(cam_right)) for p in bound_pts)
    half_h = max(abs((p - center).dot(cam_up)) for p in bound_pts)
    half_d = max(abs((p - center).dot(cam_dir)) for p in bound_pts)
    target_fill = 0.70  # Target 70% of viewport width/height (always comfortably > 50%)
    dist_h = (half_h / max(target_fill * math.tan(fov_v * 0.5), 1e-4)) + half_d
    dist_w = (half_w / max(target_fill * math.tan(fov_h * 0.5), 1e-4)) + half_d
    dist = max(dist_h, dist_w, radius * 0.5) * distance_scale

    cam_obj = bpy.data.objects.new("PreviewCamera", cam_data)
    cam_obj.location = center + cam_dir * dist
    cam_data.clip_start = max(0.01, radius * 0.01)
    cam_data.clip_end = max(1000.0, dist * 20.0)
    scene.collection.objects.link(cam_obj)
    cam_obj.parent = orbit_rig
    cam_obj.matrix_parent_inverse = orbit_rig.matrix_world.inverted()

    track = cam_obj.constraints.new(type="TRACK_TO")
    track.target = target
    track.track_axis = "TRACK_NEGATIVE_Z"
    track.up_axis = "UP_Y"
    scene.camera = cam_obj

    # --- 3-point studio lighting scaled to model radius and following model target ---
    def add_area_light(name: str, rel_az: float, rel_el: float, energy_base: float, color: tuple[float, float, float], size_scale: float) -> None:
        ldata = bpy.data.lights.new(name, type="AREA")
        # Area light energy scales with distance^2
        l_dist = radius * 3.0
        ldata.energy = energy_base * (l_dist * l_dist)
        ldata.size = max(0.25, radius * size_scale)
        ldata.color = color
        lobj = bpy.data.objects.new(name, ldata)
        a = math.radians(azimuth_deg + rel_az)
        e = math.radians(rel_el)
        ldir = Vector((math.cos(e) * math.sin(a), -math.cos(e) * math.cos(a), math.sin(e))).normalized()
        lobj.location = center + ldir * l_dist
        scene.collection.objects.link(lobj)
        lobj.parent = target
        lobj.matrix_parent_inverse = target.matrix_world.inverted()
        c = lobj.constraints.new(type="TRACK_TO")
        c.target = target
        c.track_axis = "TRACK_NEGATIVE_Z"
        c.up_axis = "UP_Y"

    add_area_light("StudioKeyLight", -35.0, 42.0, 22.0, (1.0, 0.97, 0.92), 1.4)
    add_area_light("StudioFillLight", 55.0, 22.0, 10.0, (0.85, 0.92, 1.0), 2.0)
    add_area_light("StudioRimLight", 165.0, 35.0, 18.0, (0.90, 0.96, 1.0), 1.2)

    print(f"  Camera placed at ({cam_obj.location.x:.3f}, {cam_obj.location.y:.3f}, {cam_obj.location.z:.3f}), dist={dist:.3f}, lens={lens_mm}mm")
    return cam_obj


# ============================================================
# SMD parsing, armature matching & rendering
# ============================================================

def parse_smd_metadata(smd_path: Path) -> tuple[set[str], int, int, bool]:
    """Returns (bone_names, min_frame, max_frame, has_header)."""
    bones: set[str] = set()
    min_f: int | None = None
    max_f: int | None = None
    has_header = False
    section = ""
    try:
        with open(smd_path, "r", encoding="utf-8", errors="ignore") as f:
            for line in f:
                s = line.strip()
                if s.startswith("version ") or s == "nodes":
                    has_header = True
                if s in ("nodes", "skeleton", "triangles"):
                    section = s
                    if s == "skeleton":
                        has_header = True
                    continue
                if s == "end":
                    section = ""
                    continue
                if section == "nodes":
                    m = re.match(r'^\d+\s+"([^"]+)"', s)
                    if m:
                        bones.add(m.group(1))
                elif s.startswith("time "):
                    try:
                        t = int(s.split()[1])
                        min_f = t if min_f is None else min(min_f, t)
                        max_f = t if max_f is None else max(max_f, t)
                    except ValueError:
                        pass
    except Exception:
        pass
    return bones, (min_f if min_f is not None else 0), (max_f if max_f is not None else -1), has_header


def wrap_headerless_smd(smd_path: Path, arm: bpy.types.Object, temp_dir: Path) -> Path:
    """Wrap legacy headerless SMD (starting directly at `time 1`) with a standard Valve SMD nodes/skeleton header."""
    bones = list(arm.data.bones)
    index_by_name = {b.name: i for i, b in enumerate(bones)}
    lines = ["version 1", "nodes"]
    for i, b in enumerate(bones):
        parent_idx = index_by_name.get(b.parent.name, -1) if b.parent else -1
        lines.append(f'  {i} "{b.name}" {parent_idx}')
    lines.append("end")
    lines.append("skeleton")
    raw = smd_path.read_text(encoding="utf-8", errors="ignore")
    out_path = temp_dir / smd_path.name
    out_path.write_text("\n".join(lines) + "\n" + raw, encoding="utf-8")
    return out_path


def pick_best_armature(smd_bones: set[str], armatures: list[bpy.types.Object]) -> bpy.types.Object | None:
    if not armatures:
        return None
    if len(armatures) == 1 or not smd_bones:
        return armatures[0]
    best_arm = armatures[0]
    best_overlap = -1
    for arm in armatures:
        arm_bones = {b.name for b in arm.data.bones}
        overlap = len(arm_bones & smd_bones)
        if overlap > best_overlap:
            best_overlap = overlap
            best_arm = arm
    return best_arm


def reset_armature_pose(arm: bpy.types.Object) -> None:
    if arm.animation_data is not None:
        arm.animation_data.action = None
        arm.animation_data.use_nla = False
    if arm.pose:
        for pb in arm.pose.bones:
            pb.location = (0.0, 0.0, 0.0)
            pb.rotation_quaternion = (1.0, 0.0, 0.0, 0.0)
            pb.rotation_euler = (0.0, 0.0, 0.0)
            pb.scale = (1.0, 1.0, 1.0)


def import_smd_on_armature(arm: bpy.types.Object, smd_path: Path) -> bool:
    for obj in bpy.data.objects:
        obj.select_set(False)
    arm.select_set(True)
    bpy.context.view_layer.objects.active = arm
    try:
        bpy.ops.object.mode_set(mode="OBJECT")
    except Exception:
        pass

    reset_armature_pose(arm)

    for op_path in ("import_scene.smd", "valvesource.import_smd", "import_smd.smd"):
        try:
            op = bpy.ops
            for part in op_path.split("."):
                op = getattr(op, part)
            op(filepath=str(smd_path))
            return True
        except Exception:
            continue
    return False


def set_action_linear_interpolation(action: bpy.types.Action | None) -> None:
    """Set all keyframes in an Action to LINEAR interpolation (compatible with Blender 4.x & 5.x)."""
    if action is None:
        return
    if hasattr(action, "layers"):
        for layer in action.layers:
            for strip in layer.strips:
                for cb in strip.channelbags:
                    for fc in cb.fcurves:
                        for kp in fc.keyframe_points:
                            kp.interpolation = "LINEAR"
    elif hasattr(action, "fcurves"):
        for fc in action.fcurves:
            for kp in fc.keyframe_points:
                kp.interpolation = "LINEAR"


def apply_camera_orbit_for_clip(
    frame_start: int,
    frame_end: int,
    fps: int,
    min_dps: float,
    max_dps: float,
) -> float:
    """
    Keyframes CameraOrbitRig around Z for [frame_start, frame_end].
    Targets one full 360-deg revolution over the clip duration, clamped to [min_dps, max_dps].
    Returns actual angular speed in deg/sec (or 0 if CameraOrbitRig not found).
    """
    rig = bpy.data.objects.get("CameraOrbitRig")
    if rig is None:
        return 0.0

    # Remove previous orbit action to keep clip renders clean
    if rig.animation_data and rig.animation_data.action:
        old_act = rig.animation_data.action
        rig.animation_data.action = None
        try:
            bpy.data.actions.remove(old_act)
        except Exception:
            pass

    rig.rotation_mode = "XYZ"
    frame_span = max(frame_end - frame_start, 1)
    duration_sec = frame_span / max(fps, 1)
    ideal_dps = 360.0 / duration_sec
    effective_max = max(max_dps, min_dps)
    dps = max(min_dps, min(ideal_dps, effective_max))
    total_rad = math.radians(dps * duration_sec)

    rig.rotation_euler = (0.0, 0.0, 0.0)
    rig.keyframe_insert(data_path="rotation_euler", index=2, frame=frame_start)
    rig.rotation_euler = (0.0, 0.0, total_rad)
    rig.keyframe_insert(data_path="rotation_euler", index=2, frame=frame_end)

    if rig.animation_data:
        set_action_linear_interpolation(rig.animation_data.action)
    return dps


def sync_viewport_hidden_to_render() -> int:
    """Mirror viewport-hidden objects/collections (Eye icon / H key) to hide_render for WYSIWYG rendering."""
    synced = 0
    for col in bpy.data.collections:
        if col.hide_viewport and not col.hide_render:
            col.hide_render = True
            synced += 1
    for obj in bpy.data.objects:
        if (obj.hide_viewport or obj.hide_get()) and not obj.hide_render:
            obj.hide_render = True
            synced += 1
    if synced > 0:
        print(f"[INFO] Synced {synced} viewport-hidden object(s)/collection(s) to hide_render=True.")
    return synced


def configure_render_settings(res_w: int, res_h: int, fps: int, samples: int, no_shadows: bool = False) -> None:
    scene = bpy.context.scene
    # Pick best available EEVEE identifier (Blender 5.x uses BLENDER_EEVEE; 4.2-4.5 uses BLENDER_EEVEE_NEXT)
    available_engines = {e.identifier for e in bpy.types.RenderSettings.bl_rna.properties["engine"].enum_items}
    if "BLENDER_EEVEE" in available_engines:
        scene.render.engine = "BLENDER_EEVEE"
    elif "BLENDER_EEVEE_NEXT" in available_engines:
        scene.render.engine = "BLENDER_EEVEE_NEXT"

    if hasattr(scene, "eevee"):
        ee = scene.eevee
        if hasattr(ee, "taa_render_samples"):
            ee.taa_render_samples = samples
        if hasattr(ee, "use_raytracing"):
            ee.use_raytracing = False
        if hasattr(ee, "use_volumetric_shadows"):
            ee.use_volumetric_shadows = False
        if hasattr(ee, "use_shadows"):
            ee.use_shadows = not no_shadows
        if not no_shadows:
            if hasattr(ee, "shadow_resolution_scale"):
                ee.shadow_resolution_scale = 0.25
            if hasattr(ee, "shadow_ray_count"):
                ee.shadow_ray_count = 1
            if hasattr(ee, "shadow_step_count"):
                ee.shadow_step_count = 2

    scene.render.use_simplify = True
    scene.render.simplify_subdivision_render = 0

    scene.render.resolution_x = res_w
    scene.render.resolution_y = res_h
    scene.render.resolution_percentage = 100
    scene.render.fps = fps
    scene.render.fps_base = 1.0
    ims = scene.render.image_settings
    if hasattr(ims, "media_type"):
        # Blender 5.x video output API
        ims.media_type = "VIDEO"
    else:
        # Blender 4.x video output API
        ims.file_format = "FFMPEG"
    scene.render.ffmpeg.format = "MKV"
    scene.render.ffmpeg.codec = "H264"
    scene.render.ffmpeg.constant_rate_factor = "MEDIUM"
    scene.render.ffmpeg.ffmpeg_preset = "REALTIME"
    scene.render.use_file_extension = False
    scene.render.use_overwrite = True

    # Filmic / AgX balanced color management
    try:
        scene.view_settings.view_transform = "AgX"
    except Exception:
        try:
            scene.view_settings.view_transform = "Filmic"
        except Exception:
            pass
    scene.view_settings.exposure = 0.0


def load_anim_map_labels(bundle_dir: Path) -> dict[str, dict[str, Any]]:
    """Maps '<group>_<index>' -> animation metadata from animations/animation_map.json."""
    map_path = bundle_dir / "animations" / "animation_map.json"
    if not map_path.exists():
        return {}
    try:
        data = json.loads(map_path.read_text(encoding="utf-8"))
    except Exception:
        return {}

    lookup: dict[str, dict[str, Any]] = {}
    for comp in data.get("simple_animation_components", []):
        for a in comp.get("animations", []):
            oid = str(a.get("object_id", "")).replace(":", "_")
            if oid:
                lookup[oid] = a
    for key in ("standalone_animations", "skeleton_reverse_animations"):
        for a in data.get(key, []):
            oid = str(a.get("object_id", "")).replace(":", "_")
            if oid:
                lookup[oid] = a
    return lookup


# ============================================================
# Main
# ============================================================

def main() -> None:
    args = parse_args()
    bundle_dir = Path(args.bundle).resolve()
    if not bundle_dir.exists():
        raise FileNotFoundError(f"Bundle directory not found: {bundle_dir}")

    out_dir = Path(args.out_dir).resolve() if args.out_dir else (bundle_dir / "blender")
    clips_out_dir = out_dir / "rendered_clips"
    out_dir.mkdir(parents=True, exist_ok=True)
    clips_out_dir.mkdir(parents=True, exist_ok=True)

    res_parts = args.res.lower().split("x")
    res_w = int(res_parts[0])
    res_h = int(res_parts[1])

    bundle_name = bundle_dir.name
    blend_path = out_dir / f"{bundle_name}.blend"

    if not args.reuse_scene:
        clear_scene()
        cast_path = find_cast_file(bundle_dir, args.cast)
        import_cast(cast_path)
        setup_materials_from_json(bundle_dir)
        if not args.show_untextured:
            hide_untextured_helper_meshes()
        setup_world_lights_and_camera(
            azimuth_deg=args.cam_azimuth,
            elevation_deg=args.cam_elevation,
            distance_scale=args.cam_distance_scale,
            lens_mm=args.lens,
            res_w=res_w,
            res_h=res_h,
        )
        configure_render_settings(res_w, res_h, args.fps, args.samples, no_shadows=args.no_shadows)
        bpy.ops.wm.save_mainfile(filepath=str(blend_path))
        print(f"[Step 4] Saved Blender project -> {blend_path}")
    else:
        sync_viewport_hidden_to_render()
        configure_render_settings(res_w, res_h, args.fps, args.samples, no_shadows=args.no_shadows)
        print(f"[INFO] Reusing opened scene: {bpy.data.filepath or '(unsaved)'}")

    if args.build_only:
        print("[DONE] --build-only set; exiting after saving .blend project.")
        return

    # --- Render all SMD clips (optionally sharded across parallel workers) ---
    smd_dir = bundle_dir / "animations" / "clips"
    smd_files = sorted(smd_dir.glob("*.smd")) if smd_dir.exists() else []
    if args.filter:
        kw = args.filter.lower()
        smd_files = [p for p in smd_files if kw in p.name.lower()]
    if args.max_clips > 0:
        smd_files = smd_files[:args.max_clips]

    indexed_smds = list(enumerate(smd_files, start=1))
    shard_count = max(1, args.shard_count)
    shard_index = max(0, min(args.shard_index, shard_count - 1))
    if shard_count > 1:
        indexed_smds = [item for i, item in enumerate(indexed_smds) if i % shard_count == shard_index]

    if not indexed_smds:
        print(f"[WARN] No .smd files assigned to shard {shard_index}/{shard_count}; exiting.")
        manifest_path = Path(args.manifest_out).resolve() if args.manifest_out else (out_dir / "render_manifest.json")
        manifest_path.write_text(json.dumps({"clips": []}, indent=2), encoding="utf-8")
        return

    if not ensure_addon(("import_scene.smd", "valvesource.import_smd", "import_smd.smd"), ("valvesource", "source_tools", "source tools", "smd"), "Blender Source Tools"):
        raise RuntimeError("Blender Source Tools (SMD importer) is required.")

    armatures = sorted(
        [o for o in bpy.data.objects if o.type == "ARMATURE"],
        key=lambda o: len(o.data.bones),
        reverse=True,
    )
    if not armatures:
        raise RuntimeError("No ARMATURE object found in scene; cannot import SMD animations.")

    anim_meta = load_anim_map_labels(bundle_dir)
    manifest_entries: list[dict[str, Any]] = []
    ok_count = 0
    skip_count = 0
    fail_count = 0

    temp_smd_dir = out_dir / f"_tmp_smd_{shard_index}"
    temp_smd_dir.mkdir(parents=True, exist_ok=True)

    shard_tag = f"[shard {shard_index + 1}/{shard_count}] " if shard_count > 1 else ""
    print(f"[Step 5] {shard_tag}Rendering {len(indexed_smds)} SMD animation clip(s) -> {clips_out_dir}")
    for global_idx, smd_path in indexed_smds:
        smd_bones, min_f, max_f, has_header = parse_smd_metadata(smd_path)
        if max_f < min_f:
            print(f"  {shard_tag}[{global_idx}/{len(smd_files)}] SKIP {smd_path.name} (0 keyframes)")
            fail_count += 1
            continue

        frame_count = max_f - min_f + 1
        out_mkv = clips_out_dir / f"{smd_path.stem}.mkv"

        # Match metadata from animation_map.json if possible
        m_id = re.search(r"anim_(\d+_\d+)", smd_path.stem)
        meta = anim_meta.get(m_id.group(1), {}) if m_id else {}
        summary_label = meta.get("summary_label") or ""
        src_rate = float(meta.get("sample_rate") or 0.0)
        if args.frame_step > 0:
            step = args.frame_step
        elif src_rate > 0 and args.fps > 0:
            # General ratio-based auto step (e.g. 59.94->30 => 2, 120->30 => 4, 30->30 => 1)
            step = max(1, int(round(src_rate / args.fps)))
            if frame_count < step * 2:
                step = 1
        else:
            step = 1
        rendered_frames = max(1, (frame_count + step - 1) // step)

        entry = {
            "index": global_idx,
            "name": smd_path.stem,
            "smd_file": smd_path.name,
            "video_path": str(out_mkv),
            "frame_start": min_f,
            "frame_end": max_f,
            "frame_step": step,
            "frame_count": frame_count,
            "rendered_frames": rendered_frames,
            "source_fps": round(src_rate, 3) if src_rate > 0 else None,
            "fps": args.fps,
            "summary_label": summary_label,
            "status": "pending",
        }

        if args.skip_existing and out_mkv.exists() and out_mkv.stat().st_size > 1024:
            print(f"  {shard_tag}[{global_idx}/{len(smd_files)}] SKIP existing {out_mkv.name} ({frame_count}f)")
            entry["status"] = "skipped_existing"
            manifest_entries.append(entry)
            skip_count += 1
            continue

        arm = pick_best_armature(smd_bones, armatures)
        if arm is None:
            print(f"  {shard_tag}[{global_idx}/{len(smd_files)}] FAIL no armature for {smd_path.name}")
            entry["status"] = "import_failed"
            manifest_entries.append(entry)
            fail_count += 1
            continue

        effective_smd = smd_path if has_header else wrap_headerless_smd(smd_path, arm, temp_smd_dir)
        if not import_smd_on_armature(arm, effective_smd):
            print(f"  {shard_tag}[{global_idx}/{len(smd_files)}] FAIL import {smd_path.name}")
            entry["status"] = "import_failed"
            manifest_entries.append(entry)
            fail_count += 1
            continue

        scene = bpy.context.scene
        scene.frame_start = min_f
        scene.frame_end = max_f
        scene.frame_step = step
        scene.render.filepath = str(out_mkv)
        orbit_info = ""
        if not args.no_orbit:
            dps = apply_camera_orbit_for_clip(min_f, max_f, args.fps * step, args.orbit_min_dps, args.orbit_max_dps)
            if dps > 0:
                orbit_info = f", orbit={dps:.1f}deg/s"
        scene.frame_set(min_f)

        step_info = f", step={step}" if step > 1 else ""
        print(f"  {shard_tag}[{global_idx}/{len(smd_files)}] Rendering {smd_path.name} ({min_f}-{max_f}, {rendered_frames}f{step_info}{orbit_info}) on '{arm.name}'...")
        try:
            bpy.ops.render.render(animation=True)
            entry["status"] = "rendered"
            ok_count += 1
        except Exception as exc:
            print(f"    [ERROR] Render failed: {exc}")
            entry["status"] = f"render_failed: {exc}"
            fail_count += 1

        # Clean up temporary imported action to keep memory flat across hundreds of clips
        if arm.animation_data and arm.animation_data.action:
            act = arm.animation_data.action
            arm.animation_data.action = None
            try:
                bpy.data.actions.remove(act)
            except Exception:
                pass

        manifest_entries.append(entry)

    manifest_path = Path(args.manifest_out).resolve() if args.manifest_out else (out_dir / "render_manifest.json")
    manifest_payload = {
        "bundle_name": bundle_name,
        "bundle_dir": str(bundle_dir),
        "blend_path": str(blend_path),
        "fps": args.fps,
        "resolution": f"{res_w}x{res_h}",
        "total_clips": len(manifest_entries),
        "rendered": ok_count,
        "skipped": skip_count,
        "failed": fail_count,
        "clips": manifest_entries,
    }
    manifest_path.write_text(json.dumps(manifest_payload, ensure_ascii=False, indent=2), encoding="utf-8")
    print(f"\n[DONE] {shard_tag}Rendered {ok_count}, skipped {skip_count}, failed {fail_count}. Manifest -> {manifest_path}")


if __name__ == "__main__":
    main()
