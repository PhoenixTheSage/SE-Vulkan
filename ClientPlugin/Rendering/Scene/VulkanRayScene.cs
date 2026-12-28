using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using ClientPlugin.Rendering.Content;
using VRage.Utils;
using VRageMath;
using VRageMath.PackedVector;
using VRageRender;
using VRageRender.Messages;

namespace ClientPlugin.Rendering.Scene;

/// <summary>
/// Vulkan producer for Anomaly's RayScene API v1 (Codex audit P3 step 3). It fills the scene half of the v1 frame
/// with the same records Anomaly's DX11 capture builds from Render11:
/// mesh {revision, float[16/vertex] position/normal/uv/bones/weights, int[] indices, part[], voxel};
/// part {start, count, baseVertex, material, paths[4], technique[, scales or null, own paint]};
/// instance {actor id, mesh (-1 unknown), camera-relative row-major world, variant[], camera-relative bounds};
/// variant {part, colour*emissivity[4], textures[4], bones, optics, texture paths[4]};
/// light 16 floats {position, range, colour, falloff, direction, cone, kind, id bits, diffuse, gloss}.
/// Texture handles are renderer texture ids, boxed once so tenants can compare them by reference.
/// Instanced actors (grid cube cells, generic instance buffers, static groups) are one instance over a mesh that
/// bakes every live instance's local matrix, cached until the instance source, range or model changes. Large meshes are
/// baked by workers; the frame carries the last finished mesh meanwhile, so a detail change costs Build nothing. Armor
/// is cube-instanced, so without this the walls of a ship are not ray geometry and lamps cast no shadows.
/// Each cube's texture shift (<see cref="CubeTextureShift"/>) is in the baked UVs, as armor patterns run on across blocks.
/// Damaged armor is baked bent (<see cref="CubeBones"/>). Dithered instances (projections, fades) are left out.
/// Rock comes from <see cref="VulkanVoxels.CollectRayScene"/>, one voxel mesh per visible cell, collected by Build and handed over with the frame.
/// Not yet covered (retained as unknown/absent): skinned actors and billboard/GPU emitters.
/// </summary>
public sealed partial class VulkanScene
{
    /// <summary>The ray scene is complete to this distance from the camera, in meters: what the ray tenants ask for.</summary>
    public const float RayRangeDefault = 256, RayRangeMinimum = 128, RayRangeMaximum = 1024;
    float rayRangeWanted = RayRangeDefault;
    double RayRange = RayRangeDefault;
    public float SetRayRange(float meters)
    {
        if (float.IsNaN(meters) || float.IsInfinity(meters)) meters = RayRangeDefault;
        meters = Math.Max(RayRangeMinimum, Math.Min(RayRangeMaximum, meters)); Volatile.Write(ref rayRangeWanted, meters); return meters;
    }
    // Build bakes meshes itself up to this many vertices a frame, so small new things appear at once; workers do the rest.
    public static long RayInlineVertices = 8192;
    long rayInline;
    // New actors and detail levels a frame resolves after its first scene. A fast flight brings hundreds into range at once:
    // the rest keep what they last showed, or stay out, for a few frames more.
    static readonly long RayNewTime = System.Diagnostics.Stopwatch.Frequency / 2000;
    // Only this work counts, or the last actors of a very large world would never get a turn.
    long rayNewLeft;
    bool RayLate => rayNewLeft <= 0;
    // Meshes no worker has finished that nothing stands in for, in the last capture; frames the first scene has waited for them.
    int rayMissing, rayWaited; bool rayDelivered;
    // Baked instanced meshes above this many vertices stay unknown coverage (64 MiB of 16-float vertices).
    const long RayInstancedVertexLimit = 1L << 20;
    internal static int rayMeshRevision;
    /// <summary>The launched frame's ray scene, built by <see cref="BuildRayScene"/> in that frame's Build.</summary>
    internal object[] RayFrame;
    readonly List<VulkanVoxels.RayCell> rayRock = new();
    // Frames Build keeps preparing the ray scene after a tenant last asked for it.
    int rayDemand;
    /// <summary>
    /// The ray scene of the frame being launched, or null until Build has prepared one. The launch stage runs beside the
    /// next Build, whose hand-off has already replaced the camera, actor frames and lights: reading them here gave
    /// tenants the next frame's camera over this frame's depth, and every ray missed while the camera moved.
    /// </summary>
    internal object[] CaptureRayScene() { Volatile.Write(ref rayDemand, 30); return RayFrame; }
    /// <summary>
    /// Every tenant promised to read a frame's instance rows only inside its callback, so later frames may write into them.
    /// New arrays for thousands of instances a frame were most of what the garbage collector stopped the game for.
    /// </summary>
    public void SetRayRowReuse(bool allowed) => Volatile.Write(ref rayRowReuse, allowed);
    bool rayRowReuse;
    // A frame's callback has returned before the second Build after it starts; two more keep a late reader safe.
    sealed class RayRows { public float[][] Matrices = Array.Empty<float[]>(), Boxes = Array.Empty<float[]>(); public object[][] Rows = Array.Empty<object[]>(); }
    readonly RayRows[] rayRing = new RayRows[4]; int rayRingAt; RayRows rayRows;
    RayRows NextRayRows(int count)
    {
        // Rows some tenant may keep are never written again.
        if (!Volatile.Read(ref rayRowReuse)) { Array.Clear(rayRing, 0, rayRing.Length); return null; }
        var rows = rayRing[rayRingAt = (rayRingAt + 1) % rayRing.Length] ??= new RayRows();
        if (rows.Rows.Length < count) { int size = count + count / 4; Array.Resize(ref rows.Rows, size); Array.Resize(ref rows.Matrices, size); Array.Resize(ref rows.Boxes, size); }
        return rows;
    }
    static object[] rayIndices = Array.Empty<object>();
    static object RayIndex(int index)
    {
        if (index < 0) return RayNoMesh;
        if (index >= rayIndices.Length) Array.Resize(ref rayIndices, Math.Max(index + 1, rayIndices.Length * 2));
        return rayIndices[index] ??= index;
    }
    static readonly object RayNoMesh = -1;
    static object[] RayRow(RayRows rows, int at, object actor, int mesh, float[] matrix, object[] variants, float[] box)
    {
        var row = rows == null ? new object[5] : rows.Rows[at] ??= new object[5];
        row[0] = actor; row[1] = RayIndex(mesh); row[2] = matrix; row[3] = variants; row[4] = box; return row;
    }
    /// <summary>Build stage: the frame's ray scene from its own latched state, while a tenant asks for it.</summary>
    internal object[] BuildRayScene(VulkanVoxels voxels)
    {
        bool wanted = Volatile.Read(ref rayDemand) > 0 && Interlocked.Decrement(ref rayDemand) >= 0;
        double range = Volatile.Read(ref rayRangeWanted);
        // The distant map holds what the ray scene does not, so a new range needs a new map.
        if (range != RayRange) { RayRange = range; farSunFilling = farSunReady = false; }
        voxels.CollectRayScene(FrameView.CameraPosition, RayRange, wanted, rayRock);
        // A tenant may take many seconds over its first scene: a few frames later it gets one with the rock in it.
        if (!wanted) { rayDelivered = false; rayWaited = 0; return null; }
        var frame = CollectRayScene();
        if (!voxels.RaySceneReady || !rayDelivered && rayMissing != 0 && rayWaited++ < 600) return null;
        rayDelivered = true; return frame;
    }
    /// <summary>The distant-sun map as it is after this frame's part of it was collected.</summary>
    internal void AttachFarSun(object[] frame) { if (frame != null) frame[7] = FarSunProduct(); }
    /// <summary>A model's own ray mesh, once baked.</summary>
    sealed class RayModel { public object[] Mesh; public int Bones; public volatile bool Done; }
    readonly ConditionalWeakTable<VulkanModel, RayModel> rayModels = new();
    readonly ConditionalWeakTable<ActorData, RayInstancedCache> rayInstanced = new();
    readonly Dictionary<ulong, object> rayTextures = new();
    // What each captured actor resolved to. Looking every texture up again for a station takes over 10 ms a frame, so an
    // unchanged actor keeps its records (the same objects, which tells tenants nothing changed). When some texture loads or
    // is replaced, and for glass, actors are checked again over the next few frames rather than all at once.
    const uint RayCheckInterval = 16;
    Dictionary<uint, RayActor> rayActors = new(), rayActorsNext = new();
    uint rayCapture;

