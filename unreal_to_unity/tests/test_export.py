"""Checks that need neither Unreal nor Unity: python3 -m unittest discover unreal_to_unity/tests

A small stand-in plays the part of the Unreal Editor, so these prove the maths, the
manifest and the control flow. They do not prove that Unreal accepts the calls.
"""

import json
import math
import os
import random
import re
import sys
import tempfile
import unittest
from types import SimpleNamespace as NS
from unittest import mock

HERE = os.path.dirname(os.path.abspath(__file__))
sys.path.insert(0, os.path.join(HERE, "..", "unreal"))
import dendera_export as export  # noqa: E402

IMPORTER = os.path.join(HERE, "..", "unity", "Editor", "DenderaImporter.cs")


def rotate(q, v):
    x, y, z, w = q
    tx, ty, tz = (2 * (y * v[2] - z * v[1]), 2 * (z * v[0] - x * v[2]), 2 * (x * v[1] - y * v[0]))
    return [v[0] + w * tx + y * tz - z * ty,
            v[1] + w * ty + z * tx - x * tz,
            v[2] + w * tz + x * ty - y * tx]


class Props:
    """An object with Unreal's get/set_editor_property."""

    def __init__(self, **values):
        self.__dict__.update(values)

    def get_editor_property(self, name):
        return getattr(self, name)

    def set_editor_property(self, name, value):
        setattr(self, name, value)


class Asset(Props):
    def get_path_name(self):
        return self.path

    def get_name(self):
        return self.path.rsplit(".", 1)[-1]


class StaticMeshComponent(Props):
    def get_materials(self):
        return self.materials

    def get_world_transform(self):
        return self.transform


class InstancedStaticMeshComponent(StaticMeshComponent):
    def get_instance_count(self):
        return len(self.transforms)

    def get_instance_transform(self, index, world_space=False):
        assert world_space
        return self.transforms[index]


class SplineMeshComponent(StaticMeshComponent):
    pass


class LightComponentBase(Props):
    def get_world_transform(self):
        return self.transform


class PointLightComponent(LightComponentBase):
    pass


class SpotLightComponent(PointLightComponent):
    pass


class DirectionalLightComponent(LightComponentBase):
    pass


class SkyLightComponent(LightComponentBase):
    pass


class Actor(Props):
    hidden = False
    tags = ()
    folder = "None"

    def get_actor_label(self):
        return self.label

    def get_folder_path(self):
        return self.folder

    def get_components_by_class(self, kind):
        return [c for c in self.components if isinstance(c, kind)]


def fake_unreal(actors, selected=()):
    def save_fbx(task):
        with open(task.filename, "wb") as handle:
            handle.write(b"fbx")
        return True

    def save_gltf(asset, path, options, chosen):
        if asset.get_name() == "M_Broken":
            return None
        with open(path, "w", encoding="utf-8") as handle:
            json.dump({"materials": [{"pbrMetallicRoughness": {"roughnessFactor": 0.4}}]}, handle)
        return NS()

    class SlowTask:
        def __init__(self, *_): pass
        def __enter__(self): return self
        def __exit__(self, *_): return False
        def make_dialog(self, *_): pass
        def should_cancel(self): return False
        def enter_progress_frame(self, *_): pass

    mesh_tools = NS(get_lod_count=lambda m: 3, get_lod_screen_sizes=lambda m: [1.0, 0.4, 0.1],
                    get_num_uv_channels=lambda m, lod: 2,
                    get_collision_complexity=lambda m: "complex")
    level_tools = NS(get_all_level_actors=lambda: actors,
                     get_selected_level_actors=lambda: list(selected))
    return NS(
        GLTFExportOptions=Props, GLTFMaterialBakeSize=Props, FbxExportOption=Props,
        AssetExportTask=Props, StaticMeshExporterFBX=Props,
        GLTFMaterialBakeMode=NS(SIMPLE=1), GLTFTextureImageFormat=NS(PNG=1),
        CollisionTraceFlag=NS(CTF_USE_COMPLEX_AS_SIMPLE="complex"),
        ComponentMobility=NS(MOVABLE="movable"),
        GLTFExporter=NS(export_to_gltf=save_gltf),
        Exporter=NS(run_asset_export_task=save_fbx),
        StaticMeshEditorSubsystem="mesh", EditorActorSubsystem="level",
        get_editor_subsystem=lambda which: {"mesh": mesh_tools, "level": level_tools}[which],
        StaticMeshComponent=StaticMeshComponent, SplineMeshComponent=SplineMeshComponent,
        InstancedStaticMeshComponent=InstancedStaticMeshComponent,
        LightComponentBase=LightComponentBase, PointLightComponent=PointLightComponent,
        SpotLightComponent=SpotLightComponent, DirectionalLightComponent=DirectionalLightComponent,
        ScopedSlowTask=SlowTask, SystemLibrary=NS(get_engine_version=lambda: "5.9.0"),
        log=lambda m: None, log_warning=lambda m: None)


