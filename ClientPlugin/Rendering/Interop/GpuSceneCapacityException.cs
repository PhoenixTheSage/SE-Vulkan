using System;

namespace ClientPlugin.Rendering.Interop;

/// <summary>
/// The native GPU-resident scene refused a publication that is well formed but larger than its admitted
/// storage (gpu_opaque::CapacityError, result -2): reference rows past 128 MiB / 128 B, more than 8192 actors
/// or families, 65535 parts, and so on. Nothing published changed. The caller hands the actors back to the
/// pass path. The pass path's world queue refuses the same way past its device arena bound (or a managed arena past
/// the runtime's array bound); the frame launch then draws that frame without its world (Docs/ResourceCaps.md).
/// It derives from <see cref="InvalidOperationException"/>, so existing per-actor catches still apply.
/// </summary>
public sealed class GpuSceneCapacityException : InvalidOperationException
{
    public const int Result = -2;
    public GpuSceneCapacityException(string message) : base(message) { }
}