    sealed class RayActor
    {
        public object Id; public VulkanModel Model, Root; public object[] Mesh, Variants, VariantMesh; public RayInstancedCache Instanced; public bool Posed;
        public uint Materials; public Vector3 Paint; public Color Color; public long Textures; public bool Glass; public int Bones;
        // The detail level rays see, kept apart from the draws' own state: see RayLod.
        public VulkanModel LodRoot; public bool NewViews, HaveCamera; public Vector3D Camera;
        public readonly StockNewActorLodState NewLod = new(); public StockActorLodState OldLod = new();
    }
    /// <summary>
    /// The model the main view draws this actor with. ActorData.RenderModel does not answer that: the managed draws leave
    /// whichever view they emitted last there (a shadow cascade, a probe, a spotlight), and natively owned actors (armor
    /// cells, the pass and GPU scenes) never write it. Native keeps those levels, but its frame is still being prepared
    /// here, so rays advance their own selector with the same distances and rules. It holds one level until a
    /// transition ends and does not depend on what the camera sees, so turning around never changes a mesh.
    /// </summary>
    int RayLod(ActorData actor, RayActor entry, BoundingBoxD bounds, MatrixD world)
    {
        var root = actor.Model; bool newViews = UsesNewActorViews(actor);
        if (!ReferenceEquals(entry.LodRoot, root) || entry.NewViews != newViews)
        { entry.LodRoot = root; entry.NewViews = newViews; entry.NewLod.Reset(); entry.OldLod = new StockActorLodState(); entry.HaveCamera = false; }
        if (root.LodDistances.Length == 0) return 0;
        var camera = FrameView.CameraPosition; var global = actorLodSettings.Global; float coefficient = LodCoefficient(backend);
        if (newViews)
        {
            bool immediate = !entry.HaveCamera || Vector3D.Distance(entry.Camera, camera) > global.MaxDistanceForSmoothCameraMovement;
            entry.NewLod.Update(NewLodDistance(actor, world, coefficient), root.LodDistances, global, FrameView.LastFrameDelta, immediate);
            entry.Camera = camera; entry.HaveCamera = true; var pass = actorLodSettings.GBuffer;
            return Math.Min(root.LodDistances.Length, Math.Max(pass.MinLod, entry.NewLod.Current + pass.LodShiftVisible));
        }
        if (!ActorLodsEnabled || actor.StaticInstances != null) return 0;
        entry.OldLod.Update(OldLodDistance(actor, bounds, coefficient), root.LodDistances, global, actorLodSettings.GBuffer, FrameView.LastFrameDelta);
        return entry.OldLod.Current;
    }
    // The part of the capture that is the same for every actor and touches nothing shared: a world of tens of thousands
    // of actors takes over a millisecond just to look through, so workers share it. The rest follows in the actors' order.
    struct RaySeen { public ActorData Actor; public RayActor Entry; public BoundingBoxD Bounds; public MatrixD World; public int Lod; public bool Boxed; public float[] Matrix, Box; }
    const int RayScanChunk = 1024;
    ActorData[] rayScan = Array.Empty<ActorData>(); RaySeen[] raySeen = Array.Empty<RaySeen>(); int[] raySeenCounts = Array.Empty<int>();
    int ScanRayActors(Vector3D center)
    {
        int count = buildActors.Count, chunks = (count + RayScanChunk - 1) / RayScanChunk;
        if (rayScan.Length < count) { rayScan = new ActorData[count + count / 4]; raySeen = new RaySeen[rayScan.Length]; }
        if (raySeenCounts.Length < chunks) raySeenCounts = new int[chunks + chunks / 4 + 1];
        buildActors.Values.CopyTo(rayScan, 0); var rows = rayRows;
        if (chunks <= 1) { if (chunks == 1) Scan(0); } else RenderJobs.For(chunks, Scan);
        return chunks;
        void Scan(int chunk)
        {
            int first = chunk * RayScanChunk, end = Math.Min(count, first + RayScanChunk), to = first;
            for (int i = first; i < end; i++)
            {
                var actor = rayScan[i];
                // Light and other model-less actors are not render geometry (DX11 enumerates renderable components only).
                if (actor.Actor == null || actor.Model == null) continue;
                var frame = BuildFrameOf(actor); if (frame.Destroyed || !frame.Visible) continue;
                // The actor's world AABB, as DX11 InRange uses; before its first update fall back to the (baked) model bounds.
                // The scene's own box (the game's WorldAabb is refreshed by its updater a frame later, outside the actor frames).
                var bounds = frame.Bounds; bool boxed = bounds.Valid && bounds.Size.LengthSquared() > 0;
                if (boxed && bounds.DistanceSquared(center) > RayRange * RayRange) continue;
                if (!rayActors.TryGetValue(actor.Id, out var entry)) entry = new RayActor();
                var world = frame.World; int lod = RayLod(actor, entry, boxed ? bounds : ((BoundingBoxD)actor.Model.Bounds).TransformFast(world), world);
                world.Translation -= center;
                int at = to++; raySeen[at] = new RaySeen { Actor = actor, Entry = entry, Bounds = bounds, World = frame.World, Lod = lod, Boxed = boxed, Matrix = RayMatrix((Matrix)world, rows?.Matrices, at), Box = boxed ? RayBounds(bounds, center, rows?.Boxes, at) : null };
            }
            raySeenCounts[chunk] = to - first;
        }
    }
    /// <summary>The actor's records for this mesh; null when this frame has no time left to make them.</summary>
    object[] RayRecords(ActorData actor, object[] mesh, RayActor entry, bool posed)
    {
        long generation = TextureCache.Generation;
        bool same = ReferenceEquals(entry.VariantMesh, mesh) && entry.Materials == actor.MaterialRevision && entry.Paint == actor.Hsv && entry.Color == actor.Color;
        if (same && (!entry.Glass && entry.Textures == generation || (rayCapture + actor.Id) % RayCheckInterval != 0 || RayLate)) return entry.Variants;
        if (!same && !posed && RayLate) return null;
        long started = System.Diagnostics.Stopwatch.GetTimestamp(); entry.Textures = generation;
        if (same && RecordsHold(entry.Variants)) { rayNewLeft -= System.Diagnostics.Stopwatch.GetTimestamp() - started; return entry.Variants; }
        var variants = SharedRecords(actor, mesh); rayNewLeft -= System.Diagnostics.Stopwatch.GetTimestamp() - started;
        entry.VariantMesh = mesh; entry.Materials = actor.MaterialRevision; entry.Paint = actor.Hsv; entry.Color = actor.Color; entry.Glass = Array.Exists(variants, v => ((object[])v)[4] != null);
        return entry.Variants = variants;
    }
    // Most blocks of a grid share model, detail level and paint and have no materials of their own: they share records too.
    sealed class RayShared { public readonly (Vector3 Hsv, Color Color, object[] Records)[] Paints = new (Vector3, Color, object[])[8]; public int Next; }
    readonly System.Runtime.CompilerServices.ConditionalWeakTable<object[], RayShared> rayShared = new();
    object[] SharedRecords(ActorData actor, object[] mesh)
    {
        if (actor.Materials.Count != 0) return RayVariants(actor, mesh);
        var shared = rayShared.GetOrCreateValue(mesh); int at = -1;
        for (int i = 0; i < shared.Paints.Length; i++)
        {
            ref var known = ref shared.Paints[i]; if (known.Records == null || known.Hsv != actor.Hsv || known.Color != actor.Color) continue;
            if (RecordsHold(known.Records)) return known.Records; at = i; break;
        }
        if (at < 0) at = shared.Next = (shared.Next + 1) % shared.Paints.Length;
        var made = RayVariants(actor, mesh); shared.Paints[at] = (actor.Hsv, actor.Color, made); return made;
    }
    // Part, multiplier, paint and paths follow from the mesh, the actor's materials and its colours; textures and glass
    // optics can change on their own. Compared in place: with hundreds of actors checked a frame, new records add up.
    bool RecordsHold(object[] records)
    {
        foreach (object[] x in records)
        {
            var known = (object[])x[2]; var paths = (string[])x[5];
            if (!Equals(known[0], RayTexture(TextureCache.GetTexture(paths[0]))) || !Equals(known[1], RayTexture(TextureCache.GetWorldNormal(paths[1]))) ||
                !Equals(known[2], RayTexture(TextureCache.GetWorldExtensions(paths[2]))) || !Equals(known[3], RayTexture(TextureCache.GetWorldAlpha(paths[3])))) return false;
            var o = RayOptics((object[])x[0]); var q = (object[])x[4]; if (o == null != (q == null)) return false;
            if (o != null && ((uint)o[4] != (uint)q[4] || !Equals(o[2], q[2]) || (bool)o[5] != (bool)q[5])) return false;
        }
        return true;
    }

