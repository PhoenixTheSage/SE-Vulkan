using System;
using System.Collections.Generic;
using ClientPlugin.Rendering.Content;
using ClientPlugin.Rendering.Interop;
using VRage.Render.Scene;
using VRage.Utils;
using VRageMath;
using VRageRender;

namespace ClientPlugin.Rendering.Scene
{
    /// <summary>World-space billboard packets copied before game pools can recycle them.</summary>
    internal sealed class VulkanBillboards : IMyBillboardsHelper, IDisposable
    {
        private readonly VulkanScene scene;
        private readonly NativeBackend backend;
        private readonly List<MyBillboard> generated = new List<MyBillboard>();
        // Frame split (milestone 6): Collect (Apply) fills the collected* buffers and Latch (the hand-off) swaps them
        // into the ones Build prepares and emits, so a concurrent Apply never rewrites the frame Build is emitting.
        private List<MyBillboard> frame = new List<MyBillboard>(), collected = new List<MyBillboard>();
        private readonly List<MyBillboard> hudFrame = new List<MyBillboard>();
        private readonly List<ulong> handles = new List<ulong>();
        private static readonly uint[] Indices = { 0, 1, 2, 0, 2, 3 };
        public long Submitted { get; private set; }
        public long Unsupported { get; private set; }
        // Cumulative ownership-boundary diagnostics; late shared-list reads may
        // already point at the next frame when recording is pipelined.
        public long HudCollected { get; private set; }
        public long HudEmitted { get; private set; }
        public long HudDisabled { get; private set; }
        public object HudPreview { get; private set; }
        static readonly bool TraceHud = System.Environment.GetEnvironmentVariable("SE_VULKAN_HUD_AUDIT")=="1";

        public VulkanBillboards(VulkanScene scene, NativeBackend backend) { this.scene = scene; this.backend = backend; }

