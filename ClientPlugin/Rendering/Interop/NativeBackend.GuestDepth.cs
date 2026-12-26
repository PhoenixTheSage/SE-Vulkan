using System;
using System.Runtime.InteropServices;

namespace ClientPlugin.Rendering.Interop;

public sealed partial class NativeBackend
{
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate int GuestDepthFn(IntPtr ctx,ulong[] images,float[] matrices,uint count);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate uint GuestDepthReadyFn(IntPtr ctx);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate int FarSunFn(IntPtr ctx,float[] matrix,uint resolution,uint target,uint piece);
    static FarSunFn farSun;
    static GuestDepthFn guestDepth;
    static GuestDepthReadyFn guestDepthReady;
    public bool ConfigureGuestDepthViews(ulong[] images,float[] matrices)
    {
        if(context==IntPtr.Zero || (GuestFeatures()&2048)==0)return false;
        int count=images?.Length??0;
        if(count>3 || (count!=0 && (matrices==null || matrices.Length!=count*16)))throw new ArgumentException("Expected at most three copied scene-depth views");
        guestDepth??=Marshal.GetDelegateForFunctionPointer<GuestDepthFn>(GetSymbol("sevk_guest_depth_views"));
        Check(guestDepth(context,images,matrices,(uint)count),context);return true;
    }
    /// <summary>One piece of the distant-sun map a ray tenant samples: this frame's packets with <see cref="FarSunMask"/> go to the target image.</summary>
    internal void FillFarSun(float[] matrix,uint resolution,uint target,uint piece)
    {
        if(matrix==null || matrix.Length!=16)throw new ArgumentException("Expected one camera-relative matrix");
        farSun??=Marshal.GetDelegateForFunctionPointer<FarSunFn>(GetSymbol("sevk_far_sun"));
        Check(farSun(context,matrix,resolution,target,piece),context);
    }
    internal const uint FarSunMask=1u<<11;internal const ulong FarSunImage=0xFFFF000000000025UL;
    public uint GuestDepthReady
    {
        get
        {
            if(context==IntPtr.Zero || (GuestFeatures()&2048)==0)return 0;
            guestDepthReady??=Marshal.GetDelegateForFunctionPointer<GuestDepthReadyFn>(GetSymbol("sevk_guest_depth_ready"));
            return guestDepthReady(context);
        }
    }
}
