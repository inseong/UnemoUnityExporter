"""Create a disposable Unity 6 project, export real assets, and verify the optional v2 records."""
import argparse
from collections import Counter
import hashlib
import json
from pathlib import Path
import shutil
import struct
import subprocess
import tempfile
import zlib
from zipfile import ZipFile


def verify(package, extras=False):
    with ZipFile(package) as archive:
        manifest = json.loads(archive.read("manifest.json"))

        def blob(desc):
            key = desc["blob"]
            content = archive.read("blobs/" + key)
            assert hashlib.sha256(content).hexdigest() == key
            if "byteLength" in desc:
                assert len(content) == desc["byteLength"]
            return content

        def audit(value):
            if isinstance(value, list):
                for child in value:
                    audit(child)
            elif isinstance(value, dict):
                if "byteLength" in value:
                    blob(value)
                else:
                    for child in value.values():
                        audit(child)

        assert manifest["version"] == 2 and not manifest["includesScriptSources"]
        assert not any(r["path"].endswith(".cs") for r in manifest["assets"])
        features = []
        for r in manifest["assets"]:
            for f in r["features"]:
                assert f["version"] == 1 and not f["required"]
                d = json.loads(blob(f))
                audit(d)
                features.append((r["path"], f, d))

        def select(kind, path=None):
            return [(f, d) for p, f, d in features if f["kind"] == kind and (path is None or p.endswith(path))]

        def one(kind, path=None):
            (_, data), = select(kind, path)
            return data

        assert len(json.loads(blob(manifest["projectFeatures"][0]))["collisionMasks"]) == 32
        fields = {v["path"]: v for v in one("data", "/A.asset")["fields"]}
        assert fields["first"]["id"] == fields["shared"]["id"] == fields["first.next"]["id"]
        assert fields["first.text"]["value"] == "한글"
        assert [fields[f"ordered.Array.data[{i}]"]["value"] for i in range(3)] == [3, 1, 4]
        (b, _), = select("data", "/B.asset")
        assert fields["other"]["value"] == b["sourceId"]
        data = one("skinMesh")
        assert blob(data["counts"]) == bytes([1, 1, 1])
        assert struct.unpack("<3f", blob(data["weights"])) == (1, 1, 1)
        shape, = data["blendShapes"]
        assert shape["name"] == "Smile" and struct.unpack_from("<3f", blob(shape["frames"][0]["positions"])) == (0, 0, 1)
        skins = select("skin", "/Main.unity")
        assert len(skins) == 2 and len({f["sourceId"] for f, _ in skins}) == 2
        assert len({d["bones"][0]["node"] for _, d in skins}) == 2
        nodes = one("objectBindings", "/Main.unity")["nodes"]
        components = {c["id"] for n in nodes for c in n["components"]}
        assert all(d["bones"][0]["id"] in components for _, d in skins)
        controller = one("controller")
        tree, = controller["blendTrees"].values()
        motions = [c["motion"] for c in tree["children"]]
        clips = select("clip", "/Motions.asset")
        assert len({d["name"] for _, d in clips}) == 1
        assert len(set(motions)) == 2 and set(motions) == {f["sourceId"] for f, _ in clips}
        assert any(d["events"] and d["events"][0]["time"] == 0.5 for _, d in clips)
        poses = [b for _, d in select("animator") for b in d.get("bakedClips", [])]
        assert poses and all(p["footIK"] for p in poses)
        assert any(struct.unpack_from("<f", blob(p["chunks"][0]["localTRS"]), (6 * 2 + 1) * 40)[0] > 0.9 for p in poses)
        baked = one("material", "/Static.mat")["bakedColor"]
        png = blob(baked["image"])
        assert png.startswith(b"\x89PNG\r\n\x1a\n")
        offset, compressed = 8, bytearray()
        while offset < len(png):
            length, tag = struct.unpack_from(">I4s", png, offset)
            if tag == b"IDAT":
                compressed.extend(png[offset+8:offset+8+length])
            offset += length + 12
        # All PNG row filters predict zero for the first pixel of the first row.
        assert zlib.decompress(compressed)[1:5] == bytes([0, 255, 0, 255])
        data = one("terrainData")
        assert struct.unpack_from("<f", blob(data["heights"][0]), (3 * 33 + 7) * 4)[0] > 0.499
        assert blob(data["surfacePresent"][0])[7 * 32 + 3] == 0
        assert struct.unpack_from("<2f", blob(data["alphas"][1]), ((45 - 32) * 64 + 6) * 8) == (0, 1)
        cells = [c for page in one("tilemap")["cellPages"] for c in json.loads(blob(page))]
        assert {tuple(c["cell"]) for c in cells} == {(-3,4,0), (11,0,0)}
        assert all(c["collider"] == "Grid" for c in cells)
        nav = one("navMeshData")
        assert nav["areas"]["shape"][0] > 0 and nav["triangles"]["shape"][0] == 3 * nav["areas"]["shape"][0]
        widget, = [d for _, d in select("ui") if d["type"] == "UnityEngine.UI.Button"]
        assert any(row.get("value") == "Play" for row in widget["fields"])
        group, = [d for _, d in select("ui", "/Main.unity") if d["type"] == "UnityEngine.CanvasGroup"]
        settings = {row["path"]: row.get("value") for row in group["fields"]}
        assert settings["m_Alpha"] == .375 and settings["m_Interactable"] is False
        assert settings["m_BlocksRaycasts"] is False and settings["m_IgnoreParentGroups"] is True
        assert any(d["anchorMax"][0] > .79 and d["anchorMin"][1] > .19 for _, d in select("rectTransform"))
        sheet = one("particleFlipbook")
        assert sheet["grid"] == [4,4] and sheet["camera"] in components
        if extras:
            table = one("localization", "/Korean.asset")
            assert table["locale"] == "ko" and table["entries"][0]["text"] == "반가워요 {player}"
            assert table["entries"][0]["smart"] and ord("반") in table["codePoints"]
            rules = one("tile", "/Neighbor.asset")["rules"]
            assert [-1,0,0] in rules[0]["offsets"] and 1 in rules[0]["neighbors"]
            animation = one("tile", "/Animated.asset")
            assert animation["m_MinSpeed"] == 3 and len(animation["frames"]) == 2
            shots = one("cameraSamples", "/Shots.unity")
            clock = [t for desc in shots["timeChunks"] for (t,) in struct.iter_unpack("<d", blob(desc))]
            poses = [v for desc in shots["outputs"][0]["chunks"] for v in struct.iter_unpack("<12f", blob(desc))]
            cut = clock.index(0.5)
            assert abs(poses[cut-1][0] - 2) < .01 and abs(poses[cut][0] - 6) < .01
            assert abs(poses[cut-1][7] - 40) < .01 and abs(poses[cut][7] - 60) < .01
        director = one("director", "/Main.unity")
        assert director["tracks"][0]["target"] in components
        camera = one("cameraSamples", "/Main.unity")
        assert camera["blendApplied"] and len(camera["outputs"]) == 1
        times = [t for desc in camera["timeChunks"] for (t,) in struct.iter_unpack("<d", blob(desc))]
        frames = [v for desc in camera["outputs"][0]["chunks"] for v in struct.iter_unpack("<12f", blob(desc))]
        assert times == sorted(set(times)) and abs(times[-1] - 1) < 1e-9
        cut = times.index(0.5)
        assert abs(times[cut - 1] - 0.499999) < 1e-9
        assert abs(frames[0][7] - 40) < .1 and abs(frames[cut - 1][7] - 60) < .1
        assert abs(frames[cut][7] - 44) < .1 and abs(frames[-2][7] - 64) < .1
        failures = [d for d in manifest["diagnostics"] if d["status"] == "unsupported"]
        assert not failures, failures
        print("PASS", dict(Counter(f["kind"] for _, f, _ in features)))


