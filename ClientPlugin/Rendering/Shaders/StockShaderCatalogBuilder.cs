using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Xml;
using System.Xml.Linq;
using ClientPlugin.Bootstrap;

namespace ClientPlugin.Rendering.Shaders;

// The stock catalog is SPIR-V compiled from the game's own Content/Shaders. Releases ship only its manifests: the
// variant recipes (source path, profile, entry point, defines) and the expected hash of every module. On the first
// Vulkan launch the modules are compiled here from the installed game with the bundled DXC and kept under the
// game's user data. A module is accepted only if its SPIR-V hash equals the shipped manifest's, so the result is
// byte for byte the catalog the release was tested with, and no game shader is redistributed.
//
// Metadata files are produced locally (they record the local source path and toolchain hash), so the local
// catalog and manifests are rewritten with the local metadata hashes; the shipped SPIR-V hashes stay authoritative.
public static class StockShaderCatalogBuilder
{
    const string MarkerName = "complete.txt";
    static readonly object CopyLock = new object();

    // Returns the root that holds Shaders/Vanilla with every module present: the shipped root itself when it already
    // has modules (a development checkout that ran scripts/build-shader-suite.ps1 -Package), otherwise a catalog
    // compiled into user data.
    public static string Ensure(string shippedRoot, string contentDirectory, string userDataPath, Action<string> report = null)
    {
        string shipped = Path.Combine(shippedRoot, "Shaders", "Vanilla");
        string modules = Path.Combine(shipped, "Modules");
        if (Directory.Exists(modules) && Directory.EnumerateFiles(modules, "*.spv").Any()) return shippedRoot;

        string identity = FileHash(Path.Combine(shipped, "coverage.xml"));
        string catalogs = Path.Combine(userDataPath, "Storage", "Vulkan", "ShaderCatalog");
        string final = Path.Combine(catalogs, identity.Substring(0, 16));
        if (IsComplete(final, identity)) return final;

        Directory.CreateDirectory(catalogs);
        using (AcquireLock(Path.Combine(catalogs, "build.lock")))
        {
            // Another game instance may have finished the same build while this one waited.
            if (IsComplete(final, identity)) return final;
            var timing = Stopwatch.StartNew();
            string work = Path.Combine(catalogs, "build-" + Guid.NewGuid().ToString("N").Substring(0, 8));
            string cache = Path.Combine(catalogs, "Cache");
            try
            {
                int count = Build(shipped, Path.GetFullPath(contentDirectory), work, cache);
                File.WriteAllText(Path.Combine(work, MarkerName), identity);
                if (Directory.Exists(final)) Directory.Delete(final, true);
                Publish(work, final);
                report?.Invoke($"Stock shader catalog: compiled {count} modules from the installed game in {timing.ElapsedMilliseconds} ms");
            }
            finally
            {
                TryDelete(work);
                TryDelete(cache);
            }
            // Catalogs for earlier plugin releases are no longer used.
            foreach (string old in Directory.EnumerateDirectories(catalogs))
                if (!string.Equals(Path.GetFullPath(old), Path.GetFullPath(final), StringComparison.OrdinalIgnoreCase)) TryDelete(old);
            return final;
        }
    }

    // Windows refuses to rename a folder while another program (a virus scanner, an indexer) has a file in it open.
    // Such holds are brief, and giving up would discard the whole compile.
    internal static void Publish(string work, string final)
    {
        for (int delay = 10; ; delay *= 2)
        {
            try { Directory.Move(work, final); return; }
            catch (Exception error) when ((error is IOException || error is UnauthorizedAccessException) && delay <= 640) { Thread.Sleep(delay); }
        }
    }

    static bool IsComplete(string root, string identity)
    {
        string marker = Path.Combine(root, MarkerName);
        return File.Exists(marker) && File.ReadAllText(marker) == identity;
    }