    /// <summary>An instanced actor's bakes: the one in the frame, the last other one (a detail level often returns), and the one being made.</summary>
    sealed class RayInstancedCache { public RayInstancedBake Shown, Other, Pending; }
    sealed class RayInstancedBake
    {
        public object Source; public uint Revision; public int Start, Count; public VulkanModel Model;
        public object[] Mesh; public BoundingBox Bounds; public volatile bool Done;
        public bool SameSource(object source, uint revision, int start, int count) => ReferenceEquals(Source, source) && Revision == revision && Start == start && Count == count;
    }
    /// <summary>Two workers take the bakes in order, so a wave of new detail levels neither stalls Build nor fills the thread pool.</summary>
    static class RayBakes
    {
        static readonly ConcurrentQueue<Action> Work = new(); static int running;
        /// <summary>One is enough to follow a moving camera, and leaves less garbage at once; two for a first scene.</summary>
        public static volatile int Workers = 2;
        public static void Add(Action bake) { Work.Enqueue(bake); Start(); }
        static void Start() { if (Interlocked.Increment(ref running) <= Workers) Task.Run(Drain); else Interlocked.Decrement(ref running); }
        static void Drain()
        {
            while (Work.TryDequeue(out var bake)) try { bake(); } catch (Exception e) { MyLog.Default.WriteLine("SE-Vulkan ray mesh: " + e); }
            Interlocked.Decrement(ref running); if (!Work.IsEmpty) Start();
        }
    }

