// Rebuilds a level exported by dendera_export.py inside Unity.
// Put this file in any folder named "Editor", then use the menu
// Dendera > Import Unreal Export. Running it again updates what it made.
// Works with the Built-in pipeline (VRChat) and with URP.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.Rendering;

namespace Dendera
{
    [Serializable]
    public class Manifest
    {
        public int formatVersion;
        public string engine;
        public MeshEntry[] meshes;
        public MaterialEntry[] materials;
        public InstanceEntry[] instances;
        public LightEntry[] lights;
        public string[] warnings;
    }

    [Serializable]
    public class MeshEntry
    {
        public string id, name, source, file;
        public int lodCount, uvChannels;
        public bool complexCollision;
        public float[] lodScreenSizes, boundsCenter, boundsSize;
        public string[] slotNames, slotMaterials;
    }

    [Serializable]
    public class MaterialEntry
    {
        public string id, name, source, alphaMode;
        public float[] baseColor, emissive, tiling, offset;
        public string baseColorMap, metallicRoughnessMap, normalMap, occlusionMap, emissiveMap;
        public float metallic, roughness, normalScale, occlusionStrength, alphaCutoff;
        public bool doubleSided;
    }

    [Serializable]
    public class InstanceEntry
    {
        public string name, group, mesh;
        public string[] materials;
        public bool movable;
        public float[] position, rotation, scale;
    }

    [Serializable]
    public class LightEntry
    {
        public string name, type;
        public float[] position, rotation, color;
        public float intensity, range, outerAngle, innerAngle;
    }

    public static class DenderaImporter
    {
        const int SupportedFormat = 1;
        const int MaxTextureSize = 2048;
        const float BrightestLight = 1.5f;
        const string Root = "Assets/DenderaBridge";
        const string SceneRootName = "Dendera (generated)";
        const string LastFolderKey = "Dendera.LastExportFolder";

        static readonly Regex LodName = new Regex(@"LOD_?(\d+)$", RegexOptions.IgnoreCase);
        static readonly Regex CollisionName = new Regex(@"^(UCX|UBX|USP|UCP)_", RegexOptions.IgnoreCase);

        class BuiltMesh
        {
            public MeshEntry entry;
            public GameObject prefab;
            // For each renderer in the prefab, in order: the Unreal slot of each submesh.
            public List<int[]> slots = new List<int[]>();
        }

        static readonly List<string> problems = new List<string>();

        [MenuItem("Dendera/Import Unreal Export...")]
        public static void ImportFromMenu()
        {
            var folder = EditorUtility.OpenFolderPanel(
                "Choose the DenderaBridge folder that Unreal wrote",
                EditorPrefs.GetString(LastFolderKey, ""), "");
            if (string.IsNullOrEmpty(folder)) return;
            EditorPrefs.SetString(LastFolderKey, folder);
            try
            {
                Import(folder);
            }
            catch (Exception error)
            {
                Debug.LogException(error);
                EditorUtility.DisplayDialog("Dendera import stopped", error.Message, "OK");
            }
            finally
            {
                EditorUtility.ClearProgressBar();
            }
        }

