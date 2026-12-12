using System;
using System.Reflection;

namespace ClientPlugin.Bootstrap;

internal static class RuntimePluginContract
{
    internal static bool IsDotNetCompat(Assembly assembly, string id, string repo)
    {
        if (!string.Equals(id, "dotnet-compat", StringComparison.Ordinal) &&
            !string.Equals(id, "se-dotnet-compat", StringComparison.Ordinal) &&
            !string.Equals(repo, "CometWorks/dotnet-compat", StringComparison.Ordinal)) return false;
        // Pulsar's required net10 compatibility core references Render11 while
        // fixing net48 DDS/XML behavior. This verified contract is independent
        // of the selected renderer and is necessary to launch the stock game.
        var identity = assembly.GetType("ClientPlugin.Plugin", false)?.GetField("Name", BindingFlags.Public | BindingFlags.Static);
        return identity != null && identity.IsLiteral && Equals(identity.GetRawConstantValue(), "DotNetCompat") &&
            assembly.GetType("Shared.Patches.ImageProcessing.DecodePixelDataPrepatch", false) != null &&
            assembly.GetType("Shared.Patches.Serialization.XmlSerializationPrepatch", false) != null &&
            assembly.GetType("Preloader", false) != null;
    }

    // A pack that runs on both renderers opts in with
    // [assembly: SEVulkan.DualRenderer]. Packs cannot reference this plugin,
    // so each declares its own SEVulkan.DualRendererAttribute and the match is
    // by full name. The attribute states that every VRage.Render11 and SharpDX
    // use sits behind a DX11 renderer check and is not touched on Vulkan.
    // It is read as metadata; no pack type is loaded or run.
    internal const string DualRendererAttributeName = "SEVulkan.DualRendererAttribute";
    internal static bool IsDualRenderer(Assembly assembly)
    {
        if (assembly == null) return false;
        try
        {
            foreach (var attribute in assembly.GetCustomAttributesData())
                if (string.Equals(attribute.AttributeType.FullName, DualRendererAttributeName, StringComparison.Ordinal)) return true;
        }
        catch (Exception) { }
        return false;
    }
}