    /// <summary>
    /// A damaged cube's nine corner offsets in the cell's space, or null for an intact one: stock construct_deformed_cube_instance_matrix.
    /// The shader moves the vertex after rotating it and leaves the normal alone.
    /// </summary>
    static Vector3[] CubeBones(VRage.MyCubeInstanceData cube)
    {
        if (cube.GetPackedBone(3).W == 0) return null;
        var bones = new Vector3[9]; float range = cube.BoneRange * 2;
        for (int i = 0; i < 9; i++) { var b = cube.GetPackedBone(i); bones[i] = (new Vector3(b.X, b.Y, b.Z) / 255f + .5f / 255 - .5f) * range; }
        return bones;
    }
    static Vector3 CubeBend(Vector3[] bones, Vector4I index, Vector4 weight)
    {
        var offset = Vector3.Zero; for (int k = 0; k < 4; k++) if (weight[k] > 0 && (uint)index[k] < 9) offset += bones[index[k]] * weight[k];
        return offset;
    }

    object RayTexture(ulong id)
    {
        if (id == 0) return null;
        if (!rayTextures.TryGetValue(id, out var boxed)) rayTextures[id] = boxed = id;
        return boxed;
    }

    /// <summary>The model's own mesh, or null while a worker makes it.</summary>
    RayModel RayMesh(VulkanModel model)
    {
        if (rayModels.TryGetValue(model, out var known)) return known.Done ? known : null;
        rayModels.Add(model, known = new RayModel()); int count = model.Vertices.Length / 8;
        if (count <= rayInline && !RayLate) { rayInline -= count; long started = System.Diagnostics.Stopwatch.GetTimestamp(); BakeModel(model, known); rayNewLeft -= System.Diagnostics.Stopwatch.GetTimestamp() - started; return known; }
        RayBakes.Add(() => BakeModel(model, known)); return null;
    }
    static void BakeModel(VulkanModel model, RayModel target)
    {
        try { target.Mesh = BakeModel(model); target.Bones = HasBones(model) ? BoneCount(model) : 0; } finally { target.Done = true; }
    }
    static object[] BakeModel(VulkanModel model)
    {
        int vertexCount = model.Vertices.Length / 8;
        var vertices = new float[vertexCount * 16];
        for (int i = 0; i < vertexCount; i++)
        {
            Array.Copy(model.Vertices, i * 8, vertices, i * 16, 8);
            if (model.BlendIndices != null && model.BlendWeights != null && i < model.BlendIndices.Length && i < model.BlendWeights.Length)
            {
                var b = model.BlendIndices[i]; var w = model.BlendWeights[i]; int j = i * 16;
                vertices[j + 8] = Math.Max(0, b.X); vertices[j + 9] = Math.Max(0, b.Y); vertices[j + 10] = Math.Max(0, b.Z); vertices[j + 11] = Math.Max(0, b.W);
                vertices[j + 12] = w.X; vertices[j + 13] = w.Y; vertices[j + 14] = w.Z; vertices[j + 15] = w.W;
            }
        }
        int total = 0; foreach (var part in model.Parts) total += part.Indices.Length;
        var indices = new int[total]; var parts = new object[model.Parts.Count][]; int start = 0;
        for (int p = 0; p < model.Parts.Count; p++)
        {
            var part = model.Parts[p];
            for (int i = 0; i < part.Indices.Length; i++) indices[start + i] = (int)part.Indices[i];
            parts[p] = new object[] { start, part.Indices.Length, 0, part.MaterialName ?? "",
                new[] { part.ColorTexture, part.NormalTexture, part.ExtensionTexture, part.AlphaTexture }, part.Technique.ToString() };
            start += part.Indices.Length;
        }
        return new object[] { Interlocked.Increment(ref rayMeshRevision), vertices, indices, parts, false };
    }