        public static GameObject Import(string folder)
        {
            problems.Clear();
            var manifestPath = Path.Combine(folder, "manifest.json");
            if (!File.Exists(manifestPath))
                throw new FileNotFoundException("There is no manifest.json in " + folder);
            var manifest = JsonUtility.FromJson<Manifest>(File.ReadAllText(manifestPath));
            if (manifest.formatVersion != SupportedFormat)
                throw new InvalidDataException("This export uses format " + manifest.formatVersion
                    + ", but this importer reads format " + SupportedFormat
                    + ". Use the two scripts from the same version.");

            foreach (var name in new[] { "Meshes", "Textures", "Materials", "Prefabs" })
                Directory.CreateDirectory(Root + "/" + name);

            var materials = new Dictionary<string, Material>();
            for (var i = 0; i < manifest.materials.Length; i++)
            {
                var entry = manifest.materials[i];
                Progress("Materials", entry.name, i, manifest.materials.Length);
                materials[entry.id] = BuildMaterial(folder, entry);
            }

            var meshes = BuildMeshes(folder, manifest.meshes, materials);
            var root = BuildScene(manifest, meshes, materials);

            AssetDatabase.SaveAssets();
            EditorSceneManager.MarkSceneDirty(root.scene);
            Selection.activeGameObject = root;

            foreach (var warning in manifest.warnings) Debug.LogWarning("From Unreal: " + warning);
            foreach (var problem in problems.Distinct()) Debug.LogWarning("Dendera import: " + problem);
            Debug.Log("Dendera import: " + meshes.Count + " meshes, " + materials.Count + " materials, "
                + manifest.instances.Length + " placements and " + manifest.lights.Length
                + " lights, with " + (manifest.warnings.Length + problems.Distinct().Count()) + " warnings.");
            return root;
        }

        // ---------------------------------------------------------------- materials

        static Material BuildMaterial(string folder, MaterialEntry entry)
        {
            var urp = GraphicsSettings.currentRenderPipeline != null;
            var shader = Shader.Find(urp ? "Universal Render Pipeline/Lit" : "Standard");
            if (shader == null)
                throw new InvalidOperationException("This project needs the Built-in pipeline or URP.");

            var path = Root + "/Materials/" + entry.id + ".mat";
            var material = AssetDatabase.LoadAssetAtPath<Material>(path);
            if (material == null)
            {
                material = new Material(shader);
                AssetDatabase.CreateAsset(material, path);
            }
            material.shader = shader;
            material.shaderKeywords = new string[0];

            var mapName = urp ? "_BaseMap" : "_MainTex";
            material.SetColor(urp ? "_BaseColor" : "_Color", ToColor(entry.baseColor));
            material.SetTexture(mapName, CopyTexture(folder, entry.baseColorMap, entry.id + "_Base", true, false));
            material.SetTextureScale(mapName, new Vector2(entry.tiling[0], entry.tiling[1]));
            material.SetTextureOffset(mapName, new Vector2(entry.offset[0], entry.offset[1]));

            // glTF: roughness in green, metallic in blue. Unity: metallic in red, smoothness in alpha.
            var metallic = entry.metallic;
            var roughness = entry.roughness;
            var mask = ConvertTexture(folder, entry.metallicRoughnessMap, entry.id + "_MetalSmooth", c =>
            {
                var m = ToByte(c.b / 255f * metallic);
                return new Color32(m, m, m, ToByte(1f - c.g / 255f * roughness));
            });
            material.SetTexture("_MetallicGlossMap", mask);
            material.SetFloat("_Metallic", metallic);
            material.SetFloat(urp ? "_Smoothness" : "_Glossiness", mask != null ? 1f : 1f - roughness);
            if (!urp) material.SetFloat("_GlossMapScale", 1f);
            Keyword(material, urp ? "_METALLICSPECGLOSSMAP" : "_METALLICGLOSSMAP", mask != null);

            var normal = CopyTexture(folder, entry.normalMap, entry.id + "_Normal", false, true);
            material.SetTexture("_BumpMap", normal);
            material.SetFloat("_BumpScale", entry.normalScale);
            Keyword(material, "_NORMALMAP", normal != null);

            // glTF keeps occlusion in red, Unity reads green.
            var occlusion = ConvertTexture(folder, entry.occlusionMap, entry.id + "_Occlusion",
                c => new Color32(c.r, c.r, c.r, 255));
            material.SetTexture("_OcclusionMap", occlusion);
            material.SetFloat("_OcclusionStrength", entry.occlusionStrength);
            if (urp) Keyword(material, "_OCCLUSIONMAP", occlusion != null);

            var glow = new Color(entry.emissive[0], entry.emissive[1], entry.emissive[2]);
            var glowMap = CopyTexture(folder, entry.emissiveMap, entry.id + "_Emissive", true, false);
            var glows = glow.maxColorComponent > 0.001f;
            // The emission colour is HDR, which Unity stores in linear space as given.
            material.SetColor("_EmissionColor", glow);
            material.SetTexture("_EmissionMap", glowMap);
            Keyword(material, "_EMISSION", glows);
            material.globalIlluminationFlags = glows
                ? MaterialGlobalIlluminationFlags.BakedEmissive
                : MaterialGlobalIlluminationFlags.EmissiveIsBlack;

            SetBlend(material, entry, urp);
            if (entry.doubleSided)
            {
                if (urp)
                {
                    material.SetFloat("_Cull", (float)CullMode.Off);
                    material.doubleSidedGI = true;
                }
                else problems.Add(entry.name + " is two-sided in Unreal. Unity's Standard shader shows one side only.");
            }
            else if (urp) material.SetFloat("_Cull", (float)CullMode.Back);
            material.enableInstancing = true;
            EditorUtility.SetDirty(material);
            return material;
        }

