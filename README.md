# Unemo Project Exporter

Export saved Unity scenes, prefabs, meshes, materials, textures and sprites to a portable `.unemopkg` for UnemoEditor. The exporter runs in the Unity Editor. Unity 6.0 or newer is required.

## Install in Unity

1. Open **Edit → Project Settings → Package Manager → Scoped Registries**.
2. Add a registry named **OpenUPM** with URL `https://package.openupm.com` and scope `com.unemo.exporter`.
3. In **Window → Package Management → Package Manager**, choose **+ → Install package by technical name**. Enter `com.unemo.exporter`. Enter `1.0.0` to pin the first release.

To install the tagged release directly, choose **Install package from git URL** and enter `https://github.com/inseong/UnemoUnityExporter.git#v1.0.0`.

For a local checkout, use **Install package from disk** and select the root `package.json`.

## Export and open

Use **Tools → Unemo → Export Project...** for the saved project or highlight files and folders under `Assets` and choose **Tools → Unemo → Export Selected Assets...**. In exporter 1.1, both commands collect original files, their available Unity `.meta` files and direct AssetDatabase dependencies transitively. This includes referenced package assets and assets used in serialized script fields. Add files referenced only by a string, reflection or ordinary C# code to the selection explicitly.

Choose **Include C# source** or **Omit C# source**. Both choices preserve MonoBehaviour types, component and node IDs, field values and serialized object references.

For large selections, the exporter visits each source asset once, including when dependencies form a cycle. It schedules AssetDatabase work in slices targeting 8 ms per editor update and runs hashing and ZIP compression on a background worker. Opening a large scene or reading a single mesh can take longer than one slice. Use Unity's **Progress** window to cancel. Canceling preserves any existing package at the destination.

Open **File → Import Unemo Package...** in a v2-compatible UnemoEditor. It converts supported visuals and archives the selected originals under `.nemo/imports/<project ID>/sources/`, outside the engine's script compilation directory. The import report links each script binding to an engine node. Source files can be skipped globally or individually. Unity gameplay code still requires porting. The updated importer also reads v1 packages.

For batch export, run the Unity Editor with `-batchmode -quit -projectPath <project> -executeMethod Unemo.Export.Exporter.Batch -unemoOutput <output.unemopkg> -logFile <export.log>`. Add `-unemoNoScriptSources` to omit C# source. Editor tools can call `Exporter.StartExport(destination, selectedPaths, includeScriptSources)` and monitor or cancel its Unity Progress ID. `Exporter.Export` remains synchronous for batch integrations.
