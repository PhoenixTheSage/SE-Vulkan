using System;
using System.Collections.Generic;
using System.Globalization;
using System.Runtime.ExceptionServices;
using System.Threading.Tasks;
using System.IO;
using System.Xml;
using ClientPlugin.Bootstrap;
using ClientPlugin.Rendering.Shaders;
using ClientPlugin.Rendering.Interop;

namespace ClientPlugin.Diagnostics;

internal static class ShaderSuiteStatus
{
    public static string LastFailure {get;private set;}
    // The shipped catalog manifests. Their modules are compiled from the installed game into user data on first
    // launch (StockShaderCatalogBuilder); a development checkout may hold a locally built catalog instead.
    internal static string FindCatalogAssets() =>
        BootstrapAssets.FindDirectory(Path.Combine("Shaders", "Vanilla", "coverage.xml"));

    public static VulkanShaderLibrary Preflight(string contentDirectory, string userDataPath, Action<string> report = null)
    {
        string root = FindCatalogAssets();
        if (root == null) throw new FileNotFoundException("The stock Vulkan shader catalog is missing.");
        var wait = System.Diagnostics.Stopwatch.StartNew();
        var library = ShaderCatalogWarmup.Take(contentDirectory, userDataPath, root, report);
        report?.Invoke(library == null ? "Shader catalog preflight: synchronous" : $"Shader catalog preflight: startup snapshot ({wait.ElapsedMilliseconds} ms wait)");
        library ??= ValidateCatalog(contentDirectory, StockShaderCatalogBuilder.Ensure(root, contentDirectory, userDataPath, report), report);
        NativeBackend.CheckWorldApi();
        return library;
    }

    internal static VulkanShaderLibrary ValidateCatalog(string contentDirectory, string root, Action<string> report = null)
    {
        var timing = System.Diagnostics.Stopwatch.StartNew();
        string directory=Path.Combine(root,"Shaders","Vanilla");
        using(var reader=XmlReader.Create(Path.Combine(directory,"coverage.xml"),new XmlReaderSettings{DtdProcessing=DtdProcessing.Prohibit,XmlResolver=null,MaxCharactersInDocument=4096}))
        {
            reader.MoveToContent();if(reader.Name!="ShaderSuiteCoverage" || reader.GetAttribute("Schema")!="1" || reader.GetAttribute("Api")!="1.4" || reader.GetAttribute("Total")!=reader.GetAttribute("Validated") || reader.GetAttribute("Failed")!="0")throw new InvalidDataException("The stock shader catalog coverage is incompatible or incomplete.");
            var library=new VulkanShaderLibrary(directory,Path.Combine(contentDirectory,"Shaders"),Path.Combine(Path.GetDirectoryName(Path.GetFullPath(contentDirectory)),"Bin64","VRage.Render11.dll"),reader.GetAttribute("CatalogSha256"), captureStartupArtifacts: true);
            report?.Invoke($"Shader catalog: index validated at {timing.ElapsedMilliseconds} ms");
            int total = int.Parse(reader.GetAttribute("Total"), CultureInfo.InvariantCulture);
            if (total <= 0 || library.VariantCount != total) throw new InvalidDataException("Stock shader coverage count mismatch.");
            ValidateStartupArtifacts(library);
            report?.Invoke($"Shader catalog: startup artifacts validated at {timing.ElapsedMilliseconds} ms");
            return library;
        }
    }