        static void SetBlend(Material material, MaterialEntry entry, bool urp)
        {
            var masked = entry.alphaMode == "MASK";
            var glass = entry.alphaMode == "BLEND";
            material.SetFloat("_Cutoff", entry.alphaCutoff);
            material.SetOverrideTag("RenderType", glass ? "Transparent" : masked ? "TransparentCutout" : "Opaque");
            material.SetFloat("_SrcBlend", (float)(glass && !urp ? BlendMode.One : glass ? BlendMode.SrcAlpha : BlendMode.One));
            material.SetFloat("_DstBlend", (float)(glass ? BlendMode.OneMinusSrcAlpha : BlendMode.Zero));
            material.SetFloat("_ZWrite", glass ? 0f : 1f);
            Keyword(material, "_ALPHATEST_ON", masked);
            if (urp)
            {
                material.SetFloat("_Surface", glass ? 1f : 0f);
                material.SetFloat("_AlphaClip", masked ? 1f : 0f);
                Keyword(material, "_SURFACE_TYPE_TRANSPARENT", glass);
            }
            else
            {
                material.SetFloat("_Mode", glass ? 3f : masked ? 1f : 0f);
                Keyword(material, "_ALPHAPREMULTIPLY_ON", glass);
            }
            material.renderQueue = glass ? (int)RenderQueue.Transparent
                : masked ? (int)RenderQueue.AlphaTest : -1;
        }

        static void Keyword(Material material, string keyword, bool on)
        {
            if (on) material.EnableKeyword(keyword);
            else material.DisableKeyword(keyword);
        }

        static Texture2D CopyTexture(string folder, string file, string name, bool srgb, bool normal)
        {
            if (string.IsNullOrEmpty(file)) return null;
            var source = Path.Combine(folder, file);
            var target = Root + "/Textures/" + name + Path.GetExtension(file).ToLowerInvariant();
            WriteIfChanged(target, File.ReadAllBytes(source));
            return ImportTexture(target, srgb, normal);
        }

        static Texture2D ConvertTexture(string folder, string file, string name, Func<Color32, Color32> convert)
        {
            if (string.IsNullOrEmpty(file)) return null;
            var picture = new Texture2D(2, 2, TextureFormat.RGBA32, false, true);
            try
            {
                if (!picture.LoadImage(File.ReadAllBytes(Path.Combine(folder, file))))
                    throw new InvalidDataException("Unity could not read the texture " + file);
                var converted = new Texture2D(picture.width, picture.height, TextureFormat.RGBA32, false, true);
                converted.SetPixels32(Array.ConvertAll(picture.GetPixels32(), c => convert(c)));
                var target = Root + "/Textures/" + name + ".png";
                WriteIfChanged(target, converted.EncodeToPNG());
                UnityEngine.Object.DestroyImmediate(converted);
                return ImportTexture(target, false, false);
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(picture);
            }
        }