    /// <summary>
    /// One mesh for an instanced actor: the model repeated under each live instance's local matrix, in the actor's
    /// space. A model part becomes one contiguous part per paint (part[7]) among the instances.
    /// Returns null (unknown coverage) when the actor has no instance source or the bake is over the vertex limit. Until a
    /// worker has finished a new bake, the last one stays; waiting says there is none yet.
    /// </summary>
    object[] RayInstancedMesh(ActorData actor, VulkanModel model, RayActor entry, out BoundingBox localBounds, out bool waiting)
    {
        waiting = false;
        localBounds = BoundingBox.CreateInvalid();
        object source; uint revision = 0; int start = 0, count; InstanceBuffer buffer = null;
        if (actor.StaticInstances != null) { source = actor.StaticInstances; count = actor.StaticInstances.Length; }
        else if (actor.InstanceBuffer != uint.MaxValue && instances.TryGetValue(actor.InstanceBuffer, out buffer) && (buffer.Cubes != null || buffer.Generic != null))
        {
            source = buffer; revision = buffer.Revision;
            int available = buffer.Cubes?.Length ?? buffer.Generic.Length;
            start = Math.Max(0, actor.InstanceStart);
            count = (int)Math.Max(0, Math.Min((long)available - start, Math.Max(0, actor.InstanceCount)));
        }
        else return null;
        // The entry spares the table's lock; the table keeps the bakes for an actor that leaves and returns.
        var cache = entry.Instanced ??= rayInstanced.GetOrCreateValue(actor);
        if (cache.Shown == null || !ReferenceEquals(cache.Shown.Model, model) || !cache.Shown.SameSource(source, revision, start, count)) RayRebake(cache, actor, model, buffer, source, revision, start, count);
        if (cache.Shown == null) { waiting = true; return null; }
        localBounds = cache.Shown.Bounds; return cache.Shown.Mesh;
    }
    // Apart from the method above, which runs for every instanced actor every frame and must not allocate this one's closures.
    void RayRebake(RayInstancedCache cache, ActorData actor, VulkanModel model, InstanceBuffer buffer, object source, uint revision, int start, int count)
    {
        bool Fits(RayInstancedBake bake) => bake != null && ReferenceEquals(bake.Model, model) && bake.SameSource(source, revision, start, count);
        {
            if (cache.Pending is { Done: true } done) { cache.Other = cache.Shown; cache.Shown = done; cache.Pending = null; }
            if (!Fits(cache.Shown) && Fits(cache.Other)) (cache.Shown, cache.Other) = (cache.Other, cache.Shown);
            long size = (long)(model.Vertices.Length / 8) * count;
            // A bake under way finishes first even if it is out of date again: it is newer than the one shown.
            if (!Fits(cache.Shown) && (cache.Pending == null || size == 0))
            {
                var bake = new RayInstancedBake { Source = source, Revision = revision, Start = start, Count = count, Model = model };
                // Build's own snapshot: these arrays are replaced, never written.
                var statics = actor.StaticInstances; var cubes = buffer?.Cubes; var generic = buffer?.Generic;
                if (size <= rayInline && (size == 0 || !RayLate)) { rayInline -= size; long started = System.Diagnostics.Stopwatch.GetTimestamp(); BakeInstances(bake, statics, cubes, generic); rayNewLeft -= System.Diagnostics.Stopwatch.GetTimestamp() - started; cache.Other = cache.Shown; cache.Shown = bake; cache.Pending = null; }
                else { cache.Pending = bake; RayBakes.Add(() => BakeInstances(bake, statics, cubes, generic)); }
            }
            if (cache.Other != null && !cache.Other.SameSource(source, revision, start, count)) cache.Other = null;
        }
    }
    static void BakeInstances(RayInstancedBake bake, Matrix[] statics, VRage.MyCubeInstanceData[] cubes, VRage.MyInstanceData[] generics)
    {
        try { bake.Mesh = BakeInstances(bake.Model, bake.Start, bake.Count, statics, cubes, generics, out bake.Bounds); } finally { bake.Done = true; }
    }
    static object[] BakeInstances(VulkanModel model, int start, int count, Matrix[] statics, VRage.MyCubeInstanceData[] cubes, VRage.MyInstanceData[] generics, out BoundingBox bounds)
    {
        var localBounds = BoundingBox.CreateInvalid();
        var live = new List<(ulong Paint, Vector3 Hsv, Matrix Local, Vector2 Shift, Vector3[] Bones)>(count);
        bool boned = HasBones(model);
        for (int i = 0; i < count; i++)
        {
            if (statics != null) { live.Add((0, Vector3.Zero, statics[i], Vector2.Zero, null)); continue; }
            if (cubes != null)
            {
                var cube = cubes[start + i];
                // Nonzero W dithers the cube (projections, build/fade states): not a certified blocker.
                if (cube.ColorMaskHSV.W != 0) continue;
                AddLive(new Vector3(cube.ColorMaskHSV), cube.LocalMatrix, boned ? CubeTextureShift(cube) : Vector2.Zero, boned ? CubeBones(cube) : null);
            }
            else
            {
                var generic = generics[start + i];
                var mask = generic.ColorMaskHSV.ToVector4(); if (mask.W != 0) continue;
                AddLive(new Vector3(mask), generic.LocalMatrix, Vector2.Zero, null);
            }
        }
        void AddLive(Vector3 hsv, Matrix local, Vector2 shift, Vector3[] bones) => live.Add((new HalfVector4(new Vector4(hsv, 0)).PackedValue, hsv, local, shift, bones));
        var paints = live.GroupBy(i => i.Paint).ToArray();
        var matrices = new List<Matrix>(live.Count); var shifts = new List<Vector2>(live.Count); var bends = new List<Vector3[]>(live.Count);
        foreach (var paint in paints) foreach (var i in paint) { matrices.Add(i.Local); shifts.Add(i.Shift); bends.Add(i.Bones); }
        int vertexCount = model.Vertices.Length / 8;
        long baked = (long)vertexCount * matrices.Count;
        object[] mesh = null;
        if (baked <= RayInstancedVertexLimit)
        {
            var vertices = new float[checked((int)(baked * 16))];
            for (int m = 0; m < matrices.Count; m++)
            {
                var matrix = matrices[m]; var shift = shifts[m]; var bones = bends[m];
                for (int v = 0; v < vertexCount; v++)
                {
                    int s = v * 8, d = (m * vertexCount + v) * 16;
                    var position = Vector3.Transform(new Vector3(model.Vertices[s], model.Vertices[s + 1], model.Vertices[s + 2]), matrix);
                    if (bones != null && v < model.BlendIndices.Length && v < model.BlendWeights.Length) position += CubeBend(bones, model.BlendIndices[v], model.BlendWeights[v]);
                    var normal = Vector3.TransformNormal(new Vector3(model.Vertices[s + 3], model.Vertices[s + 4], model.Vertices[s + 5]), matrix);
                    float length = normal.Length(); if (length > 1e-8f) normal /= length;
                    vertices[d] = position.X; vertices[d + 1] = position.Y; vertices[d + 2] = position.Z;
                    vertices[d + 3] = normal.X; vertices[d + 4] = normal.Y; vertices[d + 5] = normal.Z;
                    vertices[d + 6] = model.Vertices[s + 6] + shift.X; vertices[d + 7] = model.Vertices[s + 7] + shift.Y;
                    localBounds.Include(ref position);
                }
            }
            long total = 0; foreach (var part in model.Parts) total += (long)part.Indices.Length * matrices.Count;
            var indices = new int[checked((int)total)]; var parts = new object[model.Parts.Count * paints.Length][]; int at = 0;
            for (int p = 0; p < parts.Length; p++)
            {
                var part = model.Parts[p / paints.Length]; var paint = paints[p % paints.Length]; int first = at;
                int m = 0; for (int g = 0; g < p % paints.Length; g++) m += paints[g].Count();
                for (int end = m + paint.Count(); m < end; m++)
                {
                    int offset = m * vertexCount;
                    for (int i = 0; i < part.Indices.Length; i++) indices[at++] = (int)part.Indices[i] + offset;
                }
                parts[p] = new object[] { first, at - first, 0, part.MaterialName ?? "",
                    new[] { part.ColorTexture, part.NormalTexture, part.ExtensionTexture, part.AlphaTexture }, part.Technique.ToString(), null, paint.First().Hsv };
            }
            mesh = new object[] { Interlocked.Increment(ref rayMeshRevision), vertices, indices, parts, false };
        }
        bounds = localBounds;
        return mesh;
    }