def transform(x=0, y=0, z=0):
    return NS(translation=NS(x=x, y=y, z=z), rotation=NS(x=0, y=0, z=0, w=1),
              scale3d=NS(x=1, y=2, z=3))


def station():
    hull = Asset(path="/Game/M_Hull.M_Hull")
    broken = Asset(path="/Game/M_Broken.M_Broken")
    pod = Asset(path="/Game/SM_Pod.SM_Pod",
                static_materials=[Props(material_interface=hull), Props(material_interface=None)],
                get_bounding_box=lambda: NS(min=NS(x=-100, y=0, z=0), max=NS(x=300, y=200, z=50)))
    common = dict(static_mesh=pod, visible=True, hidden_in_game=False, mobility="static")
    light = dict(visible=True, intensity=10, light_color=NS(r=255, g=0, b=0),
                 attenuation_radius=500, inner_cone_angle=10, outer_cone_angle=30,
                 transform=transform())
    return [
        Actor(label="Pod", folder="Ring/Upper", components=[
            StaticMeshComponent(materials=[broken, None], transform=transform(100, 200, 300), **common)]),
        Actor(label="Ring", components=[InstancedStaticMeshComponent(
            materials=[hull, None], transforms=[transform(i) for i in range(14)], **common)]),
        Actor(label="Bent", components=[SplineMeshComponent(materials=[], **common)]),
        Actor(label="Secret", tags=["NoUnity"], components=[
            StaticMeshComponent(materials=[], transform=transform(), **common)]),
        Actor(label="Lamp", components=[SpotLightComponent(**light), SkyLightComponent(**light)]),
    ]


class AxisTests(unittest.TestCase):
    def test_placed_points_land_where_unreal_puts_them(self):
        rng = random.Random(7)
        for _ in range(200):
            q = [rng.gauss(0, 1) for _ in range(4)]
            length = math.sqrt(sum(c * c for c in q))
            q = [c / length for c in q]
            scale, move, point = ([rng.uniform(-3, 3) for _ in range(3)] for _ in range(3))

            in_unreal = [a + b for a, b in zip(
                rotate(q, [s * p for s, p in zip(scale, point)]), move)]
            local = export.to_unity_position(*point)
            in_unity = [a + b for a, b in zip(
                rotate(export.to_unity_rotation(*q),
                       [s * p for s, p in zip(export.to_unity_scale(*scale), local)]),
                export.to_unity_position(*move))]
            for a, b in zip(in_unity, export.to_unity_position(*in_unreal)):
                self.assertAlmostEqual(a, b, places=9)

    def test_up_stays_up_and_metres_are_right(self):
        self.assertEqual(export.to_unity_position(0, 0, 250)[1], 2.5)

    def test_bounds(self):
        centre, size = export.to_unity_bounds((-100, 0, 0), (300, 200, 50))
        self.assertEqual(centre, [-1.0, 0.25, 1.0])
        self.assertEqual(size, [4.0, 0.5, 2.0])