        static Texture2D ImportTexture(string path, bool srgb, bool normal)
        {
            AssetDatabase.ImportAsset(path);
            var importer = (TextureImporter)AssetImporter.GetAtPath(path);
            var type = normal ? TextureImporterType.NormalMap : TextureImporterType.Default;
            if (importer.textureType != type || importer.sRGBTexture != srgb
                || importer.maxTextureSize != MaxTextureSize || !importer.streamingMipmaps)
            {
                importer.textureType = type;
                importer.sRGBTexture = srgb;
                importer.maxTextureSize = MaxTextureSize;
                importer.streamingMipmaps = true; // lets Unity drop to smaller mips when memory is short
                importer.SaveAndReimport();
            }
            return AssetDatabase.LoadAssetAtPath<Texture2D>(path);
        }

        // ---------------------------------------------------------------- meshes

        static Dictionary<string, BuiltMesh> BuildMeshes(
            string folder, MeshEntry[] entries, Dictionary<string, Material> materials)
        {
            var models = new Dictionary<string, GameObject>();
            for (var i = 0; i < entries.Length; i++)
            {
                var entry = entries[i];
                Progress("Meshes", entry.name, i, entries.Length);
                var path = Root + "/Meshes/" + entry.id + ".fbx";
                WriteIfChanged(path, File.ReadAllBytes(Path.Combine(folder, entry.file)));
                AssetDatabase.ImportAsset(path);
                var importer = (ModelImporter)AssetImporter.GetAtPath(path);
                var makeUvs = entry.uvChannels < 2;
                if (importer.generateSecondaryUV != makeUvs || importer.importLights || importer.importCameras
                    || importer.importAnimation)
                {
                    importer.generateSecondaryUV = makeUvs;
                    importer.importLights = false;
                    importer.importCameras = false;
                    importer.importAnimation = false;
                    importer.SaveAndReimport();
                }
                models[entry.id] = AssetDatabase.LoadAssetAtPath<GameObject>(path);
                if (models[entry.id] == null)
                    throw new InvalidDataException("Unity could not read the mesh " + entry.file);
            }

            var turn = FindTurn(entries, models);
            var built = new Dictionary<string, BuiltMesh>();
            foreach (var entry in entries)
                built[entry.id] = BuildPrefab(entry, models[entry.id], turn, materials);
            return built;
        }

        // The manifest says how big each mesh is on each axis. Try the four quarter turns and
        // keep the one that fits every mesh, so a change in FBX axis settings can't go unnoticed.
        static Quaternion FindTurn(MeshEntry[] entries, Dictionary<string, GameObject> models)
        {
            var measured = entries.ToDictionary(e => e.id, e => Measure(models[e.id]));
            var best = Quaternion.identity;
            var bestError = float.MaxValue;
            for (var quarter = 0; quarter < 4; quarter++)
            {
                var turn = Quaternion.Euler(0f, 90f * quarter, 0f);
                var error = entries.Sum(e => Misfit(e, measured[e.id], turn));
                if (error < bestError - 0.001f)
                {
                    best = turn;
                    bestError = error;
                }
            }
            foreach (var entry in entries)
                if (Misfit(entry, measured[entry.id], best) > 0.02f)
                    problems.Add(entry.name + " is a different size or shape in Unity than in Unreal. Check it by eye.");
            if (best != Quaternion.identity)
                problems.Add("The meshes needed a turn of " + best.eulerAngles.y + " degrees to match Unreal. It was applied.");
            return best;
        }

        static Bounds Measure(GameObject model)
        {
            var copy = UnityEngine.Object.Instantiate(model);
            try
            {
                copy.transform.position = Vector3.zero;
                var renderers = copy.GetComponentsInChildren<MeshRenderer>()
                    .Where(r => !CollisionName.IsMatch(r.name)).ToArray();
                var levels = LevelsOf(copy, renderers);
                renderers = renderers.Where(r => levels[r] == 0).ToArray();
                if (renderers.Length == 0) return new Bounds();
                var bounds = renderers[0].bounds;
                foreach (var renderer in renderers) bounds.Encapsulate(renderer.bounds);
                return bounds;
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(copy);
            }
        }