    object[] RayVariants(ActorData actor, object[] mesh)
    {
        var parts = (object[][])mesh[3]; var variants = new object[parts.Length];
        for (int p = 0; p < parts.Length; p++)
        {
            var part = parts[p]; var paths = (string[])((string[])part[4]).Clone();
            actor.Materials.TryGetValue((string)part[3], out var material);
            if (material?.Textures != null)
            {
                var change = material.Textures;
                if (change.ColorMetalFileName != null) paths[0] = change.ColorMetalFileName;
                if (change.NormalGlossFileName != null) paths[1] = change.NormalGlossFileName;
                if (change.ExtensionsFileName != null) paths[2] = change.ExtensionsFileName;
                if (change.AlphamaskFileName != null) paths[3] = change.AlphamaskFileName;
            }
            var tint = (material?.Color ?? actor.Color).ToVector3(); var hsv = actor.Hsv + (part.Length > 7 ? (Vector3)part[7] : Vector3.Zero);
            var multiplier = new[] { tint.X, tint.Y, tint.Z, material?.Emissivity ?? 1f };
            var textures = new object[] { RayTexture(TextureCache.GetTexture(paths[0])), RayTexture(TextureCache.GetWorldNormal(paths[1])),
                RayTexture(TextureCache.GetWorldExtensions(paths[2])), RayTexture(TextureCache.GetWorldAlpha(paths[3])) };
            // The main view leaves the part out (the local character's head in first person); it still casts its shadow, as on DX11.
            bool hidden = material != null && ((material.Flags.Add & RenderFlags.SkipInMainView) != 0 || (material.Flags.Remove & RenderFlags.Visible) != 0);
            variants[p] = new object[] { part, multiplier, textures, Array.Empty<float>(), RayOptics(part), paths, hidden, new[] { hsv.X, hsv.Y, hsv.Z } };
        }
        return variants;
    }

    /// <summary>
    /// The variants with this frame's pose: one palette for the whole skeleton, shared by every part, so it also fits the
    /// character's other detail levels. New arrays each frame, because a tenant may still build from the last ones.
    /// </summary>
    static object[] RayPosed(object[] variants, Matrix[] pose, int bones)
    {
        var palette = new float[Math.Max(bones, pose.Length) * 16];
        for (int b = 0; b * 16 < palette.Length; b++) Array.Copy(RayMatrix(b < pose.Length ? pose[b] : Matrix.Identity), 0, palette, b * 16, 16);
        var posed = new object[variants.Length];
        for (int p = 0; p < posed.Length; p++) { var row = (object[])((object[])variants[p]).Clone(); row[3] = palette; posed[p] = row; }
        return posed;
    }
    static bool HasBones(VulkanModel model) => model.BlendIndices != null && model.BlendWeights != null && model.BlendWeights.Length != 0;
    /// <summary>Palette entries the model's weighted vertices refer to.</summary>
    static int BoneCount(VulkanModel model)
    {
        int most = -1;
        for (int i = 0; i < model.BlendIndices.Length && i < model.BlendWeights.Length; i++)
            for (int k = 0; k < 4; k++) if (model.BlendWeights[i][k] > 0) most = Math.Max(most, model.BlendIndices[i][k]);
        return most + 1;
    }

