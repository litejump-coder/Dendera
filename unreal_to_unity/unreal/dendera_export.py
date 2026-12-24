"""Export the open Unreal level for the Dendera Unity importer.

Run it inside the Unreal Editor (Tools > Execute Python Script), or from the
editor's Cmd box:

    py "C:/path/to/dendera_export.py"
    py "C:/path/to/dendera_export.py" --selected --bake-size 2048

Needs two plugins switched on: Python Editor Script Plugin and glTF Exporter.

It writes a folder (default: <Project>/Saved/DenderaBridge) that holds
    manifest.json      every placement, material and light, in Unity's axes
    Meshes/*.fbx       each unique mesh once, with its LODs and collision
    Materials/<id>/    each unique material, baked to textures by Epic's exporter

Nothing in the Unreal project is changed.
"""

import argparse
import hashlib
import json
import os
import re
import sys

FORMAT_VERSION = 1
SKIP_TAG = "NoUnity"  # give an actor this tag to leave it out of the export


# --------------------------------------------------------------------------
# Axis conversion. Unreal is Z-up in centimetres, Unity is Y-up in metres, and
# both are left-handed. This is the turn that a mesh gets on its way through FBX
# (Unreal negates Y, Unity negates X and stands Z up), so placements match it.
# --------------------------------------------------------------------------

def to_unity_position(x, y, z):
    return [-x / 100.0, z / 100.0, y / 100.0]


def to_unity_rotation(x, y, z, w):
    return [-x, z, y, w]


def to_unity_scale(x, y, z):
    return [x, z, y]


def to_unity_bounds(low, high):
    """Centre and size, in metres, of an Unreal box given by two corners."""
    a, b = to_unity_position(*low), to_unity_position(*high)
    centre = [(p + q) / 2.0 for p, q in zip(a, b)]
    size = [abs(p - q) for p, q in zip(a, b)]
    return centre, size


def asset_id(path):
    """A file name that stays the same between exports and never collides."""
    name = path.rsplit(".", 1)[-1].rsplit("/", 1)[-1]
    name = re.sub(r"[^A-Za-z0-9_-]", "_", name)
    return "{}_{}".format(name, hashlib.sha1(path.encode("utf-8")).hexdigest()[:6])


def srgb(linear):
    linear = max(0.0, linear)
    if linear <= 0.0031308:
        return linear * 12.92
    return 1.055 * linear ** (1 / 2.4) - 0.055


# --------------------------------------------------------------------------
# Material: read what Epic's glTF exporter baked
# --------------------------------------------------------------------------

def parse_gltf_material(gltf, folder, warn):
    """Turn the first material of a parsed .gltf into a manifest entry."""
    material = (gltf.get("materials") or [{}])[0]
    pbr = material.get("pbrMetallicRoughness", {})
    extensions = material.get("extensions", {})

    def image(info):
        if not info:
            return ""
        if info.get("texCoord", 0) != 0:
            warn("a texture uses UV set {}, Unity will use UV0".format(info["texCoord"]))
        texture = gltf["textures"][info["index"]]
        if "source" not in texture:
            warn("a texture has no PNG or JPEG image and was left out")
            return ""
        uri = gltf["images"][texture["source"]].get("uri", "")
        return "{}/{}".format(folder, uri) if uri else ""

    base = pbr.get("baseColorTexture")
    first = (base or material.get("normalTexture") or pbr.get("metallicRoughnessTexture")
             or material.get("emissiveTexture") or {})
    tiling = first.get("extensions", {}).get("KHR_texture_transform", {})
    if tiling.get("rotation"):
        warn("texture rotation is not carried across")
    scale = tiling.get("scale", [1.0, 1.0])
    offset = tiling.get("offset", [0.0, 0.0])

    colour = pbr.get("baseColorFactor", [1.0, 1.0, 1.0, 1.0])
    strength = extensions.get("KHR_materials_emissive_strength", {}).get("emissiveStrength", 1.0)
    return {
        "baseColor": [srgb(c) for c in colour[:3]] + [colour[3]],
        "baseColorMap": image(base),
        "metallic": pbr.get("metallicFactor", 1.0),
        "roughness": pbr.get("roughnessFactor", 1.0),
        "metallicRoughnessMap": image(pbr.get("metallicRoughnessTexture")),
        "normalMap": image(material.get("normalTexture")),
        "normalScale": material.get("normalTexture", {}).get("scale", 1.0),
        "occlusionMap": image(material.get("occlusionTexture")),
        "occlusionStrength": material.get("occlusionTexture", {}).get("strength", 1.0),
        "emissive": [c * strength for c in material.get("emissiveFactor", [0.0, 0.0, 0.0])],
        "emissiveMap": image(material.get("emissiveTexture")),
        "alphaMode": material.get("alphaMode", "OPAQUE"),
        "alphaCutoff": material.get("alphaCutoff", 0.5),
        "doubleSided": material.get("doubleSided", False),
        # glTF measures V from the top of the image, Unity from the bottom.
        "tiling": [scale[0], scale[1]],
        "offset": [offset[0], 1.0 - scale[1] - offset[1]],
    }