class MaterialTests(unittest.TestCase):
    def test_textures_and_tiling(self):
        gltf = {
            "images": [{"uri": "a.png"}, {"uri": "b.png"}],
            "textures": [{"source": 1}, {"source": 0}],
            "materials": [{
                "alphaMode": "MASK", "emissiveFactor": [1, 0.5, 0],
                "extensions": {"KHR_materials_emissive_strength": {"emissiveStrength": 4}},
                "normalTexture": {"index": 1},
                "pbrMetallicRoughness": {"baseColorTexture": {"index": 0, "extensions": {
                    "KHR_texture_transform": {"scale": [2, 4], "offset": [0.5, 0.25]}}}}}]}
        entry = export.parse_gltf_material(gltf, "Materials/x", self.fail)
        self.assertEqual(entry["baseColorMap"], "Materials/x/b.png")
        self.assertEqual(entry["normalMap"], "Materials/x/a.png")
        self.assertEqual(entry["emissive"], [4, 2, 0])
        self.assertEqual(entry["tiling"], [2, 4])
        self.assertEqual(entry["offset"], [0.5, -3.25])

    def test_ids_differ_for_same_name_in_two_folders(self):
        self.assertNotEqual(export.asset_id("/Game/A/M.M"), export.asset_id("/Game/B/M.M"))


class LevelTests(unittest.TestCase):
    def export(self, actors, **kwargs):
        folder = tempfile.TemporaryDirectory()
        self.addCleanup(folder.cleanup)
        ue = fake_unreal(actors, kwargs.pop("selected", ()))
        path = export.LevelExporter(ue, folder.name, 1024, kwargs.get("selected_only", False)).run()
        with open(path, encoding="utf-8") as handle:
            return json.load(handle)

    def test_whole_station(self):
        manifest = self.export(station())
        self.assertEqual(len(manifest["meshes"]), 1)
        self.assertEqual(len(manifest["instances"]), 15)
        self.assertEqual(manifest["instances"][0]["group"], "Ring/Upper")
        self.assertEqual(manifest["instances"][0]["position"], [-1.0, 3.0, 2.0])
        self.assertEqual(manifest["instances"][0]["scale"], [1, 3, 2])
        self.assertTrue(manifest["meshes"][0]["complexCollision"])
        self.assertEqual([light["type"] for light in manifest["lights"]], ["Spot"])
        self.assertEqual(manifest["lights"][0]["outerAngle"], 60)
        text = " ".join(manifest["warnings"])
        for expected in ("Bent", "M_Broken", "SkyLightComponent"):
            self.assertIn(expected, text)
        self.assertNotIn("Secret", json.dumps(manifest))

    def test_one_selected_pod(self):
        actors = station()
        manifest = self.export(actors, selected=actors[:1], selected_only=True)
        self.assertEqual(len(manifest["instances"]), 1)

    def test_empty_selection_is_an_error(self):
        with self.assertRaisesRegex(RuntimeError, "in the selection"):
            self.export(station(), selected_only=True)

    def test_unity_reads_every_field_that_is_written(self):
        manifest = self.export(station())
        with open(IMPORTER, encoding="utf-8") as handle:
            source = handle.read()
        pairs = {"Manifest": manifest, "MeshEntry": manifest["meshes"][0],
                 "MaterialEntry": manifest["materials"][0],
                 "InstanceEntry": manifest["instances"][0], "LightEntry": manifest["lights"][0]}
        for name, entry in pairs.items():
            body = re.search(r"public class " + name + r"\s*\{(.*?)\}", source, re.S).group(1)
            fields = set()
            for line in re.findall(r"public [\w\[\]]+ ([^;]+);", body):
                fields.update(part.strip() for part in line.split(","))
            self.assertEqual(fields, set(entry), name)
        self.assertIn("SupportedFormat = {};".format(export.FORMAT_VERSION), source)


class CommandLineTests(unittest.TestCase):
    def test_says_which_plugin_is_missing(self):
        with mock.patch.dict(sys.modules, unreal=NS()):
            with self.assertRaisesRegex(RuntimeError, "glTF Exporter"):
                export.main([])


if __name__ == "__main__":
    unittest.main()
