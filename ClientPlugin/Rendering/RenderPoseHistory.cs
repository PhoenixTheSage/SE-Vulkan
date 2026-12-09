using System;
using VRageMath;

namespace ClientPlugin.Rendering;

// The render thread samples committed simulation poses one tick behind. Never
// feed interpolated poses back into gameplay, network state, or pose history.
internal struct RenderPoseHistory
{
    private MatrixD previous, current;
    private double previousTime, currentTime;
    private bool canBlend;

    internal bool Push(MatrixD pose, double time, bool continuous)
    {
        if (time == currentTime && time > 0)
        {
            current = pose;
            canBlend &= continuous;
        }
        else
        {
            previous = current;
            previousTime = currentTime;
            current = pose;
            currentTime = time;
            canBlend = continuous && previousTime > 0 && time > previousTime &&
                time - previousTime <= .1 && Vector3D.DistanceSquared(previous.Translation, pose.Translation) <= 100;
        }
        return canBlend && previous != current;
    }

    internal MatrixD Sample(double frameTime, double elapsed, out bool blended)
    {
        blended = false;
        if (!canBlend || frameTime != currentTime || previous == current) return current;
        double alpha = Math.Max(0, Math.Min(1, elapsed / (currentTime - previousTime)));
        if (alpha >= 1 || !Rigid(previous) || !Rigid(current)) return current;
        blended = true;
        var rotation = Quaternion.Slerp(Quaternion.CreateFromRotationMatrix((Matrix)previous),
            Quaternion.CreateFromRotationMatrix((Matrix)current), (float)alpha);
        var pose = MatrixD.CreateFromQuaternion(rotation);
        pose.Translation = Vector3D.Lerp(previous.Translation, current.Translation, alpha);
        return pose;
    }

    private static bool Rigid(MatrixD pose) =>
        Math.Abs(pose.Right.LengthSquared() - 1) < .001 &&
        Math.Abs(pose.Up.LengthSquared() - 1) < .001 &&
        Math.Abs(pose.Backward.LengthSquared() - 1) < .001 &&
        Math.Abs(Vector3D.Dot(Vector3D.Cross(pose.Right, pose.Up), pose.Backward) - 1) < .001;
}
