using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;

namespace ClientPlugin.Rendering.Interop;

[StructLayout(LayoutKind.Sequential, Pack = 8)]
public struct NativeTenantStats
{
    public uint Size, Buffers, Images, Pipelines;
    public ulong Bytes, Frames, Commands, Dispatches, Draws, Rejected, Builds;
    public uint Accels, Features;
    public double GpuMilliseconds;
    public ulong Measurements;
    public bool RayQuery => (Features & 1) != 0;
    public bool Timestamps => (Features & 2) != 0;
    /// <summary>DLSS Ray Reconstruction: 0 not asked for or coming up, 1 ready, otherwise 2 with the low bits of NVIDIA's result above bit 4.</summary>
    public int RayReconstruction => (Features & 8) != 0 ? 2 | (int)(Features >> 16) << 4 : (Features & 4) != 0 ? 1 : 0;
}

/// <summary>
/// Tenant compute session for Anomaly RayScene v1 tenants (sevk_tenant_*). Commands are 128-byte
/// SevkTenantCommand records and bindings 32-byte SevkTenantBinding records, passed as raw bytes so a
/// tenant needs no SE-Vulkan types.
/// </summary>
public sealed partial class NativeBackend
{
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate int TenantCreateBufferFn(IntPtr ctx, ulong bytes, out ulong id);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate int TenantCreateImageFn(IntPtr ctx, uint width, uint height, uint layers, uint format, uint flags, out ulong id);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate int TenantCreateComputeFn(IntPtr ctx, byte[] spirv, ulong bytes, [MarshalAs(UnmanagedType.LPStr)] string entry, out ulong id);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate int TenantCreateRasterFn(IntPtr ctx, byte[] vs, ulong vsBytes, [MarshalAs(UnmanagedType.LPStr)] string vsEntry,
        byte[] ps, ulong psBytes, [MarshalAs(UnmanagedType.LPStr)] string psEntry, uint targetCount, [In] uint[] formats, out ulong id);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate int TenantDestroyFn(IntPtr ctx, ulong id);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate int TenantCreateAccelFn(IntPtr ctx, uint top, out ulong id);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate int TenantRecordFn(IntPtr ctx, byte[] commands, uint count, byte[] bindings, uint bindingCount, byte[] blob, ulong blobBytes);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate int TenantReadbackFn(IntPtr ctx, ulong id, uint layer, ulong offset, [Out] byte[] data, ulong bytes);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate int TenantStatsFn(IntPtr ctx, out NativeTenantStats stats);
    TenantCreateBufferFn tenantCreateBuffer; TenantCreateImageFn tenantCreateImage; TenantCreateComputeFn tenantCreateCompute; TenantCreateRasterFn tenantCreateRaster;
    TenantDestroyFn tenantDestroy; TenantCreateAccelFn tenantCreateAccel; TenantRecordFn tenantRecord; TenantReadbackFn tenantReadback; TenantStatsFn tenantStats;
    Dictionary<string, Delegate> tenantSession;
    string denoiserFolder;

    public const int TenantCommandBytes = 128, TenantBindingBytes = 32;