    // DX11 RayMaterialOptics: thin-glass transmission for file-textured GLASS materials.
    object[] RayOptics(object[] part)
    {
        if (!string.Equals((string)part[5], "GLASS", StringComparison.OrdinalIgnoreCase) ||
            !MyTransparentMaterials.TryGetMaterial(MyStringId.GetOrCompute((string)part[3]), out var material) || material == null ||
            ReferenceEquals(material, MyTransparentMaterials.ErrorMaterial) || material.TextureType != MyTransparentMaterialTextureType.FileTexture || string.IsNullOrEmpty(material.Texture)) return null;
        var texture = RayTexture(TextureCache.GetTexture(material.Texture));
        if (texture == null) return null;
        var c = material.Color; float a = Math.Max(0, Math.Min(1, c.W)); float inverse = a > 1e-6f ? 1 / a : 0;
        uint revision = unchecked((uint)c.GetHashCode() ^ (uint)material.UVOffset.GetHashCode() ^ (uint)material.UVSize.GetHashCode());
        return new object[] { 1, new[] { c.X * inverse, c.Y * inverse, c.Z * inverse, a }, texture,
            new[] { material.UVOffset.X, material.UVOffset.Y, material.UVSize.X, material.UVSize.Y }, revision, material.TriangleFaceCulling, "thin-glass" };
    }

    static float[] RayMatrix(Matrix m, float[][] pool, int at)
    {
        if (pool == null) return RayMatrix(m); var a = pool[at] ??= new float[16];
        a[0] = m.M11; a[1] = m.M12; a[2] = m.M13; a[3] = m.M14; a[4] = m.M21; a[5] = m.M22; a[6] = m.M23; a[7] = m.M24;
        a[8] = m.M31; a[9] = m.M32; a[10] = m.M33; a[11] = m.M34; a[12] = m.M41; a[13] = m.M42; a[14] = m.M43; a[15] = m.M44; return a;
    }
    static float[] RayBounds(BoundingBoxD b, Vector3D center, float[][] pool, int at)
    {
        if (pool == null) return RayBounds(b, center); var a = pool[at] ??= new float[6];
        a[0] = (float)(b.Min.X - center.X); a[1] = (float)(b.Min.Y - center.Y); a[2] = (float)(b.Min.Z - center.Z);
        a[3] = (float)(b.Max.X - center.X); a[4] = (float)(b.Max.Y - center.Y); a[5] = (float)(b.Max.Z - center.Z); return a;
    }
    static float[] RayMatrix(Matrix m) => new[] { m.M11, m.M12, m.M13, m.M14, m.M21, m.M22, m.M23, m.M24, m.M31, m.M32, m.M33, m.M34, m.M41, m.M42, m.M43, m.M44 };

    static float[] RayBounds(BoundingBoxD b, Vector3D center) => new[] { (float)(b.Min.X - center.X), (float)(b.Min.Y - center.Y), (float)(b.Min.Z - center.Z),
        (float)(b.Max.X - center.X), (float)(b.Max.Y - center.Y), (float)(b.Max.Z - center.Z) };

    static void RayLight(List<float> list, Vector3D position, Vector3 color, float range, Vector3D direction, float cone, int kind, uint id, float falloff, float diffuse, float gloss)
        => list.AddRange(new[] { (float)position.X, (float)position.Y, (float)position.Z, range, color.X, color.Y, color.Z, falloff,
            (float)direction.X, (float)direction.Y, (float)direction.Z, cone, kind, BitConverter.ToSingle(BitConverter.GetBytes(id), 0), diffuse, gloss });

