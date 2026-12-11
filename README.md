# Unemo Project Exporter

Export saved Unity scenes, prefabs, meshes, materials, textures and sprites to a portable `.unemopkg` for UnemoEditor. The exporter runs in the Unity Editor. Unity 6.0 or newer is required.

## Install in Unity

1. Open **Edit → Project Settings → Package Manager → Scoped Registries**.
2. Add a registry named **OpenUPM** with URL `https://package.openupm.com` and scope `com.unemo.exporter`.
3. In **Window → Package Management → Package Manager**, choose **+ → Install package by technical name**. Enter `com.unemo.exporter`. Enter `1.0.0` to pin the first release.

To install the tagged release directly, choose **Install package from git URL** and enter `https://github.com/inseong/UnemoUnityExporter.git#v1.0.0`.

For a local checkout, use **Install package from disk** and select the root `package.json`.

## Versioning

Use three numbers in `package.json`. A public release called `1.2` is recorded as `1.2.0`.

- For an internal improvement, increment the third number by one. For example, `1.1.3` becomes `1.1.4`.
- When publishing an update, increment the second number and reset the third to zero. For example, the public release after `1.1.4` is `1.2.0`.
- The project owner chooses the first number. When the exporter's architecture changes fundamentally, explain the impact and recommend a major version for the owner's decision. A new major series starts at `2.0.0`, for example.

The `.unemopkg` format and its feature records have their own version numbers for reader compatibility.

## Export and open

Use **Tools → Unemo → Export Project...** for the saved project or highlight files and folders under `Assets` and choose **Tools → Unemo → Export Selected Assets...**. Both commands collect original files, their available Unity `.meta` files and AssetDatabase dependencies, including serialized script fields.

With C# source enabled, project scripts mentioning `Resources` also include prefabs, textures, sprites, fonts and TMP font assets in project `Resources` folders. This supports keys assembled during play. Select other files loaded solely by code explicitly.

Exporter 1.1.3 records Canvas sorting overrides, sprite borders and RawImage textures. Importers can use these with the exported RectTransform anchors, offsets and pivot to lay out overlay UI at the target resolution.

Exporter 1.1.4 also writes each `CanvasGroup` as a `ui` feature record. Its serialized fields preserve group opacity, interactability, raycast blocking and the option to ignore parent groups.

Choose **Include C# source** or **Omit C# source**. Both choices preserve MonoBehaviour types, component and node IDs, field values and serialized object references.

For large selections, the exporter visits each source asset once, including when dependencies form a cycle. It schedules AssetDatabase work in slices targeting 8 ms per editor update and runs hashing and ZIP compression on a background worker. Opening a large scene or reading a single mesh can take longer than one slice. Use Unity's **Progress** window to cancel. Canceling preserves any existing package at the destination.

Open **File → Import Unemo Package...** in a v2-compatible UnemoEditor. It converts supported visuals and archives the selected originals under `.nemo/imports/<project ID>/sources/`, outside the engine's script compilation directory. The import report links each script binding to an engine node. Source files can be skipped globally or individually. Unity gameplay code still requires porting. The updated importer also reads v1 packages.

For batch export, run the Unity Editor with `-batchmode -quit -projectPath <project> -executeMethod Unemo.Export.Exporter.Batch -unemoOutput <output.unemopkg> -logFile <export.log>`. Add `-unemoNoScriptSources` to omit C# source. Editor tools can call `Exporter.StartExport(destination, selectedPaths, includeScriptSources)` and monitor or cancel its Unity Progress ID. `Exporter.Export` remains synchronous for batch integrations.

### Animation, world and gameplay data

The same selection and batch commands now write versioned feature records alongside the existing v2 assets. They carry animation and skinning, camera sequences, materials and shader graphs, ScriptableObjects, terrain, tilemaps, fonts, UI, physics, input, audio, navigation, particles and localization. Unity modules and installed package types determine which extractors run. A v2 importer can continue to use the original scene, mesh, material and source records. Engine playback support depends on the feature handlers in that importer.

Select a prefab or scene with the target Animator to include character-specific humanoid and foot-IK samples. Selecting a clip alone preserves its curves and events. Directors with bound cameras include final lens and pose samples on both sides of shot boundaries. Gameplay cameras retain their tracking settings.

Particle emitters retain their simulation settings. For fixed-view effects, add `-unemoBakeParticles` to batch export or pass `bakeParticles: true` as the fourth argument to `Export` or `StartExport`. Each selected scene needs a single enabled camera tagged `MainCamera` to produce these sheets. The exporter samples a private preview and reports the camera, projection and random seed.

The package layout, units, binary arrays and loss diagnostics are in the [feature record reference](Documentation~/feature-records.md). Run the Unity integration fixture from the package checkout with `python Tests~/verify_features.py --unity "<path to Unity.exe>"`. Add `--extras` to exercise Localization and 2D Tilemap Extras.