        // Largest difference between the two boxes, as a share of the mesh's longest side.
        static float Misfit(MeshEntry entry, Bounds measured, Quaternion turn)
        {
            var size = ToVector(entry.boundsSize);
            var turned = turn * measured.size;
            turned = new Vector3(Mathf.Abs(turned.x), Mathf.Abs(turned.y), Mathf.Abs(turned.z));
            var centre = turn * measured.center - ToVector(entry.boundsCenter);
            var sides = turned - size;
            var longest = Mathf.Max(size.x, size.y, size.z, 0.001f);
            return Mathf.Max(Largest(centre), Largest(sides)) / longest;
        }

        static float Largest(Vector3 v)
        {
            return Mathf.Max(Mathf.Abs(v.x), Mathf.Abs(v.y), Mathf.Abs(v.z));
        }

        static BuiltMesh BuildPrefab(
            MeshEntry entry, GameObject model, Quaternion turn, Dictionary<string, Material> materials)
        {
            var built = new BuiltMesh { entry = entry };
            var holder = new GameObject(entry.name);
            try
            {
                var turner = new GameObject("Model").transform;
                turner.SetParent(holder.transform, false);
                turner.localRotation = turn;
                var body = UnityEngine.Object.Instantiate(model, turner, false);
                body.name = entry.name;
                var levels = LevelsOf(body, body.GetComponentsInChildren<MeshRenderer>());
                foreach (var group in body.GetComponentsInChildren<LODGroup>())
                    UnityEngine.Object.DestroyImmediate(group);

                var visible = new List<MeshRenderer>();
                var hasCollision = false;
                foreach (var renderer in body.GetComponentsInChildren<MeshRenderer>())
                {
                    if (!CollisionName.IsMatch(renderer.name))
                    {
                        visible.Add(renderer);
                        continue;
                    }
                    var part = renderer.gameObject;
                    if (!entry.complexCollision)
                    {
                        var shape = part.AddComponent<MeshCollider>();
                        shape.sharedMesh = part.GetComponent<MeshFilter>().sharedMesh;
                        shape.convex = true;
                        hasCollision = true;
                    }
                    UnityEngine.Object.DestroyImmediate(renderer);
                    UnityEngine.Object.DestroyImmediate(part.GetComponent<MeshFilter>());
                }
                if (visible.Count == 0)
                    throw new InvalidDataException(entry.name + " has no visible geometry in its FBX file.");

                foreach (var renderer in visible)
                {
                    var slots = SlotsOf(entry, renderer.sharedMaterials);
                    built.slots.Add(slots);
                    renderer.sharedMaterials = Pick(slots, entry.slotMaterials, entry.slotMaterials, materials);
                }

                AddLods(entry, holder, visible, levels);
                if (!hasCollision)
                {
                    // Walk on the mesh itself. Rooms and tubes need this, because a convex shape
                    // would fill them in. The lightest level of detail keeps it cheap.
                    var last = visible.Max(r => levels[r]);
                    foreach (var part in visible.Where(r => levels[r] == last))
                        part.gameObject.AddComponent<MeshCollider>().sharedMesh =
                            part.GetComponent<MeshFilter>().sharedMesh;
                }
                built.prefab = PrefabUtility.SaveAsPrefabAsset(holder, Root + "/Prefabs/" + entry.id + ".prefab");
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(holder);
            }
            return built;
        }

