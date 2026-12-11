using System;
using System.Collections.Generic;
using System.Linq;
using Newtonsoft.Json.Linq;
using UnityEngine;
#if UNEMO_AI
using UnityEngine.AI;
#endif
#if UNEMO_TILEMAP
using UnityEngine.Tilemaps;
#endif

namespace Unemo.Export
{
    public sealed partial class Exporter
    {
#if UNEMO_TERRAIN
        IEnumerable<int> TerrainAsset(TerrainData t, Record owner, JObject data)
        {
            data["size"] = V(t.size); data["origin"] = "corner"; data["axisOrder"] = "z,x,layer";
            data["layers"] = new JArray(t.terrainLayers.Select(l => Target(l, owner)));
            int height = t.heightmapResolution, holes = t.holesResolution;
            data["heightResolution"] = height; data["holeResolution"] = holes;
            data["alphaSize"] = new JArray(t.alphamapWidth, t.alphamapHeight);
            var heights = new JArray(); var masks = new JArray(); var splats = new JArray();
            data["heights"] = heights; data["surfacePresent"] = masks; data["alphas"] = splats;
            for (int z = 0; z < height; z += 32)
            {
                int rows = Math.Min(32, height - z);
                heights.Add(Numeric(t.GetHeights(0, z, height, rows), "f32", rows, height));
                yield return 0;
            }
            for (int z = 0; z < holes; z += 32)
            {
                int rows = Math.Min(32, holes - z);
                masks.Add(Numeric(t.GetHoles(0, z, holes, rows), "u8", rows, holes));
                yield return 0;
            }
            for (int z = 0; t.alphamapLayers > 0 && z < t.alphamapHeight; z += 32)
            {
                int rows = Math.Min(32, t.alphamapHeight - z);
                splats.Add(Numeric(t.GetAlphamaps(0, z, t.alphamapWidth, rows), "f32", rows, t.alphamapWidth, t.alphamapLayers));
                yield return 0;
            }
            data["treePrototypes"] = new JArray(t.treePrototypes.Select(p => new JObject {
                ["prefab"] = Target(p.prefab, owner), ["bendFactor"] = p.bendFactor }));
            var trees = t.treeInstances;
            var transforms = new float[trees.Length, 6]; var indices = new int[trees.Length];
            var colors = new byte[trees.Length, 8];
            for (int i = 0; i < trees.Length; i++)
            {
                var tree = trees[i]; var p = tree.position; indices[i] = tree.prototypeIndex;
                transforms[i,0]=p.x; transforms[i,1]=p.y; transforms[i,2]=p.z;
                transforms[i,3]=tree.rotation; transforms[i,4]=tree.widthScale; transforms[i,5]=tree.heightScale;
                for (int c = 0; c < 4; c++) { colors[i,c] = tree.color[c]; colors[i,c+4] = tree.lightmapColor[c]; }
            }
            data["treeTransforms"] = Numeric(transforms, "f32", trees.Length, 6);
            data["treeIndices"] = Numeric(indices, "i32", trees.Length);
            data["treeColors"] = Numeric(colors, "u8", trees.Length, 8);
            data["detailSize"] = new JArray(t.detailWidth, t.detailHeight);
            data["detailPatchSize"] = t.detailResolutionPerPatch;
            data["scatterMode"] = t.detailScatterMode.ToString();
            var details = new JArray(); data["details"] = details;
            var prototypes = t.detailPrototypes;
            for (int i = 0; i < prototypes.Length; i++)
            {
                var p = prototypes[i];
                var density = new JArray(); var patches = new JArray();
                details.Add(new JObject { ["prefab"] = Target(p.prototype, owner), ["texture"] = Target(p.prototypeTexture, owner),
                    ["mode"] = p.renderMode.ToString(), ["seed"] = p.noiseSeed, ["noiseSpread"] = p.noiseSpread,
                    ["minWidth"] = p.minWidth, ["maxWidth"] = p.maxWidth, ["minHeight"] = p.minHeight, ["maxHeight"] = p.maxHeight,
                    ["healthy"] = V(p.healthyColor), ["dry"] = V(p.dryColor), ["density"] = density, ["patches"] = patches });
                for (int z = 0; z < t.detailHeight; z += 32)
                {
                    int rows = Math.Min(32, t.detailHeight - z);
                    density.Add(Numeric(t.GetDetailLayer(0, z, t.detailWidth, rows, i), "i32", rows, t.detailWidth));
                    yield return 0;
                }
                for (int z = 0; z < t.detailPatchCount; z++)
                for (int x = 0; x < t.detailPatchCount; x++)
                {
                    var instances = t.ComputeDetailInstanceTransforms(x, z, i, 1f, out _);
                    if (instances.Length > 0)
                    {
                        var a = new float[instances.Length, 6];
                        for (int j = 0; j < instances.Length; j++)
                        {
                            var s = instances[j];
                            a[j,0]=s.posX; a[j,1]=s.posY; a[j,2]=s.posZ;
                            a[j,3]=s.rotationY; a[j,4]=s.scaleXZ; a[j,5]=s.scaleY;
                        }
                        patches.Add(new JObject { ["patch"] = new JArray(x,z), ["instances"] = Numeric(a, "f32", instances.Length, 6) });
                    }
                    yield return 0;
                }
            }
        }
#endif

#if UNEMO_TILEMAP
        void TileRules(TileBase tile, Record owner, JObject data)
        {
            if (Member(tile, "m_AnimatedSprites") is Sprite[] sequence)
            {
                data["frames"] = new JArray(sequence.Select(s => Target(s, owner)));
                foreach (string k in new[] { "m_MinSpeed", "m_MaxSpeed", "m_AnimationStartTime", "m_AnimationStartFrame" })
                    if (Member(tile, k) is object value) data[k] = new JValue(value);
            }
            if (!(Member(tile, "m_TilingRules") is System.Collections.IEnumerable source)) return;
            var rules = new JArray(); data["rules"] = rules;
            foreach (var rule in source)
            {
                var r = new JObject();
                foreach (string key in new[] { "m_Id", "m_RuleTransform", "m_Output", "m_ColliderType",
                    "m_RandomTransform", "m_MinAnimationSpeed", "m_MaxAnimationSpeed", "m_PerlinScale" })
                    if (Member(rule, key) is object value) r[key] = value.GetType().IsEnum ? new JValue(value.ToString()) : new JValue(value);
                if (Member(rule, "m_Neighbors") is IEnumerable<int> tests) r["neighbors"] = new JArray(tests);
                if (Member(rule, "m_NeighborPositions") is IEnumerable<Vector3Int> offsets)
                    r["offsets"] = new JArray(offsets.Select(V));
                if (Member(rule, "m_Sprites") is Sprite[] sprites) r["sprites"] = new JArray(sprites.Select(s => Target(s, owner)));
                rules.Add(r);
            }
        }