    static int Build(string shipped, string content, string work, string cache)
    {
        string output = Path.Combine(work, "Shaders", "Vanilla");
        foreach (string folder in new[] { "Modules", "Extra", "LightTiles", "ObjectTint" }) Directory.CreateDirectory(Path.Combine(output, folder));
        var coverage = XDocument.Load(Path.Combine(shipped, "coverage.xml"));
        string Expected(string name) => Hash((string)coverage.Root.Attribute(name));

        // Catalog: verify it, then the installed sources it was built from.
        string catalogPath = Path.Combine(shipped, "catalog.xml.gz");
        if (FileHash(catalogPath) != Expected("CatalogSha256")) throw new InvalidDataException("The shipped stock shader catalog changed.");
        string catalogText;
        using (var stream = File.OpenRead(catalogPath))
        using (var gzip = new GZipStream(stream, CompressionMode.Decompress))
        using (var reader = new StreamReader(gzip, new UTF8Encoding(false)))
            catalogText = reader.ReadToEnd();
        var catalog = XDocument.Parse(catalogText);
        string assembly = Path.Combine(Path.GetDirectoryName(content), "Bin64", "VRage.Render11.dll");
        if (File.Exists(assembly) && FileHash(assembly) != (string)catalog.Root.Attribute("AssemblySha256"))
            throw new InvalidDataException("This Vulkan plugin release does not match the installed game version; update the plugin.");
        string shaders = Path.Combine(content, "Shaders");
        foreach (var source in catalog.Root.Element("Sources").Elements("Source"))
        {
            string path = Inside(shaders, (string)source.Attribute("Path"));
            if (!File.Exists(path) || FileHash(path) != (string)source.Attribute("Sha256"))
                throw new InvalidDataException("The installed game shaders differ from this Vulkan plugin release (" + (string)source.Attribute("Path") + "); verify the game files or update the plugin.");
        }
        var variants = catalog.Root.Element("Variants").Elements("Variant").ToDictionary(v => (string)v.Attribute("Id"), StringComparer.Ordinal);
        var modules = new Dictionary<string, XElement>(StringComparer.Ordinal);
        foreach (var variant in variants.Values)
        {
            string module = Hash((string)variant.Attribute("Module"));
            if (!modules.ContainsKey(module)) modules.Add(module, variant);
        }

        var jobs = new List<Action>();
        var metadata = new ConcurrentDictionary<string, string>(StringComparer.Ordinal);
        using var compiler = VulkanShaderCompiler.CreateBundled(cache);
        using var stock = compiler.CreateBatch(shaders);
        foreach (var pair in modules)
        {
            string module = pair.Key;
            var variant = pair.Value;
            jobs.Add(() =>
            {
                var result = stock.Compile(new VulkanShaderRequest
                {
                    SourcePath = Inside(shaders, (string)variant.Attribute("Source")), ContentDirectory = shaders,
                    Profile = (string)variant.Attribute("Profile"), EntryPoint = (string)variant.Attribute("Entry"), Defines = Defines(variant)
                });
                metadata[module] = Accept(result, module, Path.Combine(output, "Modules"), module + ".xml");
            });
        }

        // World, transparency, probe and highlight supplements (the same set as Tests/WorldShaderPackage).
        var extraManifest = XDocument.Load(Path.Combine(shipped, "Extra", "manifest.xml"));
        if (FileHash(Path.Combine(shipped, "Extra", "manifest.xml")) != Expected("WorldExtrasSha256")) throw new InvalidDataException("The shipped world shader manifest changed.");
        var specs = WorldShaderVariants.Extra.Concat(TransparencyShaderVariants.Extra).Concat(ProbeShaderVariants.Extra).Concat(HighlightShaderVariants.Extra)
            .ToDictionary(spec => spec.Id.ToString(CultureInfo.InvariantCulture), StringComparer.Ordinal);
        foreach (var entry in extraManifest.Root.Elements("Shader"))
        {
            if (!specs.TryGetValue((string)entry.Attribute("Id"), out var spec)) throw new InvalidDataException("Unknown world shader supplement " + (string)entry.Attribute("Id"));
            string stage = (string)entry.Attribute("Stage"), module = Hash((string)entry.Attribute("Module"));
            if ((string)entry.Attribute("DefinitionsSha256") != VulkanShaderLibrary.ExtraDefinitionsHash(spec.Material, stage, spec.Defines))
                throw new InvalidDataException("World shader supplement definitions changed: " + spec.Id + " " + stage);
            jobs.Add(() =>
            {
                var result = stock.Compile(new VulkanShaderRequest
                {
                    SourcePath = Path.Combine(shaders, "Geometry", "Materials", spec.Material, stage + ".hlsl"), ContentDirectory = shaders,
                    EntryPoint = stage == "Vertex" ? "__vertex_shader" : "__pixel_shader", Profile = stage == "Vertex" ? "vs_5_0" : "ps_5_0", Defines = spec.Defines
                });
                string hash = Accept(result, module, Path.Combine(output, "Extra"), null);
                lock (extraManifest) entry.SetAttributeValue("Metadata", hash);
            });
        }

        // Tiled light compute: a fixed transform of the stock PrepareLights shader (Tests/LightTileShaderPackage).
        var lightManifest = XDocument.Load(Path.Combine(shipped, "LightTiles", "manifest.xml"));
        if (FileHash(Path.Combine(shipped, "LightTiles", "manifest.xml")) != Expected("LightTilesSha256")) throw new InvalidDataException("The shipped light tile manifest changed.");
        string lightSource = Snapshot(shaders, Path.Combine(work, "LightTileSource"), "Lighting/PrepareLights.hlsl", LightTileShader.DeriveSource);
        if (FileHash(Path.Combine(lightSource, "Lighting", "PrepareLights.hlsl")) != (string)lightManifest.Root.Attribute("DerivedSource"))
            throw new InvalidDataException("The derived light tile shader differs from this release.");
        using var lights = compiler.CreateBatch(lightSource);
        jobs.Add(() =>
        {
            var result = lights.Compile(new VulkanShaderRequest
            {
                ContentDirectory = lightSource, SourcePath = Path.Combine(lightSource, "Lighting", "PrepareLights.hlsl"),
                EntryPoint = "__compute_shader", Profile = "cs_5_0", Defines = new Dictionary<string, string> { ["NUMTHREADS"] = "16" }
            });
            lightManifest.Root.SetAttributeValue("Metadata", Accept(result, Hash((string)lightManifest.Root.Attribute("Module")), Path.Combine(output, "LightTiles"), null));
        });

        // Object tint pixels: the stock generic-instancing pixels with the per-object colour multiplier (Tests/TintShaderPackage).
        var tintManifest = XDocument.Load(Path.Combine(shipped, "ObjectTint", "manifest.xml"));
        if (FileHash(Path.Combine(shipped, "ObjectTint", "manifest.xml")) != Expected("ObjectTintSha256")) throw new InvalidDataException("The shipped object tint manifest changed.");
        string tintSource = Snapshot(shaders, Path.Combine(work, "TintSource"), "Geometry/PixelTemplateBase.hlsli", text =>
        {
            const string before = "pix.color_mul = 1;", after = "pix.color_mul = object_.color_mul;";
            if (text.Split(new[] { before }, StringSplitOptions.None).Length != 2) throw new InvalidDataException("Unexpected stock pixel initializer.");
            return text.Replace(before, after);
        });
        if (FileHash(Path.Combine(tintSource, "Geometry", "PixelTemplateBase.hlsli")) != (string)tintManifest.Root.Attribute("DerivedSource"))
            throw new InvalidDataException("The derived object tint shader differs from this release.");
        using var tints = compiler.CreateBatch(tintSource);
        foreach (var pixel in tintManifest.Root.Elements("Pixel"))
        {
            string baseId = (string)pixel.Attribute("BaseId"), sourceFile;
            Dictionary<string, string> defines;
            if (variants.TryGetValue(baseId, out var variant))
            {
                sourceFile = (string)variant.Attribute("Source");
                defines = Defines(variant);
            }
            else
            {
                var match = Regex.Match(baseId, @"^world-(\d+)-Pixel$");
                if (!match.Success || !specs.TryGetValue(match.Groups[1].Value, out var spec)) throw new InvalidDataException("Unknown object tint base " + baseId);
                sourceFile = "Geometry/Materials/" + spec.Material + "/Pixel.hlsl";
                defines = spec.Defines;
            }
            string module = Hash((string)pixel.Attribute("Module"));
            jobs.Add(() =>
            {
                var result = tints.Compile(new VulkanShaderRequest
                {
                    ContentDirectory = tintSource, SourcePath = Inside(tintSource, sourceFile), Profile = "ps_5_0", EntryPoint = "__pixel_shader", Defines = defines
                });
                string hash = Accept(result, module, Path.Combine(output, "ObjectTint"), null);
                lock (tintManifest) pixel.SetAttributeValue("Metadata", hash);
            });
        }

        using (var progress = new ShaderStartupProgress("stock catalog from the installed game (first launch only)", jobs.Count))
        {
            progress.Begin();
            var options = new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, Math.Min(8, Environment.ProcessorCount / 2)) };
            try { Parallel.ForEach(jobs, options, job => { job(); progress.Advance(); }); }
            catch (AggregateException error) { System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(error.Flatten().InnerExceptions[0]).Throw(); }
        }
        stock.VerifyBatchToolchain();
        lights.VerifyBatchToolchain();
        tints.VerifyBatchToolchain();

        int rewritten = 0;
        string localCatalog = Regex.Replace(catalogText, "(<Module Sha256=\"([0-9a-f]{64})\" MetadataSha256=\")[0-9a-f]{64}\"", match =>
        {
            rewritten++;
            return match.Groups[1].Value + metadata[match.Groups[2].Value] + "\"";
        });
        if (rewritten != modules.Count) throw new InvalidDataException("Unexpected stock shader catalog module records.");
        string localCatalogPath = Path.Combine(output, "catalog.xml.gz");
        using (var stream = File.Create(localCatalogPath))
        using (var gzip = new GZipStream(stream, CompressionLevel.Fastest))
        {
            byte[] bytes = new UTF8Encoding(false).GetBytes(localCatalog);
            gzip.Write(bytes, 0, bytes.Length);
        }
        extraManifest.Save(Path.Combine(output, "Extra", "manifest.xml"));
        lightManifest.Save(Path.Combine(output, "LightTiles", "manifest.xml"));
        tintManifest.Save(Path.Combine(output, "ObjectTint", "manifest.xml"));
        coverage.Root.SetAttributeValue("CatalogSha256", FileHash(localCatalogPath));
        coverage.Root.SetAttributeValue("WorldExtrasSha256", FileHash(Path.Combine(output, "Extra", "manifest.xml")));
        coverage.Root.SetAttributeValue("LightTilesSha256", FileHash(Path.Combine(output, "LightTiles", "manifest.xml")));
        coverage.Root.SetAttributeValue("ObjectTintSha256", FileHash(Path.Combine(output, "ObjectTint", "manifest.xml")));
        coverage.Save(Path.Combine(output, "coverage.xml"));
        TryDelete(lightSource);
        TryDelete(tintSource);
        return jobs.Count;
    }

    // Copies the result into the catalog after checking its SPIR-V against the shipped hash. Returns the metadata hash.
    static string Accept(VulkanShaderResult result, string module, string folder, string metadataName)
    {
        string spirv = FileHash(result.SpirvPath);
        if (spirv != module || result.Metadata.SpirvSha256 != module)
            throw new InvalidDataException("A stock shader compiled from the installed game differs from this Vulkan plugin release (" + result.Metadata.SourcePath + "); verify the game files.");
        string hash = FileHash(result.MetadataPath);
        // Supplement entries share modules; files are named by content hash, so the first copy serves all.
        lock (CopyLock)
        {
            foreach (var (from, to) in new[] { (result.SpirvPath, Path.Combine(folder, module + ".spv")), (result.MetadataPath, Path.Combine(folder, metadataName ?? hash + ".xml")) })
                if (!File.Exists(to)) File.Copy(from, to);
        }
        return hash;
    }

    static Dictionary<string, string> Defines(XElement variant) =>
        variant.Elements("Define").ToDictionary(d => (string)d.Attribute("Name"), d => (string)d.Attribute("Value") ?? "", StringComparer.Ordinal);

    // A private copy of the stock shader tree with one file transformed, for the derived shaders.
    static string Snapshot(string shaders, string destination, string relative, Func<string, string> transform)
    {
        foreach (string file in Directory.EnumerateFiles(shaders, "*", SearchOption.AllDirectories))
        {
            string extension = Path.GetExtension(file).ToLowerInvariant();
            if (extension != ".hlsl" && extension != ".hlsli" && extension != ".inl" && extension != ".h") continue;
            string copy = Path.Combine(destination, file.Substring(shaders.Length).TrimStart(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(copy));
            File.Copy(file, copy, true);
        }
        string path = Inside(destination, relative);
        File.WriteAllText(path, transform(File.ReadAllText(path)));
        return destination;
    }

    static FileStream AcquireLock(string path)
    {
        var waited = Stopwatch.StartNew();
        while (true)
        {
            try { return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
            catch (IOException) when (waited.Elapsed < TimeSpan.FromMinutes(30)) { Thread.Sleep(250); }
        }
    }

    static string Inside(string root, string relative)
    {
        string full = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
        string resolved = Path.GetFullPath(Path.Combine(full, (relative ?? "").Replace('/', Path.DirectorySeparatorChar)));
        if (Path.IsPathRooted(relative) || !resolved.StartsWith(full, Path.DirectorySeparatorChar == '\\' ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
            throw new InvalidDataException("Shader source escapes its content directory.");
        return resolved;
    }

    static string Hash(string value)
    {
        if (value == null || value.Length != 64 || value.Any(c => !(c >= '0' && c <= '9' || c >= 'a' && c <= 'f'))) throw new InvalidDataException("Invalid shader catalog hash.");
        return value;
    }

    static string FileHash(string path)
    {
        using var sha = SHA256.Create();
        using var stream = File.OpenRead(path);
        return BitConverter.ToString(sha.ComputeHash(stream)).Replace("-", "").ToLowerInvariant();
    }

    static void TryDelete(string directory)
    {
        try { if (Directory.Exists(directory)) Directory.Delete(directory, true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