def run(project, editor, extras):
    scripts = Path(__file__).resolve().parent
    for directory in ("Assets/Editor", "Packages", "ProjectSettings"):
        (project / directory).mkdir(parents=True, exist_ok=True)
    shutil.copy(scripts / "FeatureFixture.cs", project / "Assets")
    shutil.copy(scripts / "FeatureProbe.cs", project / "Assets/Editor")
    version = editor.parent.parent.name
    (project / "ProjectSettings/ProjectVersion.txt").write_text("m_EditorVersion: " + version + "\n")
    modules = ("animation", "physics", "terrain", "terrainphysics", "tilemap", "audio", "director", "ai", "particlesystem")
    deps = {"com.unity.modules." + key: "1.0.0" for key in modules}
    bundled = editor.parent / "Data/Resources/PackageManager/BuiltInPackages/com.unity.timeline/package.json"
    deps["com.unity.timeline"] = json.loads(bundled.read_bytes())["version"] if bundled.exists() else "1.8.7"
    ugui = bundled.parents[1] / "com.unity.ugui/package.json"
    deps["com.unity.ugui"] = json.loads(ugui.read_bytes())["version"] if ugui.exists() else "2.0.0"
    deps["com.unemo.exporter"] = "file:" + scripts.parent.as_posix()
    if extras:
        registry = editor.parent / "Data/Resources/PackageManager/Editor/manifest.json"
        packages = json.loads(registry.read_bytes())["packages"]
        for name in ("com.unity.localization", "com.unity.2d.tilemap.extras"):
            deps[name] = packages[name]["minimumVersion"]
        deps["com.unity.cinemachine"] = "3.1.5"
        shutil.copy(scripts / "OptionalProbe.cs", project / "Assets/Editor")
    (project / "Packages/manifest.json").write_text(json.dumps({"dependencies": deps}))
    log = project / "export.log"
    result = subprocess.run([editor, "-batchmode", "-quit", "-projectPath", project,
                             "-executeMethod", "FeatureProbe.Run", "-logFile", log], timeout=600)
    if result.returncode:
        raise RuntimeError(f"Unity exited {result.returncode}: {log.read_text(errors='replace')[-6000:]}")
    verify(project / "fixture.unemopkg", extras)


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--unity", type=Path, required=True)
    parser.add_argument("--extras", action="store_true", help="exercise Localization and 2D Tilemap Extras packages")
    parser.add_argument("--artifacts", type=Path, help="keep the project and log in a new directory")
    args = parser.parse_args()
    if args.artifacts:
        args.artifacts.mkdir(parents=True, exist_ok=False)
        run(args.artifacts.resolve(), args.unity.resolve(), args.extras)
    else:
        with tempfile.TemporaryDirectory() as directory:
            run(Path(directory), args.unity.resolve(), args.extras)