        public void Draw(MySharedData shared){Collect(shared);Latch();Prepare();EmitPackets(backend.BillboardPackets);}
        public void Latch(){(frame,collected)=(collected,frame);(matrices,collectedMatrices)=(collectedMatrices,matrices);(hiddenParent,collectedHidden)=(collectedHidden,hiddenParent);haveShared=collectedShared;cameraWorld=collectedCameraWorld;}
        // Frame split (milestone 1): Apply collects at its end; Build appends what was generated since (flares) and emits.
        public void DrawCollected(){DrainGenerated(frame);Prepare();EmitPackets(backend.BillboardPackets);}
        // Fork (job graph, plan 2.2): the render thread collects at the serial point; a worker then runs
        // the flares, whose glare billboards go to a private capture list and follow the collected
        // generated billboards exactly as they would through the queue, then prepares and emits into a
        // pending list with resident-only texture reads. FinishAhead appends it on the render thread; a
        // texture miss instead re-emits there from the same prepared frame.
        [ThreadStatic] private static List<MyBillboard> capture;
        private readonly List<MyBillboard> flareCapture = new List<MyBillboard>();
        private readonly List<NativeBillboardDraw> pending = new List<NativeBillboardDraw>();
        private bool pendingReady;
        // The collected frame's view-projections, copied so Build never reads the game's read buffer.
        private Dictionary<int, MyBillboardViewProjection> matrices = new Dictionary<int, MyBillboardViewProjection>(), collectedMatrices = new Dictionary<int, MyBillboardViewProjection>();
        private bool haveShared, collectedShared;
        // The collected frame's camera world (stock InvViewD) for SE 1.211 camera-parented billboards.
        private MatrixD cameraWorld = MatrixD.Identity, collectedCameraWorld = MatrixD.Identity;
        public long AheadFrames { get; private set; }
        public long AheadFallbacks { get; private set; }
        public static bool Verify = System.Environment.GetEnvironmentVariable("SE_VULKAN_EFFECTS_VERIFY") == "1";
        private readonly List<NativeBillboardDraw> verifyScratch = new List<NativeBillboardDraw>();
        public long VerifyMatches { get; private set; }
        public long VerifyMismatches { get; private set; }
        public void EmitAhead(Action flares)
        {
            pendingReady = false; pending.Clear(); flareCapture.Clear(); DrainGenerated(frame);
            capture = flareCapture; try { flares(); } finally { capture = null; }
            frame.AddRange(flareCapture); flareCapture.Clear();
            Prepare();
            long submitted = Submitted, unsupported = Unsupported;
            try { using (VulkanTextureCache.ResidentOnly()) EmitPackets(pending); pendingReady = true; }
            catch (VulkanTextureCache.TextureNotResident) { pending.Clear(); Submitted = submitted; Unsupported = unsupported; }
        }
        public void FinishAhead()
        {
            if (pendingReady)
            {
                // Self-check (SE_VULKAN_EFFECTS_VERIFY=1): re-emit the same prepared frame here and compare.
                if (Verify) { verifyScratch.Clear(); long submitted = Submitted, unsupported = Unsupported; EmitPackets(verifyScratch); Submitted = submitted; Unsupported = unsupported;
                    if (SamePackets(verifyScratch, pending)) VerifyMatches++; else VerifyMismatches++; }
                backend.BillboardPackets.AddRange(pending); pending.Clear(); pendingReady = false; AheadFrames++; return;
            }
            AheadFallbacks++; EmitPackets(backend.BillboardPackets);
        }
        public void Collect(MySharedData shared)
        {
            var into = collected;
            into.Clear(); collectedMatrices.Clear(); collectedShared = shared != null; collectedCameraWorld = scene.CameraWorld;
            if (shared != null)
            {
                foreach (MyBillboard billboard in shared.Billboards.Read.Billboards) into.Add(Copy(billboard));
                shared.ApplyActionOnPersistentBillboards(billboard => into.Add(Copy(billboard)));
                foreach (var entry in shared.Billboards.Read.Matrices) collectedMatrices[entry.Key] = entry.Value;
                RebaseHud(into, scene.GameCameraWorld, collectedCameraWorld, scene.SideCamera);
            }
            DrainGenerated(into);
            if(TraceHud)foreach(var b in into)if(b.BlendType==MyBillboard.BlendTypeEnum.PostPP||b.BlendType==MyBillboard.BlendTypeEnum.LDR){
                ++HudCollected;
                if(HudPreview==null)
                    HudPreview=new { b.Material,b.BlendType,b.Position0,b.Position1,b.Position2,b.Position3,b.Color,b.ColorIntensity,b.ParentID,b.CustomViewProjection };
            }
            ResolveParents(into, collectedHidden, collectedCameraWorld);
        }
        // Parented billboards follow a game actor that Apply moves and destroys: resolve them while collecting, into
        // world space, exactly as emission and the sort key did. A missing or hidden parent keeps its place in the
        // (unstable) sort and is skipped at emission.
        private HashSet<MyBillboard> hiddenParent = new HashSet<MyBillboard>(), collectedHidden = new HashSet<MyBillboard>();
        private static void ResolveParents(List<MyBillboard> frame, HashSet<MyBillboard> hiddenParent, MatrixD cameraWorld)
        {
            hiddenParent.Clear();
            foreach (MyBillboard billboard in frame)
            {
                if (billboard.ParentID == uint.MaxValue) continue;
                if (billboard.ParentID == MyBillboard.PARENT_ID_CAMERA)
                {
                    billboard.ParentID = uint.MaxValue;
                    ToCameraWorld(billboard, ref billboard.Position0, ref billboard.Position1, ref billboard.Position2, ref billboard.Position3, ref cameraWorld);
                    continue;
                }
                MyActor actor = MyIDTracker<MyActor>.FindByID(billboard.ParentID);
                billboard.ParentID = uint.MaxValue;
                if (actor == null) { hiddenParent.Add(billboard); continue; }
                if (!VulkanScene.IsVisible(actor)) hiddenParent.Add(billboard);
                MatrixD parent = actor.WorldMatrix;
                billboard.Position0 = Vector3D.Transform(billboard.Position0, parent);
                if (billboard.LocalType == MyBillboard.LocalTypeEnum.Line) billboard.Position1 = Vector3D.TransformNormal(billboard.Position1, parent);
                else if (billboard.LocalType == MyBillboard.LocalTypeEnum.Custom)
                { billboard.Position1 = Vector3D.Transform(billboard.Position1, parent); billboard.Position2 = Vector3D.Transform(billboard.Position2, parent); billboard.Position3 = Vector3D.Transform(billboard.Position3, parent); }
            }
        }
        // Screen-anchored HUD (Rich HUD, Text HUD API, cockpit overlays) is submitted in world space a few
        // centimetres in front of the game's camera for that update. Motion interpolation draws from a camera
        // blended between the last two updates, and at 5 cm even a millimetre or a fraction of a degree of
        // difference moves the HUD across the screen, snapping back at every update. Stock DX11 draws with the
        // game's camera, so the HUD is screen-locked; keep it so here by carrying each near-camera LDR/PostPP
        // billboard from the game camera's frame into the drawn camera's frame. World-anchored ones further
        // away keep their world position.
        internal const double HudRebaseRadius = 2;
        internal long HudRebased { get; private set; }
        private void RebaseHud(List<MyBillboard> frame, MatrixD game, MatrixD drawn, Vector3D drawnPosition)
        {
            Vector3D gamePosition = game.Translation;
            game.Translation = Vector3D.Zero; drawn.Translation = Vector3D.Zero;
            if (gamePosition == drawnPosition && game == drawn) return;
            MatrixD rotation = MatrixD.Transpose(game) * drawn;
            Vector3D Map(Vector3D p) => drawnPosition + Vector3D.TransformNormal(p - gamePosition, rotation);
            foreach (MyBillboard billboard in frame)
            {
                if ((billboard.BlendType != MyBillboard.BlendTypeEnum.LDR && billboard.BlendType != MyBillboard.BlendTypeEnum.PostPP)
                    || billboard.ParentID != uint.MaxValue || billboard.CustomViewProjection != -1
                    || Vector3D.DistanceSquared(billboard.Position0, gamePosition) > HudRebaseRadius * HudRebaseRadius) continue;
                billboard.Position0 = Map(billboard.Position0);
                if (billboard.LocalType == MyBillboard.LocalTypeEnum.Line) billboard.Position1 = Vector3D.TransformNormal(billboard.Position1, rotation);
                else if (billboard.LocalType == MyBillboard.LocalTypeEnum.Custom)
                { billboard.Position1 = Map(billboard.Position1); billboard.Position2 = Map(billboard.Position2); billboard.Position3 = Map(billboard.Position3); }
                if (billboard is MyTriangleBillboard triangle) triangle.Normal0 = Vector3.TransformNormal(triangle.Normal0, (Matrix)rotation);
                HudRebased++;
            }
        }
        private void DrainGenerated(List<MyBillboard> into) { lock (generated) { into.AddRange(generated); generated.Clear(); } }
        private float[] projectionScratch,projectionRow;
        private void Prepare()
        {
            // Reused: native copies the block during the call (a new block and 33 matrix arrays a frame before).
            var projections=projectionScratch??=new float[512];var row=projectionRow??=new float[16];NativeBackend.MatrixValues(MatrixD.Identity,row);for(int j=0;j<32;j++)Array.Copy(row,0,projections,j*16,16);
            if(haveShared)foreach(var entry in matrices){if(entry.Key<0 || entry.Key>=32)continue;var data=entry.Value;float width=backend.PresentationWidth,height=backend.PresentationHeight;MatrixD viewport=MatrixD.Identity;viewport.M11=data.Viewport.Width/width;viewport.M22=data.Viewport.Height/height;viewport.M41=data.Viewport.OffsetX/width;viewport.M42=(height-data.Viewport.OffsetY-data.Viewport.Height)/height;MatrixD matrix=data.ViewAtZero*data.Projection*viewport;NativeBackend.MatrixValues(matrix,row);Array.Copy(row,0,projections,entry.Key*16,16);}backend.SetBillboardProjections(projections);
            Vector3D camera = scene.FrameView.CameraPosition;
            // Keen deliberately leaves LDR/PostPP in submission order. HUD
            // backgrounds, labels and cursor share a plane and alpha-compose
            // in that order; sorting their corners by distance hides controls.
            hudFrame.Clear();
            int worldCount = 0;
            for (int i = 0; i < frame.Count; ++i)
            {
                MyBillboard billboard = frame[i];
                if (billboard.BlendType == MyBillboard.BlendTypeEnum.LDR || billboard.BlendType == MyBillboard.BlendTypeEnum.PostPP)
                    hudFrame.Add(billboard);
                else
                    frame[worldCount++] = billboard;
            }
            frame.RemoveRange(worldCount, frame.Count - worldCount);
            frame.Sort((a, b) =>
            {
                int bucket = Bucket(a.BlendType).CompareTo(Bucket(b.BlendType));
                return bucket != 0 ? bucket : Vector3D.DistanceSquared(WorldPosition(b, cameraWorld), camera).CompareTo(Vector3D.DistanceSquared(WorldPosition(a, cameraWorld), camera));
            });
            frame.AddRange(hudFrame);
        }
        private void EmitPackets(List<NativeBillboardDraw> target)
        {
            Vector3D camera = scene.FrameView.CameraPosition;
            for (int i = 0; i < frame.Count; ++i)
            {
                MyBillboard billboard = frame[i];
                if (hiddenParent.Contains(billboard)) continue;
                var settings=scene.RenderSettings;
                bool enabled=settings.DrawBillboards && (billboard.BlendType==MyBillboard.BlendTypeEnum.Standard?settings.DrawBillboardsStandard:billboard.BlendType==MyBillboard.BlendTypeEnum.AdditiveBottom?settings.DrawBillboardsBottom:billboard.BlendType==MyBillboard.BlendTypeEnum.AdditiveTop?settings.DrawBillboardsTop:billboard.BlendType==MyBillboard.BlendTypeEnum.LDR?settings.DrawBillboardsLDR:settings.DrawBillboardsPostPP);
                if(!enabled){if(TraceHud&&(billboard.BlendType==MyBillboard.BlendTypeEnum.PostPP||billboard.BlendType==MyBillboard.BlendTypeEnum.LDR))++HudDisabled;continue;}
                Vector3D billboardCamera=camera;
                if(billboard.CustomViewProjection!=-1){if(billboard.CustomViewProjection<0 || billboard.CustomViewProjection>=32 || !haveShared || !matrices.TryGetValue(billboard.CustomViewProjection,out var custom)){Unsupported++;continue;}billboardCamera=custom.CameraPosition;}
                MyTransparentMaterial material = MyTransparentMaterials.GetMaterial(billboard.Material);
                Vector3D a = billboard.Position0, b = billboard.Position1, c = billboard.Position2, d = billboard.Position3;
                if (billboard.ParentID == MyBillboard.PARENT_ID_CAMERA) ToCameraWorld(billboard, ref a, ref b, ref c, ref d, ref cameraWorld);
                else if (billboard.ParentID != uint.MaxValue)
                {
                    MyActor actor = MyIDTracker<MyActor>.FindByID(billboard.ParentID);
                    if (actor == null || !VulkanScene.IsVisible(actor)) continue;
                    MatrixD parent = actor.WorldMatrix;
                    a = Vector3D.Transform(a, parent);
                    if (billboard.LocalType == MyBillboard.LocalTypeEnum.Line) b = Vector3D.TransformNormal(b, parent);
                    else if (billboard.LocalType == MyBillboard.LocalTypeEnum.Custom)
                    { b = Vector3D.Transform(b, parent); c = Vector3D.Transform(c, parent); d = Vector3D.Transform(d, parent); }
                }
                if (billboard.LocalType == MyBillboard.LocalTypeEnum.Point)
                {
                    float radius = (float)c.X, angle = (float)c.Y;
                    Vector3D forward = billboardCamera - a;
                    if (forward.LengthSquared() < 0.000001) continue;
                    forward.Normalize();
                    Vector3D right = Vector3D.Cross(Math.Abs(forward.Y) > .99 ? Vector3D.Right : Vector3D.Up, forward);
                    right.Normalize(); Vector3D up = Vector3D.Cross(forward, right);
                    Vector3D rotatedRight = right * Math.Cos(angle) + up * Math.Sin(angle);
                    Vector3D rotatedUp = up * Math.Cos(angle) - right * Math.Sin(angle);
                    Corners(a, rotatedRight, rotatedUp, radius, radius, out a, out b, out c, out d);
                }
                else if (billboard.LocalType == MyBillboard.LocalTypeEnum.Line)
                {
                    Vector3D line = b;
                    if (line.LengthSquared() < 0.000001) continue;
                    line.Normalize();
                    Vector3D end = a + line * c.X;
                    Vector3D side = Vector3D.Cross(line, billboardCamera - a);
                    if (side.LengthSquared() < 0.000001) continue;
                    side.Normalize(); side *= c.Y * .5;
                    b = end - side; c = end + side; d = a + side; a -= side;
                }
                Vector3D center = (a+b+c+d)*.25;
                Vector2 uv0=material.UVOffset+billboard.UVOffset*material.UVSize,uv1=uv0+material.UVSize*billboard.UVSize;
                if(TraceHud&&(billboard.BlendType==MyBillboard.BlendTypeEnum.PostPP||billboard.BlendType==MyBillboard.BlendTypeEnum.LDR))++HudEmitted;
                var vertices=new float[20];void V(int index,Vector3D point,Vector2 uv){if(billboard.CustomViewProjection==-1)point-=camera;int j=index*5;vertices[j]=(float)point.X;vertices[j+1]=(float)point.Y;vertices[j+2]=(float)point.Z;vertices[j+3]=uv.X;vertices[j+4]=uv.Y;}
                var triangle = billboard as MyTriangleBillboard;
                if (triangle != null)
                {
                    // Match Keen: the quad's second triangle is degenerate, and
                    // triangle UVs are already final (including font atlas UVs).
                    V(0,a,triangle.UV0);V(1,b,triangle.UV1);V(2,c,triangle.UV2);V(3,c,triangle.UV2);
                }
                else
                {
                    V(0,a,uv0);V(1,b,new Vector2(uv1.X,uv0.Y));V(2,c,uv1);V(3,d,new Vector2(uv0.X,uv1.Y));
                }
                var data=new byte[48];Vector4 color=billboard.Color;color.X*=billboard.ColorIntensity;color.Y*=billboard.ColorIntensity;color.Z*=billboard.ColorIntensity;
                PutFloat(data,0,color.X);PutFloat(data,4,color.Y);PutFloat(data,8,color.Z);PutFloat(data,12,color.W);PutInt(data,16,billboard.CustomViewProjection);
                Vector3 normal=(Vector3)Vector3D.Cross(b-a,d-a);if(normal.LengthSquared()>1e-10f)normal.Normalize();
                if (triangle != null) normal = triangle.Normal0;
                PutFloat(data,20,billboard.Reflectivity);PutFloat(data,24,material.AlphaSaturation);PutFloat(data,28,billboard.AlphaCutout);PutFloat(data,32,normal.X);PutFloat(data,36,normal.Y);PutFloat(data,40,normal.Z);PutFloat(data,44,billboard.SoftParticleDistanceScale*material.SoftParticleDistanceScale);
                // 32: Keen's emissive producer signal (ColorIntensity > 1), which HdrRender lifts by LdrIntensity under HDR.
                uint flags=(material.CanBeAffectedByOtherLights?1u:0u)|(material.SoftParticleDistanceScale>0?2u:0u)|(material.AlphaCutout?4u:0u)|(billboard.ColorIntensity>1f?32u:0u);
                uint bucket=billboard.BlendType==MyBillboard.BlendTypeEnum.Standard?1u:billboard.BlendType==MyBillboard.BlendTypeEnum.AdditiveBottom?0u:billboard.BlendType==MyBillboard.BlendTypeEnum.AdditiveTop?2u:billboard.BlendType==MyBillboard.BlendTypeEnum.LDR?3u:4u;
                ulong texture=scene.TextureCache.GetTexture(material.Texture);if(scene.TextureCache.IsSingleChannel(texture))flags|=16;if(bucket!=1)flags|=8;if(target.Count>=32768){Unsupported++;continue;}
                target.Add(new NativeBillboardDraw{Texture=texture,Flags=flags,Bucket=bucket,Vertices=vertices,Data=data});
                Submitted++;
            }
        }