        IEnumerable<int> TilemapData(Tilemap map, Record owner, JObject data)
        {
            var bounds = map.cellBounds;
            data["origin"] = V(map.origin); data["size"] = V(map.size); data["anchor"] = V(map.tileAnchor);
            data["color"] = V(map.color); data["orientation"] = map.orientation.ToString();
            data["orientationMatrix"] = Matrix(map.orientationMatrix); data["animationFrameRate"] = map.animationFrameRate;
            var grid = map.layoutGrid;
            if (grid) { data["layout"] = grid.cellLayout.ToString(); data["swizzle"] = grid.cellSwizzle.ToString();
                data["cellSize"] = V(grid.cellSize); data["gap"] = V(grid.cellGap); }
            var pages = new JArray(); data["cellPages"] = pages;
            if (bounds.size.x <= 0 || bounds.size.y <= 0 || bounds.size.z <= 0) yield break;
            var end = bounds.max - Vector3Int.one;
            int count = map.GetTilesRangeCount(bounds.min, end);
            var positions = new Vector3Int[count]; var tiles = new TileBase[count];
            count = map.GetTilesRangeNonAlloc(bounds.min, end, positions, tiles);
            var page = new JArray();
            for (int i = 0; i < count; i++)
            {
                var p = positions[i];
                if (tiles[i]) page.Add(new JObject { ["cell"] = V(p), ["tile"] = Target(tiles[i], owner),
                    ["sprite"] = Target(map.GetSprite(p), owner), ["transform"] = Matrix(map.GetTransformMatrix(p)),
                    ["color"] = V(map.GetColor(p)), ["collider"] = map.GetColliderType(p).ToString(),
                    ["flags"] = (int)map.GetTileFlags(p), ["frameCount"] = map.GetAnimationFrameCount(p),
                    ["frame"] = map.GetAnimationFrame(p), ["animationTime"] = map.GetAnimationTime(p) });
                if (page.Count == 256 || i == count - 1)
                {
                    var bytes = System.Text.Encoding.UTF8.GetBytes(page.ToString(Newtonsoft.Json.Formatting.None));
                    pages.Add(Buffer(bytes, "utf8-json", bytes.Length));
                    page.Clear();
                    yield return 0;
                }
            }
        }
#endif

#if UNEMO_AI
        void NavGeometry(NavMeshData nav, JObject data)
        {
            // Triangulation is global. Subtract the already-loaded triangles with
            // multiplicity, even when another surface occupies the same position.
            var before = NavMesh.CalculateTriangulation();
            var existing = new Dictionary<(Vector3, Vector3, Vector3, int), int>();
            (Vector3, Vector3, Vector3, int) Triangle(NavMeshTriangulation t, int i) =>
                (t.vertices[t.indices[i*3]], t.vertices[t.indices[i*3+1]], t.vertices[t.indices[i*3+2]], t.areas[i]);
            for (int i = 0; i < before.areas.Length; i++)
            {
                var key = Triangle(before, i);
                existing.TryGetValue(key, out int n); existing[key] = n + 1;
            }
            var instance = NavMesh.AddNavMeshData(nav, Vector3.zero, Quaternion.identity);
            if (!instance.valid) throw new InvalidOperationException("NavMeshData could not be loaded.");
            NavMeshTriangulation after;
            try { after = NavMesh.CalculateTriangulation(); }
            finally { instance.Remove(); }
            var points = new List<Vector3>(); var areas = new List<int>();
            for (int i = 0; i < after.areas.Length; i++)
            {
                var key = Triangle(after, i);
                if (existing.TryGetValue(key, out int n))
                {
                    if (n == 1) existing.Remove(key); else existing[key] = n - 1;
                }
                else { points.Add(key.Item1); points.Add(key.Item2); points.Add(key.Item3); areas.Add(key.Item4); }
            }
            if (existing.Count != 0) throw new InvalidOperationException("Could not isolate navigation comparison geometry.");
            data["triangles"] = VectorBuffer(points.ToArray()); data["areas"] = Numeric(areas.ToArray(), "i32", areas.Count);
        }
#endif
    }
}
