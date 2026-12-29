using System;
using System.Runtime.InteropServices;
namespace ClientPlugin.Rendering.Interop;

/// <summary>Pictures of a frame other than the window image: the world without the HUD, or the world drawn larger (se_vulkan.h, SevkPictureKind).</summary>
public sealed partial class NativeBackend
{
    public enum PictureKind : uint { World = 1, Enlarged = 2 }
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate int RequestPictureFn(IntPtr context, uint kind);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate int GetPictureFn(IntPtr context, out uint width, out uint height, out uint pixelBytes);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate int ReadPictureFn(IntPtr context, [Out] byte[] pixels, ulong bytes);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate int SetPictureScaleFn(IntPtr context, float scale, out float applied);
    RequestPictureFn requestPicture; GetPictureFn getPicture; ReadPictureFn readPicture; SetPictureScaleFn setPictureScale;

    public void RequestPicture(PictureKind kind) { requestPicture ??= PostFunction<RequestPictureFn>("sevk_request_picture"); Check(requestPicture(context, (uint)kind), context); }
    /// <summary>The requested picture, or null when the frame had none. pixelBytes is 4 (RGBA8, display encoded) or 8 (RGBA16F scRGB).</summary>
    public byte[] ReadPicture(out int width, out int height, out int pixelBytes)
    {
        getPicture ??= PostFunction<GetPictureFn>("sevk_get_picture"); readPicture ??= PostFunction<ReadPictureFn>("sevk_read_picture");
        Check(getPicture(context, out uint w, out uint h, out uint size), context); width = checked((int)w); height = checked((int)h); pixelBytes = (int)size;
        if (w == 0 || h == 0) return null;
        var pixels = new byte[checked(width * height * pixelBytes)]; Check(readPicture(context, pixels, (ulong)pixels.LongLength), context); return pixels;
    }
    /// <summary>Draws the following worlds at this multiple of the output size, or the largest that fits, which it returns; 0 returns to normal.</summary>
    public float SetPictureScale(float scale) { setPictureScale ??= PostFunction<SetPictureScaleFn>("sevk_set_picture_scale"); Check(setPictureScale(context, scale, out float applied), context); return applied; }
}