        // In-place little-endian writes: the packet's float[4]/float[7]/GetBytes temporaries were three of its five
        // allocations, per billboard per frame (Docs/Performance-2026-12-22-ExplosionStall.md).
        private static unsafe void PutFloat(byte[] data, int at, float value) { fixed (byte* p = &data[at]) *(float*)p = value; }
        private static unsafe void PutInt(byte[] data, int at, int value) { fixed (byte* p = &data[at]) *(int*)p = value; }
        private static bool SamePackets(List<NativeBillboardDraw> a, List<NativeBillboardDraw> b)
        {
            if (a.Count != b.Count) return false;
            for (int i = 0; i < a.Count; i++)
            {
                var x = a[i]; var y = b[i];
                if (x.Texture != y.Texture || x.Flags != y.Flags || x.Bucket != y.Bucket || x.Vertices.Length != y.Vertices.Length || x.Data.Length != y.Data.Length) return false;
                for (int j = 0; j < x.Vertices.Length; j++) if (BitConverter.ToInt32(BitConverter.GetBytes(x.Vertices[j]), 0) != BitConverter.ToInt32(BitConverter.GetBytes(y.Vertices[j]), 0)) return false; // verify mode only
                for (int j = 0; j < x.Data.Length; j++) if (x.Data[j] != y.Data[j]) return false;
            }
            return true;
        }
        private static int Bucket(MyBillboard.BlendTypeEnum blend) => blend == MyBillboard.BlendTypeEnum.AdditiveBottom ? 0 : blend == MyBillboard.BlendTypeEnum.Standard ? 1 : (int)blend;
        // SE 1.211 MyBillboardRenderer.TryGetParentMatrix: a PARENT_ID_CAMERA billboard follows the main camera (InvViewD)
        // when it uses the main view projection; with a custom view projection its positions stay untransformed.
        private static void ToCameraWorld(MyBillboard billboard, ref Vector3D a, ref Vector3D b, ref Vector3D c, ref Vector3D d, ref MatrixD cameraWorld)
        {
            if (billboard.CustomViewProjection != -1) return;
            a = Vector3D.Transform(a, cameraWorld);
            if (billboard.LocalType == MyBillboard.LocalTypeEnum.Line) b = Vector3D.TransformNormal(b, cameraWorld);
            else if (billboard.LocalType == MyBillboard.LocalTypeEnum.Custom)
            { b = Vector3D.Transform(b, cameraWorld); c = Vector3D.Transform(c, cameraWorld); d = Vector3D.Transform(d, cameraWorld); }
        }
        private static Vector3D WorldPosition(MyBillboard billboard, MatrixD cameraWorld)
        {
            if (billboard.ParentID == uint.MaxValue) return billboard.Position0;
            if (billboard.ParentID == MyBillboard.PARENT_ID_CAMERA)
                return billboard.CustomViewProjection == -1 ? Vector3D.Transform(billboard.Position0, cameraWorld) : billboard.Position0;
            MyActor actor = MyIDTracker<MyActor>.FindByID(billboard.ParentID);
            return actor == null ? billboard.Position0 : Vector3D.Transform(billboard.Position0, actor.WorldMatrix);
        }

