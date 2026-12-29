using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using SixLabors.ImageSharp.PixelFormats;
using VRage.Render.Image;
using VRageMath;

namespace ClientPlugin.Rendering.Content;

/// <summary>Shrinks a finished picture and writes it in the format its file name asks for, as DX11 does (save thumbnails are JPEG).</summary>
internal static class PictureFile
{
    static readonly float[] Linear = BuildLinear();
    static float[] BuildLinear()
    {
        var table = new float[256];
        for (int i = 0; i < 256; ++i) { double c = i / 255.0; table[i] = (float)(c <= .04045 ? c / 12.92 : Math.Pow((c + .055) / 1.055, 2.4)); }
        return table;
    }
    static byte Encode(float c) => (byte)Math.Round(Math.Min(1, Math.Max(0, c <= .0031308f ? c * 12.92 : 1.055 * Math.Pow(c, 1 / 2.4) - .055)) * 255);

    /// <summary>Averages every source pixel under each target pixel, in linear light. Opaque.</summary>
    public static byte[] Shrink(byte[] rgba, int width, int height, int targetWidth, int targetHeight)
    {
        if (rgba.Length != checked(width * height * 4)) throw new ArgumentException("RGBA dimensions mismatch.");
        if (targetWidth < 1 || targetHeight < 1 || targetWidth > width || targetHeight > height) throw new ArgumentOutOfRangeException(nameof(targetWidth));
        if (targetWidth == width && targetHeight == height) return rgba;
        var result = new byte[targetWidth * targetHeight * 4]; double stepX = (double)width / targetWidth, stepY = (double)height / targetHeight;
        Parallel.For(0, targetHeight, y =>
        {
            double top = y * stepY, bottom = top + stepY; int lastY = Math.Min(height - 1, (int)Math.Ceiling(bottom) - 1);
            for (int x = 0; x < targetWidth; ++x)
            {
                double left = x * stepX, right = left + stepX; int lastX = Math.Min(width - 1, (int)Math.Ceiling(right) - 1);
                float r = 0, g = 0, b = 0, sum = 0;
                for (int sy = (int)top; sy <= lastY; ++sy)
                {
                    double rowWeight = Math.Min(bottom, sy + 1) - Math.Max(top, sy);
                    for (int sx = (int)left; sx <= lastX; ++sx)
                    {
                        float weight = (float)(rowWeight * (Math.Min(right, sx + 1) - Math.Max(left, sx))); int at = (sy * width + sx) * 4;
                        r += Linear[rgba[at]] * weight; g += Linear[rgba[at + 1]] * weight; b += Linear[rgba[at + 2]] * weight; sum += weight;
                    }
                }
                int to = (y * targetWidth + x) * 4;
                result[to] = Encode(r / sum); result[to + 1] = Encode(g / sum); result[to + 2] = Encode(b / sum); result[to + 3] = 255;
            }
        });
        return result;
    }

    public static void Save(string path, int width, int height, byte[] rgba)
    {
        string extension = Path.GetExtension(path).ToLowerInvariant();
        if (extension is not (".jpg" or ".jpeg" or ".bmp")) { PngWriter.Save(path, width, height, rgba); return; }
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path)));
        using var file = File.Create(path); var pin = GCHandle.Alloc(rgba, GCHandleType.Pinned);
        try { MyImage.Save<Rgba32>(file, extension == ".bmp" ? MyImage.FileFormat.Bmp : MyImage.FileFormat.Jpg, pin.AddrOfPinnedObject(), width * 4, new Vector2I(width, height), 4); }
        finally { pin.Free(); }
    }
}
