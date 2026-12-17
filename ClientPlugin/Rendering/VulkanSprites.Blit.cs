using System;
using ClientPlugin.Rendering.Interop;

namespace ClientPlugin.Rendering;

// Plugin-only half of VulkanSprites (the sprite test projects compile VulkanSprites.cs alone).
internal sealed partial class VulkanSprites
{
    // The latched frame's main batch (Build) written into a reused blittable buffer: no per-sprite array copies and no
    // element-wise marshaling at the native call. Same placement as MainPackets. Returns the sprite count.
    public unsafe int MainPacketsInto(ref NativeSpriteBlit[] buffer, int width, int height)
    {
        if (width <= 0 || height <= 0) return 0;
        if (buffer.Length < buildMain.Sprites.Count) buffer = new NativeSpriteBlit[Math.Max(buildMain.Sprites.Count, buffer.Length * 2)];
        var viewport = BeginMain(width, height, buildViewportScale);
        int count = 0;
        foreach (var packet in buildMain.Sprites)
        {
            if (!PlaceMain(viewport, packet.IgnoreBounds, packet, width, height, out var placed)) continue;
            ref var copy = ref buffer[count++];
            copy.Texture = packet.Texture; copy.Angle = packet.Angle; copy.Flags = packet.Flags;
            copy.Uv[0] = packet.Uv.X; copy.Uv[1] = packet.Uv.Y; copy.Uv[2] = packet.Uv.Z; copy.Uv[3] = packet.Uv.W;
            copy.Color[0] = packet.Color.X; copy.Color[1] = packet.Color.Y; copy.Color[2] = packet.Color.Z; copy.Color[3] = packet.Color.W;
            copy.Destination[0] = placed.X; copy.Destination[1] = placed.Y; copy.Destination[2] = placed.Width; copy.Destination[3] = placed.Height;
            copy.Origin[0] = placed.OriginX; copy.Origin[1] = placed.OriginY;
            copy.Clip[0] = placed.ClipX; copy.Clip[1] = placed.ClipY; copy.Clip[2] = placed.ClipWidth; copy.Clip[3] = placed.ClipHeight;
        }
        return count;
    }
}
