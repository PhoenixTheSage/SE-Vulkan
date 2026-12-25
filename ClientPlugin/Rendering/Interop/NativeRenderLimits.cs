using System;
using System.Runtime.InteropServices;
namespace ClientPlugin.Rendering.Interop;
// sevk_set_render_limits / sevk_get_render_limits (Native/src/render_limits.h). Resolved on first use, so a
// harness built at this revision still loads an older native library until it sets a limit.
public sealed partial class NativeBackend
{
    private RenderLimitFunctions renderLimitApi;
    private RenderLimitFunctions RenderLimitApi=>renderLimitApi??(renderLimitApi=new RenderLimitFunctions(GetSymbol));
    public void SetRenderLimits(uint particles,uint pointLights,uint shadowedSpots)=>Check(RenderLimitApi.Set(context,particles,pointLights,shadowedSpots),context);
    public (uint Particles,uint PointLights,uint ShadowedSpots) GetRenderLimits(){Check(RenderLimitApi.Get(context,out uint particles,out uint points,out uint spots),context);return (particles,points,spots);}
}
internal sealed class RenderLimitFunctions
{
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]internal delegate int SetFn(IntPtr ctx,uint particles,uint pointLights,uint shadowedSpots);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]internal delegate int GetFn(IntPtr ctx,out uint particles,out uint pointLights,out uint shadowedSpots);
    internal readonly SetFn Set;internal readonly GetFn Get;
    internal RenderLimitFunctions(Func<string,IntPtr> symbol){Set=(SetFn)Marshal.GetDelegateForFunctionPointer(symbol("sevk_set_render_limits"),typeof(SetFn));Get=(GetFn)Marshal.GetDelegateForFunctionPointer(symbol("sevk_get_render_limits"),typeof(GetFn));}
}
