using System;
using System.Linq;
using System.Reflection;

// Run-HubInstall.ps1 loads SE-Vulkan the way a PluginHub install does: Pulsar compiles it under a
// generated assembly name ("Vulkan-<hash>_<random>"), while this harness is built against "Vulkan".
// Map that one reference to the loaded assembly that defines the plugin.
//
// Pulsar enumerates every plugin type (binding Plugin's Vulkan-typed fields) before any harness code
// runs, so the resolver is installed from Pulsar's preloader pre-hook: a namespace-free "Preloader"
// class whose static Initialize() runs before plugins load. Without TargetDLLs it patches nothing.
// Local and -sources runs load an assembly named "Vulkan", so the handler never fires there.
public static class Preloader
{
    public static void Initialize() => AppDomain.CurrentDomain.AssemblyResolve += (_, args) =>
        new AssemblyName(args.Name).Name == "Vulkan"
            ? AppDomain.CurrentDomain.GetAssemblies().FirstOrDefault(a => a.GetType("ClientPlugin.Bootstrap.BackendRuntime", false) != null)
            : null;
}