        private static MyBillboard Copy(MyBillboard b)
        {
            // Rich HUD submits pooled MyTriangleBillboards. Preserve the subtype
            // and its payload before the producer can reuse the source object.
            MyBillboard copy = b is MyTriangleBillboard triangle
                ? new MyTriangleBillboard { UV0 = triangle.UV0, UV1 = triangle.UV1, UV2 = triangle.UV2, Normal0 = triangle.Normal0 }
                : new MyBillboard();
            copy.Material = b.Material; copy.BlendType = b.BlendType;
            copy.Position0 = b.Position0; copy.Position1 = b.Position1; copy.Position2 = b.Position2; copy.Position3 = b.Position3;
            copy.Color = b.Color; copy.ColorIntensity = b.ColorIntensity; copy.Reflectivity = b.Reflectivity;
            copy.AlphaCutout = b.AlphaCutout; copy.SoftParticleDistanceScale = b.SoftParticleDistanceScale;
            copy.UVOffset = b.UVOffset; copy.UVSize = b.UVSize; copy.LocalType = b.LocalType;
            copy.ParentID = b.ParentID; copy.CustomViewProjection = b.CustomViewProjection;
            return copy;
        }

        public void AddPointBillboard(MyStringId material, Vector4 color, Vector3D origin, float radius, float angle, MyBillboard.BlendTypeEnum blendType = MyBillboard.BlendTypeEnum.Standard, int customViewProjection = -1, float intensity = 1)
        {
            Enqueue(new MyBillboard { Material = material, Color = ApplyMaterial(color, material, origin), Position0 = origin, Position2 = new Vector3D(radius, angle, 0), LocalType = MyBillboard.LocalTypeEnum.Point, BlendType = blendType, ColorIntensity = intensity,SoftParticleDistanceScale=1, CustomViewProjection = customViewProjection, UVSize = Vector2.One });
        }
        public void AddLineBillboard(MyStringId material, Vector4 color, Vector3D origin, Vector3 directionNormalized, float length, float thickness, MyBillboard.BlendTypeEnum blendType = MyBillboard.BlendTypeEnum.Standard, int customViewProjection = -1, float intensity = 1)
        {
            Enqueue(new MyBillboard { Material = material, Color = ApplyMaterial(color, material, origin), Position0 = origin, Position1 = directionNormalized, Position2 = new Vector3D(length, thickness, 0), LocalType = MyBillboard.LocalTypeEnum.Line, BlendType = blendType, ColorIntensity = intensity,SoftParticleDistanceScale=1, CustomViewProjection = customViewProjection, UVSize = Vector2.One });
        }
        public void AddBillboardOriented(MyStringId material, Vector4 color, Vector3D origin, Vector3 leftVector, Vector3 upVector, float radiusX, float radiusY, MyBillboard.BlendTypeEnum blendType = MyBillboard.BlendTypeEnum.Standard, float softParticleDistanceScale = 1, int customViewProjection = -1)
        {
            Vector3D a, b, c, d;
            Corners(origin, -leftVector, upVector, radiusX, radiusY, out a, out b, out c, out d);
            Enqueue(new MyBillboard { Material = material, Color = ApplyMaterial(color, material, origin), Position0 = a, Position1 = b, Position2 = c, Position3 = d, BlendType = blendType, ColorIntensity = 1,SoftParticleDistanceScale=softParticleDistanceScale, CustomViewProjection = customViewProjection, UVSize = Vector2.One });
        }
        public void AddBillboardRotated(MyStringId material,Vector4 color,Vector3D origin,Vector3D camera,float radiusX,float radiusY,MyBillboard.BlendTypeEnum blendType)
        {
            // Stock rotated flares use the world-up basis, independently of
            // camera roll, including its pole and near-origin handling.
            if(!MyUtils.GetBillboardQuadAdvancedRotated(out var quad,origin,radiusX,radiusY,0,camera))return;
            Enqueue(new MyBillboard{Material=material,Color=ApplyMaterial(color,material,origin),Position0=quad.Point0,Position1=quad.Point1,Position2=quad.Point2,Position3=quad.Point3,BlendType=blendType,ColorIntensity=1,SoftParticleDistanceScale=1,CustomViewProjection=-1,UVSize=Vector2.One});
        }
        private void Enqueue(MyBillboard billboard) { var target = capture; if (target != null) { target.Add(billboard); return; } lock (generated) generated.Add(billboard); }
        private Vector4 ApplyMaterial(Vector4 color, MyStringId id, Vector3D origin)
        {
            var material = MyTransparentMaterials.GetMaterial(id);
            color *= material.Color;
            if (material.AlphaMistingEnable)
            {
                double distance = Vector3D.Distance(origin, scene.SideCamera);
                float span = material.AlphaMistingEnd - material.AlphaMistingStart;
                color *= span > .00001f ? MathHelper.Clamp(((float)distance - material.AlphaMistingStart) / span, 0, 1) : 1;
            }
            return color;
        }
        private static void Corners(Vector3D center, Vector3D right, Vector3D up, double x, double y, out Vector3D a, out Vector3D b, out Vector3D c, out Vector3D d)
        { right *= x; up *= y; a = center - right + up; b = center + right + up; c = center + right - up; d = center - right - up; }
        public void Dispose() { foreach (ulong handle in handles) backend.RemoveResource(1, handle); handles.Clear(); lock (generated) generated.Clear(); frame.Clear(); hudFrame.Clear(); }
    }
}
