using VRageMath;
using VRageRender.Messages;

namespace ClientPlugin.Rendering;

// The game can send one frame with a camera that is not a number (first third-person camera in a cockpit), and
// object matrices computed from it (MyRenderComponentPlanet.Draw). DX11 passes both to the GPU, where they draw
// nothing, and is right again on the next frame. Native scene code refuses nonfinite input, so such values stop
// here and the last valid ones stay in use.
internal static class RenderInputGuard
{
    // x * 0 is 0 for every finite x and NaN otherwise: one comparison for the whole matrix.
    internal static bool Finite(in MatrixD m) =>
        m.M11 * 0 + m.M12 * 0 + m.M13 * 0 + m.M14 * 0 + m.M21 * 0 + m.M22 * 0 + m.M23 * 0 + m.M24 * 0 +
        m.M31 * 0 + m.M32 * 0 + m.M33 * 0 + m.M34 * 0 + m.M41 * 0 + m.M42 * 0 + m.M43 * 0 + m.M44 * 0 == 0;
    internal static bool Finite(in Matrix m) =>
        m.M11 * 0 + m.M12 * 0 + m.M13 * 0 + m.M14 * 0 + m.M21 * 0 + m.M22 * 0 + m.M23 * 0 + m.M24 * 0 +
        m.M31 * 0 + m.M32 * 0 + m.M33 * 0 + m.M34 * 0 + m.M41 * 0 + m.M42 * 0 + m.M43 * 0 + m.M44 * 0 == 0;
    private static bool Finite(in Vector3 v) => v.X * 0 + v.Y * 0 + v.Z * 0 == 0;
    private static bool Finite(in Vector3D v) => v.X * 0 + v.Y * 0 + v.Z * 0 == 0;

    internal static bool Finite(MyRenderMessageSetCameraViewMatrix camera) =>
        Finite(camera.ViewMatrix) && Finite(camera.CameraPosition) &&
        Finite(camera.ProjectionMatrix) && Finite(camera.ProjectionFarMatrix) &&
        camera.FOV * 0 + camera.FOVForSkybox * 0 + camera.NearPlane * 0 + camera.FarPlane * 0 +
        camera.ProjectionOffsetX * 0 + camera.ProjectionOffsetY * 0 == 0;

    // Removes the nonfinite parts of an update, so the object keeps its last valid value for each. A world matrix
    // still outranks a local one in the same message, as in stock. Returns true when something was removed.
    internal static bool Clean(MyRenderObjectUpdateData data)
    {
        bool removed = false;
        if (data.HasWorldMatrix)
        {
            data.HasLocalMatrix = false;
            if (!Finite(data.WorldMatrix)) { data.HasWorldMatrix = false; removed = true; }
        }
        else if (data.HasLocalMatrix && !Finite(data.LocalMatrix)) { data.HasLocalMatrix = false; removed = true; }
        if (data.HasLocalAABB && !(Finite(data.LocalAABB.Min) && Finite(data.LocalAABB.Max))) { data.HasLocalAABB = false; removed = true; }
        return removed;
    }
}

internal struct CameraInputGuard
{
    // The latest camera message was refused: the frame uses an older camera, or none.
    internal bool Holding { get; private set; }

    // False: ignore the message. The refused camera may have been a cut, so the first valid camera after it is one:
    // motion interpolation and voxel detail must not blend from the held camera to it.
    internal bool Accept(MyRenderMessageSetCameraViewMatrix camera, out bool smooth)
    {
        smooth = camera.Smooth && !Holding;
        Holding = !RenderInputGuard.Finite(camera);
        return !Holding;
    }
}
