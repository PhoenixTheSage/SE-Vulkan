using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using ClientPlugin.Diagnostics;
using ClientPlugin.Rendering.Content;
using ClientPlugin.Rendering.Interop;
using VRage.FileSystem;
using VRageMath;
using VRageRender;
using VRageRender.Messages;

namespace ClientPlugin.Rendering;

/// <summary>
/// Screenshots, save thumbnails and blueprint pictures. World-only ones are copied before the HUD is drawn, so the window never shows a frame
/// without it. A multiplier above 1 draws the world itself larger, without DLSS or FSR, for the few frames that ray tracing and exposure need to
/// settle; as on DX11 that picture has no HUD. Frames with a request pending are built and presented on the render thread.
/// </summary>
public sealed partial class MyVulkanRender
{
    private sealed class Capture
    {
        public string Path; public bool Notify, IgnoreSprites, NotEnlarged; public Vector2 Scale;
        public float Largest => Math.Max(Scale.X, Scale.Y);
        public bool Enlarged => Largest > 1 && !NotEnlarged;
    }
    private enum CaptureKind { None, Window, World, Enlarged }
    private const int EnlargedFrames = 32, EnlargedFramesLeast = 8;
    private readonly Queue<Capture> captures = new();
    private readonly Stopwatch enlargedSince = new();
    private CaptureKind requestedCapture; private float enlargedScale; private int enlargedFrames;

    private static CaptureKind KindOf(Capture capture) => capture.Enlarged ? CaptureKind.Enlarged : capture.IgnoreSprites ? CaptureKind.World : CaptureKind.Window;

    // Before the frame is built, with no other frame in flight: an enlarged picture changes the size it is built for.
    private void PrepareCaptures(bool world)
    {
        var capture = captures.Peek();
        if (capture.Enlarged && enlargedScale == 0)
        {
            try { if (world) enlargedScale = backend.SetPictureScale(capture.Largest); }
            catch (Exception error) { VulkanDiagnostics.Failure("Enlarged screenshot: " + error.Message); }
            if (enlargedScale < capture.Largest)
                sessionLog?.Write("Screenshot asked for " + capture.Largest + "x the screen size; " + (world ? "graphics memory and image limits allow " + Math.Max(1, enlargedScale) + "x." : "no world to enlarge."));
            enlargedFrames = 0; enlargedSince.Restart();
        }
        if (capture.Enlarged && (enlargedScale == 0 || !world)) capture.NotEnlarged = true;
        if (!capture.Enlarged) EndEnlarged();
    }
    private void EndEnlarged() { if (enlargedScale == 0) return; enlargedScale = 0; backend.SetPictureScale(0); }

    private void RequestCapture()
    {
        requestedCapture = CaptureKind.None; var kind = KindOf(captures.Peek());
        // Slow frames settle for less, so the game does not stand still for long.
        if (kind == CaptureKind.Enlarged && ++enlargedFrames < EnlargedFrames && (enlargedFrames < EnlargedFramesLeast || enlargedSince.Elapsed.TotalSeconds < 2)) return;
        if (kind == CaptureKind.Window) backend.RequestReadback(); else backend.RequestPicture(kind == CaptureKind.World ? NativeBackend.PictureKind.World : NativeBackend.PictureKind.Enlarged);
        requestedCapture = kind;
    }

    // Every waiting capture of the kind this frame was asked for; others follow in later frames.
    private void CompleteCaptures()
    {
        var kind = requestedCapture; requestedCapture = CaptureKind.None; if (kind == CaptureKind.None) return;
        byte[] pixels = null; int width = 0, height = 0, pixelBytes = 4; string failure = null; float scale = enlargedScale;
        try
        {
            if (kind == CaptureKind.Window)
            {
                var extent = backend.GetStats(); width = (int)extent.Width; height = (int)extent.Height;
                bool hdr = GuestBridge.HdrScreenshotPaperWhite > 0 && backend.GetDisplayInfo().HdrActive != 0;
                pixels = hdr ? backend.ReadbackHdr(width, height) : backend.Readback(width, height); if (hdr) pixelBytes = 8;
            }
            else pixels = backend.ReadPicture(out width, out height, out pixelBytes);
        }
        catch (Exception error) { failure = error.Message; }
        if (kind == CaptureKind.Enlarged)
        {
            EndEnlarged();
            // Nothing larger to show: the same picture at screen size, next frame.
            if (pixels == null) { captures.Peek().NotEnlarged = true; return; }
        }
        byte[] sdr = null; float asked = captures.Peek().Largest;
        while (captures.Count > 0 && KindOf(captures.Peek()) == kind && (kind != CaptureKind.Enlarged || captures.Peek().Largest == asked))
        {
            var capture = captures.Dequeue(); bool success = false;
            try
            {
                if (pixels == null) throw new InvalidOperationException(failure ?? "The frame had no picture.");
                string path = capture.Path;
                if (string.IsNullOrEmpty(path)) path = Path.Combine(MyFileSystem.UserDataPath, "Screenshots", "Vulkan-" + DateTime.UtcNow.ToString("yyyyMMdd-HHmmssfff") + ".png");
                // What the picture itself does not cover of the requested scale: all of it below 1, a side's difference above.
                float drawn = capture.Largest > 1 ? capture.Largest : 1;
                int targetWidth = capture.Scale.X > 0 ? MathHelper.Clamp((int)(width * (capture.Scale.X / drawn)), 1, width) : width, targetHeight = capture.Scale.Y > 0 ? MathHelper.Clamp((int)(height * (capture.Scale.Y / drawn)), 1, height) : height;
                bool whole = targetWidth == width && targetHeight == height; float paperWhite = GuestBridge.HdrScreenshotPaperWhite;
                // HdrRender's DX11 behaviour: a PNG request on an HDR display keeps the original as EXR beside a paper-white SDR PNG.
                if (pixelBytes == 8 && whole && paperWhite > 0 && string.Equals(Path.GetExtension(path), ".png", StringComparison.OrdinalIgnoreCase)) HdrScreenshot.Save(path, width, height, pixels, paperWhite);
                else
                {
                    sdr ??= pixelBytes == 8 ? HdrScreenshot.ToSdr(pixels, width, height, paperWhite > 0 ? paperWhite : 80) : pixels;
                    PictureFile.Save(path, targetWidth, targetHeight, PictureFile.Shrink(sdr, width, height, targetWidth, targetHeight));
                }
                capture.Path = path; success = true;
                VulkanDiagnostics.Set("Screenshot readback", SubsystemState.Active, kind + " picture " + targetWidth + "x" + targetHeight + (kind == CaptureKind.Enlarged ? ", drawn at " + scale + "x" : "") + " written on request.", backend.GetStats().SubmittedFrames);
            }
            catch (Exception error) { VulkanDiagnostics.Failure("Screenshot: " + error.Message); }
            var response = MyRenderProxy.MessagePool.Get<MyRenderMessageScreenshotTaken>(MyRenderMessageEnum.ScreenshotTaken);
            response.Success = success; response.Filename = capture.Path; response.ShowNotification = capture.Notify; EnqueueOutputMessage(response);
        }
    }
}