    /// <summary>
    /// Scene half of a RayScene v1 frame around the camera: {meshes, instances, lights, cookies, physicalOrigins,
    /// center double[3], bloomEmissiveness, far sun or null}. Anomaly adds the frame metadata and renderer image ids.
    /// </summary>
    readonly List<object[]> rayMeshList = new(), rayInstanceList = new(); readonly Dictionary<object[], int> rayMeshIndices = new();
    object[] CollectRayScene()
    {
        var center = FrameView.CameraPosition;
        var meshes = rayMeshList; var meshIndices = rayMeshIndices; var instances = rayInstanceList; meshes.Clear(); meshIndices.Clear(); instances.Clear();
        int actorCount = buildActors.Count; var rows = rayRows = NextRayRows(actorCount + rayRock.Count);
        rayCapture++; rayActorsNext.Clear(); rayInline = RayInlineVertices; rayMissing = 0;
        RayBakes.Workers = rayDelivered ? 1 : 2;
        int chunks = ScanRayActors(center); rayNewLeft = rayDelivered ? RayNewTime : long.MaxValue;
        for (int chunk = 0; chunk < chunks; chunk++) for (int n = chunk * RayScanChunk, last = n + raySeenCounts[chunk]; n < last; n++)
        {
            ref var seen = ref raySeen[n]; var actor = seen.Actor; var known = seen.Entry; var bounds = seen.Bounds; bool frameBounds = seen.Boxed;
            // Instance buffers (cube cells, generic) and static groups bake into one mesh per actor.
            bool instanced = actor.StaticInstances != null || actor.InstanceBuffer != uint.MaxValue;
            rayActorsNext[actor.Id] = known;
            var model = models.GetLod(actor.Model, seen.Lod);
            bool usable = model.Vertices != null && model.Parts.Count != 0;
            object[] mesh = null; var instancedBounds = BoundingBox.CreateInvalid();
            // A character without its first pose stays an unknown occupant: its bind pose would stand where nothing is drawn.
            bool posed = !instanced && usable && actor.SkinMatrices != null && HasBones(model), waiting = false;
            if (instanced) { if (usable) mesh = RayInstancedMesh(actor, model, known, out instancedBounds, out waiting); known.Model = null; }
            else if (usable && (posed || actor.Skeleton == null || !HasBones(model)))
            {
                if (ReferenceEquals(known.Model, model) && known.Mesh != null) mesh = known.Mesh;
                else if (RayMesh(model) is { } baked) { mesh = baked.Mesh; known.Model = model; known.Root = actor.Model; known.Mesh = mesh; known.Bones = baked.Bones; known.Posed = posed; }
                // The detail level before this one, as long as it is the same thing in the same state.
                else if (known.Mesh != null && ReferenceEquals(known.Root, actor.Model) && known.Posed == posed) mesh = known.Mesh;
                else waiting = true;
            }
            if (waiting) { rayMissing++; continue; }
            if (!frameBounds)
                bounds = ((BoundingBoxD)(instanced && instancedBounds.Min.X <= instancedBounds.Max.X ? instancedBounds : model.Bounds)).TransformFast(seen.World);
            if (!bounds.Valid || bounds.DistanceSquared(center) > RayRange * RayRange) continue;
            // Every instance dithered (a projection) or none live: no geometry, and not an unknown occupant.
            if (instanced && mesh != null && ((int[])mesh[2]).Length == 0) continue;
            // Unposed characters, unresolved geometry and over-limit instanced bakes stay unknown occupants, as on DX11.
            int meshIndex = -1; var variants = Array.Empty<object>();
            if (mesh != null && ((object[][])mesh[3]).Length != 0 && ((int[])mesh[2]).Length != 0)
            {
                variants = RayRecords(actor, mesh, known, posed);
                // Out of time: the last mesh with its own records.
                if (variants == null) { if (known.VariantMesh == null) { rayMissing++; continue; } mesh = known.VariantMesh; variants = known.Variants; }
                if (posed) variants = RayPosed(variants, actor.SkinMatrices, known.Bones);
                if (!meshIndices.TryGetValue(mesh, out meshIndex)) { meshIndex = meshes.Count; meshIndices[mesh] = meshIndex; meshes.Add(mesh); }
            }
            instances.Add(RayRow(rows, n, known.Id ??= actor.Id, meshIndex, seen.Matrix, variants, seen.Box ?? RayBounds(bounds, center, rows?.Boxes, n)));
        }
        // Neither array may keep an actor that left the world.
        Array.Clear(rayScan, 0, buildActors.Count);
        for (int chunk = 0; chunk < chunks; chunk++) Array.Clear(raySeen, chunk * RayScanChunk, raySeenCounts[chunk]);
        // Actors out of range drop their records with their meshes.
        (rayActors, rayActorsNext) = (rayActorsNext, rayActors); rayActorsNext.Clear();
        for (int r = 0; r < rayRock.Count; r++)
        {
            var rock = rayRock[r]; int at = actorCount + r; var world = rock.World; world.Translation -= center;
            instances.Add(RayRow(rows, at, rock.Actor, meshes.Count, RayMatrix((Matrix)world, rows?.Matrices, at), rock.Variants, RayBounds(rock.Bounds, center, rows?.Boxes, at))); meshes.Add(rock.Mesh);
        }
        var lightValues = new List<float>(); var origins = new List<float>(); var cookies = new List<object[]>();
        var lightFrame = buildLights;
        for (int i = 0; i < lightFrame.Count; i++)
        {
            var light = lightFrame.All[i];
            if (!light.HasOwner || light.Destroyed) continue;
            var data = light.Effective; var m = light.World;
            if (Vector3D.DistanceSquared(m.Translation, center) > Math.Pow(RayRange + Math.Max(data.PointLight.Range, data.SpotLight.Light.Range), 2)) continue;
            var up = new[] { (float)m.Up.X, (float)m.Up.Y, (float)m.Up.Z }; var physical = m.Translation - center;
            if (data.PointLightOn && data.PointIntensity > .001f)
            {
                origins.Add((float)physical.X); origins.Add((float)physical.Y); origins.Add((float)physical.Z);
                RayLight(lightValues, m.Translation + m.Forward * data.PointOffset - center, data.PointLight.Color, data.PointLight.Range, m.Forward, -1, 0, light.OwnerId,
                    data.PointLight.Falloff, data.PointLight.DiffuseFactor, data.PointLight.GlossFactor);
                cookies.Add(new object[] { null, up });
            }
            if (data.SpotLightOn && data.SpotIntensity > .001f)
            {
                origins.Add((float)physical.X); origins.Add((float)physical.Y); origins.Add((float)physical.Z);
                RayLight(lightValues, physical, data.SpotLight.Light.Color, data.SpotLight.Light.Range, m.Forward, data.SpotLight.ApertureCos, 1, light.OwnerId,
                    data.SpotLight.Light.Falloff, data.SpotLight.Light.DiffuseFactor, data.SpotLight.Light.GlossFactor);
                cookies.Add(new object[] { string.IsNullOrEmpty(data.ReflectorTexture) ? null : RayTexture(TextureCache.GetTexture(data.ReflectorTexture, true)), up });
            }
        }
        return new object[] { meshes.ToArray(), instances.ToArray(), lightValues.ToArray(), cookies.ToArray(), origins.ToArray(),
            new[] { center.X, center.Y, center.Z }, bloomEmissiveness, null };
    }
}