        static void AddLods(
            MeshEntry entry, GameObject holder, List<MeshRenderer> visible, Dictionary<Renderer, int> indexes)
        {
            var levels = visible.GroupBy(r => indexes[r]).OrderBy(g => g.Key).ToArray();
            if (levels.Length < entry.lodCount)
                problems.Add(entry.name + " has " + entry.lodCount + " levels of detail in Unreal, but "
                    + levels.Length + " arrived.");
            if (levels.Length < 2) return;

            var lods = new LOD[levels.Length];
            var previous = 1f;
            for (var i = 0; i < levels.Length; i++)
            {
                // A Unity level lasts until the size at which Unreal starts the next one.
                float height;
                if (i == levels.Length - 1) height = 0.005f;
                else if (i + 1 < entry.lodScreenSizes.Length) height = entry.lodScreenSizes[i + 1];
                else height = previous * 0.5f;
                height = Mathf.Clamp(height, 0.001f, previous * 0.95f);
                previous = height;
                lods[i] = new LOD(height, levels[i].Cast<Renderer>().ToArray());
            }
            var group = holder.AddComponent<LODGroup>();
            group.SetLODs(lods);
            group.RecalculateBounds();
        }

        // Unity may already have grouped the levels on import. If not, go by the names.
        static Dictionary<Renderer, int> LevelsOf(GameObject body, MeshRenderer[] renderers)
        {
            var levels = renderers.ToDictionary(r => (Renderer)r, r => LodIndex(r.transform));
            foreach (var group in body.GetComponentsInChildren<LODGroup>())
            {
                var lods = group.GetLODs();
                for (var i = lods.Length - 1; i >= 0; i--)
                    foreach (var renderer in lods[i].renderers)
                        if (renderer != null && levels.ContainsKey(renderer)) levels[renderer] = i;
            }
            return levels;
        }

        static int LodIndex(Transform part)
        {
            for (; part != null; part = part.parent)
            {
                var match = LodName.Match(part.name);
                if (match.Success) return int.Parse(match.Groups[1].Value);
            }
            return 0;
        }

        // FBX does not promise to keep the slot order, so match the slots by material name.
        static int[] SlotsOf(MeshEntry entry, Material[] imported)
        {
            var slots = new int[imported.Length];
            for (var i = 0; i < imported.Length; i++)
            {
                var name = imported[i] != null ? imported[i].name : "";
                var found = Array.IndexOf(entry.slotNames, name);
                if (found < 0)
                {
                    found = Mathf.Min(i, entry.slotNames.Length - 1);
                    if (entry.slotNames.Length > 1)
                        problems.Add(entry.name + ": could not match the material \"" + name
                            + "\" by name, so its place in the list was used.");
                }
                slots[i] = found;
            }
            return slots;
        }

        static Material[] Pick(
            int[] slots, string[] wanted, string[] fallback, Dictionary<string, Material> materials)
        {
            return slots.Select(slot =>
            {
                Material material = null;
                if (slot >= 0 && slot < wanted.Length) materials.TryGetValue(wanted[slot], out material);
                if (material == null && slot >= 0 && slot < fallback.Length)
                    materials.TryGetValue(fallback[slot], out material);
                return material;
            }).ToArray();
        }

        // ---------------------------------------------------------------- scene

        static GameObject BuildScene(
            Manifest manifest, Dictionary<string, BuiltMesh> meshes, Dictionary<string, Material> materials)
        {
            var scene = EditorSceneManager.GetActiveScene();
            foreach (var old in scene.GetRootGameObjects().Where(o => o.name == SceneRootName))
                Undo.DestroyObjectImmediate(old);
            var root = new GameObject(SceneRootName);
            Undo.RegisterCreatedObjectUndo(root, "Import Dendera");

            var groups = new Dictionary<string, Transform>();
            for (var i = 0; i < manifest.instances.Length; i++)
            {
                var entry = manifest.instances[i];
                if (i % 50 == 0) Progress("Placing", entry.name, i, manifest.instances.Length);
                var mesh = meshes[entry.mesh];
                var placed = (GameObject)PrefabUtility.InstantiatePrefab(mesh.prefab);
                placed.name = entry.name;
                placed.transform.SetParent(Group(root.transform, entry.group, groups), false);
                placed.transform.localPosition = ToVector(entry.position);
                placed.transform.localRotation = ToRotation(entry.rotation);
                placed.transform.localScale = ToVector(entry.scale);

                if (!entry.materials.SequenceEqual(mesh.entry.slotMaterials))
                {
                    var renderers = placed.GetComponentsInChildren<MeshRenderer>();
                    for (var r = 0; r < renderers.Length; r++)
                        renderers[r].sharedMaterials =
                            Pick(mesh.slots[r], entry.materials, mesh.entry.slotMaterials, materials);
                }
                if (!entry.movable)
                    foreach (var part in placed.GetComponentsInChildren<Transform>())
                        GameObjectUtility.SetStaticEditorFlags(part.gameObject,
                            StaticEditorFlags.ContributeGI | StaticEditorFlags.BatchingStatic
                            | StaticEditorFlags.OccluderStatic | StaticEditorFlags.OccludeeStatic
                            | StaticEditorFlags.ReflectionProbeStatic);
            }
            BuildLights(manifest.lights, root.transform);
            return root;
        }

