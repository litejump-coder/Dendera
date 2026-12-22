# Unreal to Unity port

Two scripts that carry the Dendera level from Unreal into Unity: one exports from Unreal, the other rebuilds it in Unity. Run them again after a change in Unreal and Unity is updated.

**Status:** the calculations and the export flow pass automated tests, and the Unity script compiles against Unity 2021.1's libraries. Neither script has been run inside the real Unreal or Unity editor yet.

## Export from Unreal

1. In **Edit > Plugins**, switch on **Python Editor Script Plugin** and **glTF Exporter**, then restart Unreal.
2. Open the level.
3. For the first test, select one pod and something lopsided beside it, such as a chair. The lopsided object lets Unity check which way round everything faces.
4. In the **Cmd** box at the bottom of the editor, enter this with your own path:

   `py "C:/path/to/unreal_to_unity/unreal/dendera_export.py" --selected`

   Leave out `--selected` to export the whole level.

The files go to `Saved/DenderaBridge` in the Unreal project. Nothing in the project itself changes.

| Option | What it does |
| --- | --- |
| `--selected` | Exports only the selected actors |
| `--bake-size 1024` | Sets the baked texture size (default 2048) |
| `--out "D:/Export"` | Writes to another folder |

Give an actor the tag `NoUnity` to leave it out, for example a sky sphere.

## Import into Unity

1. Copy `unity/Editor/DenderaImporter.cs` into a folder named `Editor` under `Assets`.
2. Open the scene to build in, then choose **Dendera > Import Unreal Export...** and pick the `DenderaBridge` folder.
3. Read the Console. Anything that did not carry across is listed as a warning.

For VRChat, use a world project on Unity 2022.3.22f1. The script uses the Standard shader there, and Lit in a URP project.

The import replaces the object named `Dendera (generated)` and the files in `Assets/DenderaBridge`. Keep your own additions outside both, or the next import removes them.

## What carries across

| Part | Result in Unity |
| --- | --- |
| Meshes | One prefab each, with levels of detail |
| Nanite meshes | The non-Nanite version, so check that it looks good first |
| Repeated and instanced meshes | One prefab placed many times |
| Collision | Simple shapes, or the mesh itself where Unreal uses complex collision |
| Materials | Baked to colour, metal, smoothness, normal, occlusion and glow textures |
| Outliner folders | Matching groups |
| Point, spot and directional lights | Placed and set to Baked, but brightness needs setting again |
| Lightmap UVs | Kept, or made by Unity if missing |

Not carried: Blueprint logic, multiplayer, sky light and fog, particles, decals, landscapes, spline meshes, and materials that move or change with the view.

## Tests

`python3 -m unittest discover unreal_to_unity/tests`
