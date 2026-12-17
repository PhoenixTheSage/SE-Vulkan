using VRageMath;

namespace ClientPlugin.Rendering;

// Per-frame view frustums from a ring instead of new ones: each BoundingFrustumD allocates its plane and corner arrays,
// and several were built every frame. Frames hold a frustum only while they are in flight (render, build, launch), far
// fewer than the ring's size, so an entry is rewritten only after its frame is done.
internal sealed class FrustumRing
{
    readonly BoundingFrustumD[] items=new BoundingFrustumD[8];int next;
    public BoundingFrustumD Next(MatrixD matrix)
    {
        next=(next+1)&7;
        var frustum=items[next];
        if(frustum==null)items[next]=frustum=new BoundingFrustumD(matrix);else frustum.Matrix=matrix;
        return frustum;
    }
}