        static Transform Group(Transform root, string path, Dictionary<string, Transform> groups)
        {
            if (string.IsNullOrEmpty(path)) return root;
            Transform found;
            if (groups.TryGetValue(path, out found)) return found;
            var cut = path.LastIndexOf('/');
            var parent = cut < 0 ? root : Group(root, path.Substring(0, cut), groups);
            var group = new GameObject(path.Substring(cut + 1)).transform;
            group.SetParent(parent, false);
            groups[path] = group;
            return group;
        }

        // Unreal and Unity measure brightness differently, so only the balance between lights of
        // one type is kept. Set the final levels in Bakery.
        static void BuildLights(LightEntry[] lights, Transform root)
        {
            if (lights.Length == 0) return;
            var parent = new GameObject("Lights").transform;
            parent.SetParent(root, false);
            var brightest = lights.GroupBy(l => l.type)
                .ToDictionary(g => g.Key, g => Mathf.Max(g.Max(l => l.intensity), 0.0001f));
            foreach (var entry in lights)
            {
                var light = new GameObject(entry.name).AddComponent<Light>();
                light.transform.SetParent(parent, false);
                light.transform.localPosition = ToVector(entry.position);
                // Unreal lights shine along their X axis, which is -X here. Unity's shine along Z.
                light.transform.localRotation =
                    ToRotation(entry.rotation) * Quaternion.LookRotation(Vector3.left, Vector3.up);
                light.type = (LightType)Enum.Parse(typeof(LightType), entry.type);
                light.color = new Color(entry.color[0], entry.color[1], entry.color[2]);
                light.intensity = BrightestLight * entry.intensity / brightest[entry.type];
                if (light.type != LightType.Directional) light.range = entry.range;
                if (light.type == LightType.Spot)
                {
                    light.spotAngle = entry.outerAngle;
                    light.innerSpotAngle = entry.innerAngle;
                }
                light.lightmapBakeType = LightmapBakeType.Baked;
                light.shadows = LightShadows.Soft;
            }
        }

        // ---------------------------------------------------------------- helpers

        static void WriteIfChanged(string path, byte[] bytes)
        {
            if (File.Exists(path) && File.ReadAllBytes(path).SequenceEqual(bytes)) return;
            File.WriteAllBytes(path, bytes);
        }

        static void Progress(string stage, string item, int done, int total)
        {
            if (EditorUtility.DisplayCancelableProgressBar("Importing Dendera: " + stage, item, (float)done / total))
                throw new OperationCanceledException("The import was cancelled. Run it again to finish.");
        }

        static byte ToByte(float value)
        {
            return (byte)Mathf.RoundToInt(Mathf.Clamp01(value) * 255f);
        }

        static Vector3 ToVector(float[] v)
        {
            return new Vector3(v[0], v[1], v[2]);
        }

        static Quaternion ToRotation(float[] q)
        {
            return new Quaternion(q[0], q[1], q[2], q[3]).normalized;
        }

        static Color ToColor(float[] c)
        {
            return new Color(c[0], c[1], c[2], c[3]);
        }
    }
}
