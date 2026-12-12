using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using ClientPlugin.Diagnostics;
using ClientPlugin.Rendering.Shaders;

namespace ClientPlugin.Bootstrap;

internal static class ShaderCatalogWarmup
{
    private sealed class Attempt
    {
        public string ContentPath, UserDataPath, AssetsPath;
        public Task<VulkanShaderLibrary> Work;
        public readonly List<string> Timings = new List<string>();
    }

    private static Attempt pending;

    // Called before Pulsar patches the game assemblies. Keep this path limited
    // to managed catalog data and disk reads so it cannot load a patch target.
    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static void Start()
    {
        try
        {
            string userData = ExplicitUserData();
            if (userData == null) return;
            var configuration = new BootstrapConfigStore(userData).Load(out _);
            if (configuration.RequestedBackend != RendererBackend.Vulkan || configuration.RecoveryRequired) return;

            var type = PulsarCompatibility.FindType("Pulsar.Shared.Config.ConfigManager");
            var manager = type?.GetProperty("Instance")?.GetValue(null);
            string bin = type?.GetProperty("GameDir")?.GetValue(manager) as string;
            if (string.IsNullOrEmpty(bin)) return;
            string content = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(bin)), "Content");
            string assets = ShaderSuiteStatus.FindCatalogAssets();
            if (assets == null) return;

            var attempt = new Attempt { ContentPath = content, UserDataPath = userData, AssetsPath = assets };
            var work = Task.Run(() => ShaderSuiteStatus.ValidateCatalog(content,
                StockShaderCatalogBuilder.Ensure(assets, content, userData, attempt.Timings.Add), attempt.Timings.Add));
            // A profile or compatibility change can discard this speculative task.
            _ = work.ContinueWith(task => { _ = task.Exception; }, TaskContinuationOptions.OnlyOnFaulted);
            attempt.Work = work;
            pending = attempt;
        }
        catch (Exception)
        {
            // Discovery is optional. The renderer resolves and validates its actual inputs.
        }
    }

    internal static VulkanShaderLibrary Take(string content, string userData, string assets, Action<string> report)
    {
        var attempt = Interlocked.Exchange(ref pending, null);
        if (attempt == null || !SamePath(content, attempt.ContentPath) ||
            !SamePath(userData, attempt.UserDataPath) || !SamePath(assets, attempt.AssetsPath))
            return null;

        var library = attempt.Work.GetAwaiter().GetResult();
        foreach (string timing in attempt.Timings) report?.Invoke(timing);
        return library;
    }

    internal static void Discard() => Interlocked.Exchange(ref pending, null);

    private static bool SamePath(string first, string second) =>
        string.Equals(Path.GetFullPath(first).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
            Path.GetFullPath(second).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
            System.Runtime.InteropServices.RuntimeInformation.IsOSPlatform(System.Runtime.InteropServices.OSPlatform.Windows) ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    private static string ExplicitUserData()
    {
        string[] args = Environment.GetCommandLineArgs();
        string path = null;
        for (int i = 1; i < args.Length; i++)
        {
            if (!args[i].Equals("-appdata", StringComparison.OrdinalIgnoreCase)) continue;
            if (path != null || i + 1 >= args.Length || !Path.IsPathRooted(args[i + 1])) return null;
            path = Path.GetFullPath(args[++i]);
        }
        return path;
    }
}