    public ulong TenantCreateBuffer(long bytes)
    {
        if (bytes <= 0) throw new ArgumentOutOfRangeException(nameof(bytes));
        tenantCreateBuffer ??= PostFunction<TenantCreateBufferFn>("sevk_tenant_create_buffer"); Check(tenantCreateBuffer(context, (ulong)bytes, out ulong id), context); return id;
    }
    /// <summary>format is a VkFormat value; flags bit0 forces an array view for one layer.</summary>
    public ulong TenantCreateImage(int width, int height, int layers, int format, int flags)
    {
        tenantCreateImage ??= PostFunction<TenantCreateImageFn>("sevk_tenant_create_image"); Check(tenantCreateImage(context, (uint)width, (uint)height, (uint)layers, (uint)format, (uint)flags, out ulong id), context); return id;
    }
    public ulong TenantCreateCompute(byte[] spirv, string entry)
    {
        if (spirv == null) throw new ArgumentNullException(nameof(spirv));
        tenantCreateCompute ??= PostFunction<TenantCreateComputeFn>("sevk_tenant_create_compute"); Check(tenantCreateCompute(context, spirv, (ulong)spirv.Length, entry, out ulong id), context); return id;
    }
    /// <summary>Fullscreen-triangle pipeline (three SV_VertexID vertices); target format 0 is the renderer HDR format.</summary>
    public ulong TenantCreateRaster(byte[] vs, string vsEntry, byte[] ps, string psEntry, int[] formats)
    {
        if (vs == null || ps == null || formats == null) throw new ArgumentNullException(vs == null ? nameof(vs) : ps == null ? nameof(ps) : nameof(formats));
        var native = Array.ConvertAll(formats, f => (uint)f);
        tenantCreateRaster ??= PostFunction<TenantCreateRasterFn>("sevk_tenant_create_raster");
        Check(tenantCreateRaster(context, vs, (ulong)vs.Length, vsEntry, ps, (ulong)ps.Length, psEntry, (uint)native.Length, native, out ulong id), context); return id;
    }
    /// <summary>Acceleration structure for ray query: bottom (false) or top (true); built by commands 9 and 10.</summary>
    public ulong TenantCreateAccel(bool top)
    {
        tenantCreateAccel ??= PostFunction<TenantCreateAccelFn>("sevk_tenant_create_accel"); Check(tenantCreateAccel(context, top ? 1u : 0u, out ulong id), context); return id;
    }
    public void TenantDestroy(ulong id) { tenantDestroy ??= PostFunction<TenantDestroyFn>("sevk_tenant_destroy"); Check(tenantDestroy(context, id), context); }
    public void TenantRecord(byte[] commands, byte[] bindings, byte[] blob)
    {
        TenantRecordParts(commands, commands?.Length ?? 0, bindings, bindings?.Length ?? 0, blob, blob?.Length ?? 0);
    }
    /// <summary>TenantRecord from the first bytes of arrays the tenant keeps, so a frame's uploads need no new ones.</summary>
    public void TenantRecordParts(byte[] commands, int commandBytes, byte[] bindings, int bindingBytes, byte[] blob, int blobBytes)
    {
        commands ??= Array.Empty<byte>(); bindings ??= Array.Empty<byte>(); blob ??= Array.Empty<byte>();
        if ((uint)commandBytes > (uint)commands.Length || (uint)bindingBytes > (uint)bindings.Length || (uint)blobBytes > (uint)blob.Length) throw new ArgumentException("Tenant record sizes exceed their arrays.");
        if (commandBytes % TenantCommandBytes != 0 || bindingBytes % TenantBindingBytes != 0) throw new ArgumentException("Tenant commands are 128-byte and bindings 32-byte records.");
        if (commandBytes == 0) return;
        tenantRecord ??= PostFunction<TenantRecordFn>("sevk_tenant_record");
        Check(tenantRecord(context, commands, (uint)(commandBytes / TenantCommandBytes), bindings, (uint)(bindingBytes / TenantBindingBytes), blob, (ulong)blobBytes), context);
    }
    public void TenantReadback(ulong id, int layer, long offset, byte[] data)
    {
        if (data == null || data.Length == 0) throw new ArgumentException("Readback needs a destination.", nameof(data));
        tenantReadback ??= PostFunction<TenantReadbackFn>("sevk_tenant_readback"); Check(tenantReadback(context, id, (uint)layer, (ulong)offset, data, (ulong)data.Length), context);
    }
    public NativeTenantStats TenantStats() { tenantStats ??= PostFunction<TenantStatsFn>("sevk_tenant_stats"); Check(tenantStats(context, out var s), context); return s; }

