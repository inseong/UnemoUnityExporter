# Unemo Project Exporter

Export saved Unity scenes, prefabs, meshes, materials, textures and sprites to a portable `.unemopkg` for UnemoEditor. The exporter runs in the Unity Editor. Unity 6.0 or newer is required.

## Install in Unity

1. Open **Edit → Project Settings → Package Manager → Scoped Registries**.
2. Add a registry named **OpenUPM** with URL `https://package.openupm.com` and scope `com.unemo.exporter`.
3. In **Window → Package Management → Package Manager**, choose **+ → Install package by technical name**. Enter `com.unemo.exporter`. Enter `1.0.0` to pin the first release.

To install the tagged release directly, choose **Install package from git URL** and enter `https://github.com/inseong/UnemoUnityExporter.git#v1.0.0`.

For a local checkout, use **Install package from disk** and select the root `package.json`.

## Export and open

Use **Tools → Unemo → Export Project...** to include supported assets under `Assets`, including unused prefabs. For a selection, highlight files or folders in the Project window and choose **Tools → Unemo → Export Selected Assets...**. Both modes include the referenced assets required by the export.

Open **File → Import Unemo Package...** in a compatible UnemoEditor build. Choose the scenes and assets to import into a new or existing project. The package records warnings for unsupported assets and components. Static scene appearance, prefab links and basic Canvas graphics are supported. Custom scripts, skeletal animation, terrain, tilemaps and particle simulation require additional porting.

For batch export, run the Unity Editor with `-batchmode -quit -projectPath <project> -executeMethod Unemo.Export.Exporter.Batch -unemoOutput <output.unemopkg> -logFile <export.log>`.