    private static void ValidateStartupArtifacts(VulkanShaderLibrary library)
    {
        var checks = new List<Action>();

        void Check(VulkanShaderArtifact artifact)
        {
            SpirvRuntimeModule.ValidateArtifact(artifact);
            foreach (uint capability in artifact.Layout.Capabilities)
                if (capability != 1 && capability != 50 && capability != 5379 &&
                    !((capability == 49 || capability == 47 || capability == 46) && artifact.Layout.ExecutionModel == 5) &&
                    !(capability == 2 && artifact.Layout.ExecutionModel == 3))
                    throw new InvalidDataException("Unsupported world shader capability: " + capability);
        }

        void AddIds(IEnumerable<string> ids)
        {
            foreach (string id in ids) checks.Add(() => Check(library.Load(id)));
        }

        void AddExtras(IEnumerable<(uint Id, string Material, Dictionary<string, string> Defines)> specs)
        {
            foreach (var spec in specs)
                checks.Add(() =>
                {
                    Check(library.LoadExtra(spec.Id, spec.Material, "Vertex", spec.Defines));
                    Check(library.LoadExtra(spec.Id, spec.Material, "Pixel", spec.Defines));
                });
        }

        foreach (var spec in WorldShaderVariants.Materials)
            checks.Add(() =>
            {
                Check(library.Load(spec.Vertex));
                var pixel = library.Load(spec.Pixel);
                Check(spec.Id < 20 && spec.Id % 5 == 2 ? library.LoadObjectTintPixel(spec.Id, pixel) : pixel);
            });
        foreach (var spec in WorldShaderVariants.Extra)
            checks.Add(() =>
            {
                Check(library.LoadExtra(spec.Id, spec.Material, "Vertex", spec.Defines));
                var pixel = library.LoadExtra(spec.Id, spec.Material, "Pixel", spec.Defines);
                Check(spec.Id < 20 && spec.Id % 5 == 2 ? library.LoadObjectTintPixel(spec.Id, pixel) : pixel);
            });
        foreach (var spec in VoxelShaderVariants.Materials) AddIds(new[] { spec.Vertex, spec.Pixel });
        AddIds(WorldShaderVariants.Lighting);
        checks.Add(() => Check(library.LoadLightTiles()));

        foreach (var spec in TransparencyShaderVariants.Glass) AddIds(new[] { spec.Vertex, spec.Pixel });
        foreach (var spec in TransparencyShaderVariants.Decals) AddIds(new[] { spec.Vertex, spec.Pixel });
        AddIds(TransparencyShaderVariants.Particles);
        AddIds(new[] { TransparencyShaderVariants.Resolve });
        foreach (var spec in TransparencyShaderVariants.Billboards) AddIds(new[] { spec.Vertex, spec.Pixel });
        AddExtras(TransparencyShaderVariants.Extra);
        AddIds(EnvironmentShaderVariants.Stages);
        AddIds(PostprocessShaderVariants.ShadowBlurs);
        AddIds(PostprocessShaderVariants.Stages);
        AddIds(new[] {
            "a1b699b3ad82adec90ba1af8318067d3410d117c5c94b9b424560f40e2fdf7b4",
            "1bb6f40fef889661d4a74d17f3dc6c2cdfbc083270382103ff395321ada20f05",
            "babad18b0fbc76b619cc99914bbd22bc234ae57da0c44e005acc27b3996f2d93",
            "1e124ff187f7d6022692a237791b715152091c89eec94f9cac364c048ea2c7fb",
            "7e7f8a00e6cfc94f5e7f149a9a4df82ce433557cf56c91d2a08dfaa598952493",
            "76fcba14c7221e345e678f03aa4620250f69f7c39d6ea83ed764123721fcbf89",
        });
        AddIds(HighlightShaderVariants.Blurs);
        AddExtras(HighlightShaderVariants.Extra);
        AddIds(ProbeShaderVariants.Stages);
        foreach (var spec in ProbeShaderVariants.Extra)
            checks.Add(() =>
            {
                Check(library.LoadExtra(spec.Id, spec.Material, "Vertex", spec.Defines));
                var pixel = library.LoadExtra(spec.Id, spec.Material, "Pixel", spec.Defines);
                Check((spec.Id - 256) % 5 == 2 ? library.LoadObjectTintPixel(spec.Id - 192, pixel) : pixel);
            });

        // These checks read independently authenticated files and prepare CPU
        // copies. Native pipeline creation stays on the renderer thread.
        try
        {
            Parallel.ForEach(checks, new ParallelOptions { MaxDegreeOfParallelism = 4 }, check => check());
        }
        catch (AggregateException error)
        {
            ExceptionDispatchInfo.Capture(error.Flatten().InnerExceptions[0]).Throw();
            throw;
        }
    }

    public static void Initialize(string contentDirectory, NativeBackend backend, VulkanShaderLibrary library, Action<string> report = null)
    {
        LastFailure = null;
        const string subsystem = "Vanilla shader conversion";
        VulkanDiagnostics.Set(subsystem, SubsystemState.Ready, library.VariantCount + " source variants validated for Vulkan 1.4; " + library.ModuleCount + " unique modules.");
        VulkanDiagnostics.Set("Vanilla shader pass integration", SubsystemState.Unavailable, "Awaiting the authenticated stock material, depth and lighting pipeline initialization.");
        VulkanDiagnostics.Set("Vanilla Standard GBuffer", SubsystemState.Unavailable, "Requires a matching shader catalog and native offscreen pass extension.");
        try
        {
            try
            {
                backend.InitializeGBuffer(library.Load(VanillaGBufferShaders.VertexId), library.Load(VanillaGBufferShaders.PixelId));
                VulkanDiagnostics.Set("Vanilla Standard GBuffer", SubsystemState.Ready, "Stock vertex/pixel modules reflected and bound to a native three-attachment pipeline.");
            }
            catch (Exception error)
            {
                LastFailure = error.Message;
                VulkanDiagnostics.Set("Vanilla Standard GBuffer", SubsystemState.Failed, error.Message);
                return;
            }

            try
            {
                backend.ConfigureWorld(library, Path.Combine(contentDirectory, "Shaders"), report);
                VulkanDiagnostics.Set("Vanilla shader pass integration", SubsystemState.Ready, "Stock material, depth and lighting pipelines initialized; game-world observations remain separate.");
            }
            catch (Exception error)
            {
                LastFailure = error.Message;
                VulkanDiagnostics.Set("Vanilla shader pass integration", SubsystemState.Failed, error.Message);
            }
        }
        finally { library.ReleaseStartupArtifacts(); }
    }
}