    /// <summary>Names the folder of the tenant's Ray Reconstruction library (command 12) and reports its state; call it while recording.</summary>
    public int TenantRayReconstruction(string folder)
    {
        folder ??= string.Empty;
        if (folder == denoiserFolder) return TenantStats().RayReconstruction;
        var path = System.Text.Encoding.UTF8.GetBytes(folder); var command = new byte[TenantCommandBytes];
        BitConverter.GetBytes(12u).CopyTo(command, 0); BitConverter.GetBytes((ulong)path.Length).CopyTo(command, 104);
        TenantRecord(command, null, path); denoiserFolder = folder; return 0;
    }

    /// <summary>
    /// The session a RayScene v1 frame carries at frame[7][1]: BCL delegates only, so tenants bind it by name.
    /// ApiVersion: Func&lt;int&gt;; CreateBuffer: Func&lt;long,ulong&gt;; CreateImage: Func&lt;int,int,int,int,int,ulong&gt;
    /// (width, height, layers, VkFormat, flags); CreateCompute: Func&lt;byte[],string,ulong&gt;;
    /// CreateRaster: Func&lt;byte[],string,byte[],string,int[],ulong&gt;; Destroy: Action&lt;ulong&gt;;
    /// Record: Action&lt;byte[],byte[],byte[]&gt; (commands, bindings, blob);
    /// RecordParts: Action&lt;byte[],int,byte[],int,byte[],int&gt;, the same with the bytes used of each array; Readback: Action&lt;ulong,int,long,byte[]&gt;;
    /// Stats: Func&lt;ulong[]&gt; {buffers, images, pipelines, bytes, frames, commands, dispatches, draws, rejected, builds, accels};
    /// RayQuery: Func&lt;bool&gt;; CreateAccel: Func&lt;bool,ulong&gt; (top level when true);
    /// Timing: Func&lt;double[]&gt; {GPU milliseconds of the latest completed tenant list, completed measurements}
    /// (NaN, 0 without timestamps);
    /// RayReconstruction: Func&lt;string,int&gt; (folder holding nvngx_dlssd.dll) 0 coming up, 1 ready for command 11, 2 in the low bits refused.
    /// </summary>
    public IReadOnlyDictionary<string, Delegate> TenantSession()
    {
        return tenantSession ??= new Dictionary<string, Delegate>(StringComparer.Ordinal)
        {
            ["ApiVersion"] = (Func<int>)(() => 1),
            ["CreateBuffer"] = (Func<long, ulong>)TenantCreateBuffer,
            ["CreateImage"] = (Func<int, int, int, int, int, ulong>)TenantCreateImage,
            ["CreateCompute"] = (Func<byte[], string, ulong>)TenantCreateCompute,
            ["CreateRaster"] = (Func<byte[], string, byte[], string, int[], ulong>)TenantCreateRaster,
            ["Destroy"] = (Action<ulong>)TenantDestroy,
            ["RayQuery"] = (Func<bool>)(() => TenantStats().RayQuery),
            ["CreateAccel"] = (Func<bool, ulong>)TenantCreateAccel,
            ["Timing"] = (Func<double[]>)(() => { var s = TenantStats(); return new[] { s.Timestamps && s.Measurements > 0 ? s.GpuMilliseconds : double.NaN, s.Measurements }; }),
            ["RayReconstruction"] = (Func<string, int>)TenantRayReconstruction,
            ["Record"] = (Action<byte[], byte[], byte[]>)TenantRecord,
            ["RecordParts"] = (Action<byte[], int, byte[], int, byte[], int>)TenantRecordParts,
            ["Readback"] = (Action<ulong, int, long, byte[]>)TenantReadback,
            ["Stats"] = (Func<ulong[]>)(() => { var s = TenantStats(); return new[] { s.Buffers, s.Images, s.Pipelines, s.Bytes, s.Frames, s.Commands, s.Dispatches, s.Draws, s.Rejected, s.Builds, s.Accels }; }),
        };
    }
}