# --------------------------------------------------------------------------
# Everything below talks to the Unreal Editor
# --------------------------------------------------------------------------

class LevelExporter:
    def __init__(self, unreal, out_dir, bake_size, selected_only):
        self.ue = unreal
        self.out = out_dir
        self.bake_size = bake_size
        self.selected_only = selected_only
        self.meshes = {}
        self.materials = {}
        self.instances = []
        self.lights = []
        self.warnings = []

    def warn(self, message):
        if message not in self.warnings:
            self.warnings.append(message)
            self.ue.log_warning("Dendera export: " + message)

    # -- assets ------------------------------------------------------------

    def material(self, asset):
        if asset is None:
            return ""
        path = asset.get_path_name()
        key = asset_id(path)
        if key in self.materials:
            return key

        ue = self.ue
        folder = os.path.join(self.out, "Materials", key)
        os.makedirs(folder, exist_ok=True)
        target = os.path.join(folder, "material.gltf")

        options = ue.GLTFExportOptions()
        options.set_editor_property("bake_material_inputs", ue.GLTFMaterialBakeMode.SIMPLE)
        size = ue.GLTFMaterialBakeSize()
        size.set_editor_property("x", self.bake_size)
        size.set_editor_property("y", self.bake_size)
        size.set_editor_property("auto_detect", False)
        options.set_editor_property("default_material_bake_size", size)
        options.set_editor_property("texture_image_format", ue.GLTFTextureImageFormat.PNG)
        options.set_editor_property("adjust_normalmaps", True)
        options.set_editor_property("export_texture_transforms", True)
        options.set_editor_property("export_emissive_strength", True)
        options.set_editor_property("export_proxy_materials", False)

        def warn(message):
            self.warn("{}: {}".format(asset.get_name(), message))

        ue.GLTFExporter.export_to_gltf(asset, target, options, set())
        data = {}
        if os.path.isfile(target):
            with open(target, encoding="utf-8") as handle:
                data = json.load(handle)
        if not data.get("materials"):
            warn("could not be baked, so it arrives as plain grey")
            data = {"materials": [{"pbrMetallicRoughness": {
                "baseColorFactor": [0.5, 0.5, 0.5, 1.0], "metallicFactor": 0.0}}]}

        entry = parse_gltf_material(data, "Materials/" + key, warn)
        entry.update({"id": key, "name": asset.get_name(), "source": path})
        self.materials[key] = entry
        return key

    def mesh(self, asset):
        path = asset.get_path_name()
        key = asset_id(path)
        if key in self.meshes:
            return key

        ue = self.ue
        folder = os.path.join(self.out, "Meshes")
        os.makedirs(folder, exist_ok=True)
        target = os.path.join(folder, key + ".fbx")

        options = ue.FbxExportOption()
        options.set_editor_property("ascii", False)
        options.set_editor_property("collision", True)
        options.set_editor_property("level_of_detail", True)
        options.set_editor_property("vertex_color", True)
        options.set_editor_property("force_front_x_axis", False)

        task = ue.AssetExportTask()
        task.set_editor_property("object", asset)
        task.set_editor_property("filename", target)
        task.set_editor_property("exporter", ue.StaticMeshExporterFBX())
        task.set_editor_property("options", options)
        task.set_editor_property("automated", True)
        task.set_editor_property("prompt", False)
        task.set_editor_property("replace_identical", True)
        if os.path.isfile(target):
            os.remove(target)  # so an old file can't pass for a new one
        if not ue.Exporter.run_asset_export_task(task) or not os.path.isfile(target):
            raise RuntimeError("Unreal could not export the mesh " + path)

        editor = ue.get_editor_subsystem(ue.StaticMeshEditorSubsystem)
        lods = editor.get_lod_count(asset)
        if lods < 2:
            self.warn("{} has one level of detail".format(asset.get_name()))
        channels = editor.get_num_uv_channels(asset, 0)
        if channels < 2:
            self.warn("{} has no lightmap UVs, Unity will make them".format(asset.get_name()))

        box = asset.get_bounding_box()
        centre, size = to_unity_bounds(
            (box.min.x, box.min.y, box.min.z), (box.max.x, box.max.y, box.max.z))
        slots = [s.get_editor_property("material_interface")
                 for s in asset.get_editor_property("static_materials")]
        self.meshes[key] = {
            "id": key,
            "name": asset.get_name(),
            "source": path,
            "file": "Meshes/" + key + ".fbx",
            "lodCount": lods,
            "lodScreenSizes": [float(s) for s in editor.get_lod_screen_sizes(asset)],
            "uvChannels": channels,
            "complexCollision": editor.get_collision_complexity(asset)
            == ue.CollisionTraceFlag.CTF_USE_COMPLEX_AS_SIMPLE,
            "boundsCenter": centre,
            "boundsSize": size,
            "slotNames": [m.get_name() if m else "" for m in slots],
            "slotMaterials": [self.material(m) for m in slots],
        }
        return key

    # -- level -------------------------------------------------------------

    def place(self, name, group, mesh, materials, movable, transform):
        t, r, s = transform.translation, transform.rotation, transform.scale3d
        self.instances.append({
            "name": name,
            "group": group,
            "mesh": mesh,
            "materials": materials,
            "movable": movable,
            "position": to_unity_position(t.x, t.y, t.z),
            "rotation": to_unity_rotation(r.x, r.y, r.z, r.w),
            "scale": to_unity_scale(s.x, s.y, s.z),
        })

    def static_mesh_component(self, actor, component):
        ue = self.ue
        asset = component.get_editor_property("static_mesh")
        if asset is None:
            return
        if not component.get_editor_property("visible") \
                or component.get_editor_property("hidden_in_game"):
            return
        label = actor.get_actor_label()
        if isinstance(component, ue.SplineMeshComponent):
            self.warn("{}: spline meshes are bent live in Unreal and were left out. "
                      "Convert it to a static mesh first".format(label))
            return

        mesh = self.mesh(asset)
        materials = [self.material(m) for m in component.get_materials()]
        movable = component.get_editor_property("mobility") == ue.ComponentMobility.MOVABLE
        group = str(actor.get_folder_path())
        group = "" if group == "None" else group

        if isinstance(component, ue.InstancedStaticMeshComponent):
            for index in range(component.get_instance_count()):
                transform = component.get_instance_transform(index, world_space=True)
                self.place("{}_{}".format(label, index), group, mesh, materials, movable, transform)
        else:
            self.place(label, group, mesh, materials, movable, component.get_world_transform())

    def light_component(self, actor, component):
        ue = self.ue
        if not component.get_editor_property("visible"):
            return
        # A spot light is also a point light in Unreal, so test it first.
        if isinstance(component, ue.SpotLightComponent):
            kind = "Spot"
        elif isinstance(component, ue.PointLightComponent):
            kind = "Point"
        elif isinstance(component, ue.DirectionalLightComponent):
            kind = "Directional"
        else:
            self.warn("{}: {} is not carried across".format(
                actor.get_actor_label(), type(component).__name__))
            return
        transform = component.get_world_transform()
        t, r = transform.translation, transform.rotation
        colour = component.get_editor_property("light_color")  # 8-bit sRGB
        local = kind != "Directional"
        self.lights.append({
            "name": actor.get_actor_label(),
            "type": kind,
            "position": to_unity_position(t.x, t.y, t.z),
            "rotation": to_unity_rotation(r.x, r.y, r.z, r.w),
            "color": [colour.r / 255.0, colour.g / 255.0, colour.b / 255.0],
            "intensity": float(component.get_editor_property("intensity")),
            "range": component.get_editor_property("attenuation_radius") / 100.0 if local else 0.0,
            "outerAngle": component.get_editor_property("outer_cone_angle") * 2.0
            if kind == "Spot" else 0.0,
            "innerAngle": component.get_editor_property("inner_cone_angle") * 2.0
            if kind == "Spot" else 0.0,
        })

    def run(self):
        ue = self.ue
        actors = ue.get_editor_subsystem(ue.EditorActorSubsystem)
        chosen = (actors.get_selected_level_actors() if self.selected_only
                  else actors.get_all_level_actors())
        chosen = [a for a in chosen
                  if SKIP_TAG not in [str(tag) for tag in a.get_editor_property("tags")]
                  and not a.get_editor_property("hidden")]
        os.makedirs(self.out, exist_ok=True)

        with ue.ScopedSlowTask(len(chosen), "Exporting Dendera for Unity") as progress:
            progress.make_dialog(True)
            for actor in chosen:
                if progress.should_cancel():
                    ue.log_warning("Dendera export: cancelled, no manifest was written")
                    return None
                progress.enter_progress_frame(1, actor.get_actor_label())
                for component in actor.get_components_by_class(ue.StaticMeshComponent):
                    self.static_mesh_component(actor, component)
                for component in actor.get_components_by_class(ue.LightComponentBase):
                    self.light_component(actor, component)

        if not self.instances:
            raise RuntimeError("Found no static meshes to export"
                               + (" in the selection" if self.selected_only else ""))
        manifest = {
            "formatVersion": FORMAT_VERSION,
            "engine": ue.SystemLibrary.get_engine_version(),
            "meshes": list(self.meshes.values()),
            "materials": list(self.materials.values()),
            "instances": self.instances,
            "lights": self.lights,
            "warnings": self.warnings,
        }
        # Written last, so a manifest on disk always means a complete export.
        path = os.path.join(self.out, "manifest.json")
        with open(path, "w", encoding="utf-8") as handle:
            json.dump(manifest, handle, indent=1)
        ue.log("Dendera export: {} meshes, {} materials, {} placements, {} lights, {} warnings. {}"
               .format(len(self.meshes), len(self.materials), len(self.instances),
                       len(self.lights), len(self.warnings), path))
        return path


def main(argv):
    import unreal

    parser = argparse.ArgumentParser(description="Export the open level for Unity")
    parser.add_argument("--out", help="folder to write to")
    parser.add_argument("--selected", action="store_true", help="export only the selected actors")
    parser.add_argument("--bake-size", type=int, default=2048, help="baked texture size in pixels")
    args = parser.parse_args(argv)

    if not hasattr(unreal, "GLTFExporter"):
        raise RuntimeError("Switch on the glTF Exporter plugin (Edit > Plugins) and restart Unreal")
    out = args.out or os.path.join(
        unreal.Paths.convert_relative_path_to_full(unreal.Paths.project_saved_dir()),
        "DenderaBridge")
    return LevelExporter(unreal, os.path.abspath(out), args.bake_size, args.selected).run()


if __name__ == "__main__":
    main(sys.argv[1:])
