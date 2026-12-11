using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using JsonUtility = UnityEngine.JsonUtility;

namespace Unemo.Export
{
    // Only one worker owns the zip at a time. The editor stops producing payloads
    // while a batch is draining, so a slow disk cannot accumulate the whole project in RAM.
    internal sealed class PackageArchive : IDisposable
    {
        const long VisualLimit = 512L << 20;
        const long SourceLimit = 4L << 30;
        const long PackageLimit = 64L << 30;
        const int ManifestLimit = 128 << 20;
        const int MaxEntries = 400000;
        readonly string destination, temporary;
        readonly CancellationTokenSource cancellation = new CancellationTokenSource();
        readonly Dictionary<(string, string), (byte[] attributes, string[] materials)> prefabNodes = new Dictionary<(string, string), (byte[], string[])>();
        readonly HashSet<string> blobs = new HashSet<string>();
        readonly byte[] buffer = new byte[128 * 1024];
        readonly ZipArchive zip;
        readonly List<Action> pending = new List<Action>();
        Task worker = Task.CompletedTask;
        long pendingBytes, totalBytes;
        bool closed;

        internal PackageArchive(string path)
        {
            destination = Path.GetFullPath(path);
            if (!destination.EndsWith(".unemopkg", StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("Choose a .unemopkg output file.");
            Directory.CreateDirectory(Path.GetDirectoryName(destination));
            temporary = destination + "." + Guid.NewGuid().ToString("N") + ".tmp";
            zip = new ZipArchive(File.Open(temporary, FileMode.CreateNew), ZipArchiveMode.Create);
        }

        internal bool Full => pending.Count >= 64 || pendingBytes >= (16L << 20);
        internal bool Busy => !worker.IsCompleted;
        internal void Check() => worker.GetAwaiter().GetResult();
        internal void Cancel() => cancellation.Cancel();

        internal void Source(Record record, string physical)
        {
            pending.Add(() => {
                using (var file = File.OpenRead(physical)) record.blob = Blob(file, SourceLimit);
                if (File.Exists(physical + ".meta"))
                    using (var meta = File.OpenRead(physical + ".meta")) record.metaBlob = Blob(meta);
            });
        }

        internal void FilePayload(Record record, string physical)
        {
            pending.Add(() => { using (var input = File.OpenRead(physical)) record.blob = Blob(input); });
        }

        internal void Mesh(Record record, Geometry mesh)
        {
            pendingBytes += mesh.Size;
            pending.Add(() => {
                using (var stream = new MemoryStream((int)mesh.Size))
                {
                    mesh.Encode(stream, cancellation.Token);
                    stream.Position = 0;
                    record.blob = Blob(stream);
                }
            });
        }

        internal void Pixels(Record record, byte[] pixels, UnityEngine.Experimental.Rendering.GraphicsFormat format,
                             uint width, uint height)
        {
            pendingBytes += pixels.Length;
            pending.Add(() => {
                var png = UnityEngine.ImageConversion.EncodeArrayToPNG(pixels, format, width, height);
                using (var stream = new MemoryStream(png, false)) record.blob = Blob(stream);
            });
        }

        internal void Payload(Record record, byte[] bytes)
        {
            pendingBytes += bytes.Length;
            pending.Add(() => { using (var stream = new MemoryStream(bytes, false)) record.blob = Blob(stream); });
        }

        internal void Data(byte[] bytes, Action<string> setHash)
        {
            pendingBytes += bytes.Length;
            pending.Add(() => { using (var stream = new MemoryStream(bytes, false)) setHash(Blob(stream)); });
        }

        internal void FeaturePayload(Feature feature, Newtonsoft.Json.Linq.JObject data)
        {
            // Binary jobs queued first fill their descriptors before this JSON is written.
            pending.Add(() => {
                var bytes = Encoding.UTF8.GetBytes(data.ToString(Newtonsoft.Json.Formatting.None));
                using (var stream = new MemoryStream(bytes, false)) feature.blob = Blob(stream);
            });
        }

        internal void HierarchyPayload(Record record, Hierarchy hierarchy)
        {
            // The hierarchy now belongs to the worker and contains only DTOs.
            pendingBytes = long.MaxValue / 2;
            pending.Add(() => {
                var concrete = new List<Node>();
                for (int i = 0; i < hierarchy.nodes.Count; i++)
                {
                    cancellation.Token.ThrowIfCancellationRequested();
                    var node = hierarchy.nodes[i];
                    var materials = node.materials ?? Array.Empty<string>();
                    bool linked = prefabNodes.TryGetValue((node.prefab, node.prefabNode), out var original);
                    byte[] attributes = linked || record.kind == "prefab" ? node.InheritedAttributes() : null;
                    if (record.kind == "prefab") prefabNodes[(record.id, node.id)] = (attributes, materials);
                    if (!linked || !attributes.SequenceEqual(original.attributes)) { concrete.Add(node); continue; }
                    bool replace = !materials.SequenceEqual(original.materials);
                    hierarchy.instances.Add(new InstanceNode { ordinal = i, id = node.id, parent = node.parent,
                        prefab = node.prefab, prefabNode = node.prefabNode, name = node.name, position = node.position,
                        rotation = node.rotation, scale = node.scale, replaceMaterials = replace, materials = replace ? materials : null });
                }
                hierarchy.nodes = concrete;
                using (var data = new MemoryStream(Exporter.Json(hierarchy), false)) record.blob = Blob(data);
            });
        }

        string Blob(Stream input, long limit = VisualLimit)
        {
            if (input.Length > limit) throw new InvalidDataException($"Payload exceeds the {limit >> 20} MiB package entry limit.");
            string hash;
            using (var sha = SHA256.Create())
            {
                int n;
                while ((n = input.Read(buffer, 0, buffer.Length)) > 0)
                {
                    cancellation.Token.ThrowIfCancellationRequested();
                    sha.TransformBlock(buffer, 0, n, null, 0);
                }
                sha.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
                hash = BitConverter.ToString(sha.Hash).Replace("-", "").ToLowerInvariant();
            }
            if (!blobs.Add(hash)) return hash;
            totalBytes += input.Length;
            if (blobs.Count >= MaxEntries || totalBytes > PackageLimit)
                throw new InvalidDataException("Package exceeds the importer entry or size limit.");
            input.Position = 0;
            using (var output = zip.CreateEntry("blobs/" + hash, CompressionLevel.Fastest).Open())
            {
                int n;
                while ((n = input.Read(buffer, 0, buffer.Length)) > 0)
                {
                    cancellation.Token.ThrowIfCancellationRequested();
                    output.Write(buffer, 0, n);
                }
            }
            return hash;
        }

        internal void Flush(Catalog final = null)
        {
            Check();
            var jobs = pending.ToArray();
            pending.Clear();
            pendingBytes = 0;
            worker = Task.Run(() => {
                foreach (var job in jobs)
                {
                    cancellation.Token.ThrowIfCancellationRequested();
                    job();
                }
                if (final == null) return;
                cancellation.Token.ThrowIfCancellationRequested();
                final.assets.Sort((a, b) => string.CompareOrdinal(a.id, b.id));
                final.warnings.Sort(StringComparer.Ordinal);
                var json = Encoding.UTF8.GetBytes(JsonUtility.ToJson(final));
                if (json.Length > ManifestLimit || totalBytes + json.Length > PackageLimit)
                    throw new InvalidDataException("Manifest or package exceeds the importer size limit.");
                using (var stream = zip.CreateEntry("manifest.json", CompressionLevel.Fastest).Open())
                    stream.Write(json, 0, json.Length);
                zip.Dispose();
                closed = true;
            });
        }

        internal void Publish()
        {
            Check();
            cancellation.Token.ThrowIfCancellationRequested();
            if (File.Exists(destination)) File.Replace(temporary, destination, null);
            else File.Move(temporary, destination);
        }

        public void Dispose()
        {
            Cancel();
            try { Check(); }
            catch (OperationCanceledException) { }
            finally
            {
                try { if (!closed) zip.Dispose(); }
                finally { if (File.Exists(temporary)) File.Delete(temporary); cancellation.Dispose(); }
            }
        }
    }
}
