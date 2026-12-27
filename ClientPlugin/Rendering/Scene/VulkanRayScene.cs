using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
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
/// bakes every live instance's local matrix, cached until the instance source, range or model changes. Armor
/// is cube-instanced, so without this the walls of a ship are not ray geometry and lamps cast no shadows.
/// Each cube's texture shift (<see cref="CubeTextureShift"/>) is in the baked UVs, as armor patterns run on across blocks.
/// Damaged armor is baked bent (<see cref="CubeBones"/>). Dithered instances (projections, fades) are left out.
/// Rock comes from <see cref="VulkanVoxels.CollectRayScene"/>, one voxel mesh per visible cell, collected by Build and handed over with the frame.
/// Not yet covered (retained as unknown/absent): skinned actors and billboard/GPU emitters.
/// </summary>
public sealed partial class VulkanScene
{
    const double RayRange = 256;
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
    /// <summary>Build stage: the frame's ray scene from its own latched state, while a tenant asks for it.</summary>
    internal object[] BuildRayScene(VulkanVoxels voxels)
    {
        bool wanted = Volatile.Read(ref rayDemand) > 0 && Interlocked.Decrement(ref rayDemand) >= 0;
        voxels.CollectRayScene(FrameView.CameraPosition, RayRange, wanted, rayRock);
        // A tenant may take many seconds over its first scene: a few frames later it gets one with the rock in it.
        if (!wanted || !voxels.RaySceneReady) return null;
        var frame = CollectRayScene(); frame[7] = FarSunProduct(); return frame;
    }
    readonly ConditionalWeakTable<VulkanModel, object[]> rayMeshes = new();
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
        public VulkanModel Model; public object[] Mesh, Variants, VariantMesh; public RayInstancedCache Instanced;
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
    VulkanModel RayLod(ActorData actor, RayActor entry, BoundingBoxD bounds, MatrixD world)
    {
        var root = actor.Model; bool newViews = UsesNewActorViews(actor);
        if (!ReferenceEquals(entry.LodRoot, root) || entry.NewViews != newViews)
        { entry.LodRoot = root; entry.NewViews = newViews; entry.NewLod.Reset(); entry.OldLod = new StockActorLodState(); entry.HaveCamera = false; }
        if (root.LodDistances.Length == 0) return root;
        var camera = FrameView.CameraPosition; var global = actorLodSettings.Global; float coefficient = LodCoefficient(backend);
        if (newViews)
        {
            bool immediate = !entry.HaveCamera || Vector3D.Distance(entry.Camera, camera) > global.MaxDistanceForSmoothCameraMovement;
            entry.NewLod.Update(NewLodDistance(actor, world, coefficient), root.LodDistances, global, FrameView.LastFrameDelta, immediate);
            entry.Camera = camera; entry.HaveCamera = true; var pass = actorLodSettings.GBuffer;
            return models.GetLod(root, Math.Min(root.LodDistances.Length, Math.Max(pass.MinLod, entry.NewLod.Current + pass.LodShiftVisible)));
        }
        if (!ActorLodsEnabled || actor.StaticInstances != null) return root;
        entry.OldLod.Update(OldLodDistance(actor, bounds, coefficient), root.LodDistances, global, actorLodSettings.GBuffer, FrameView.LastFrameDelta);
        return models.GetLod(root, entry.OldLod.Current);
    }
    object[] RayRecords(ActorData actor, object[] mesh, RayActor entry)
    {
        entry.Mesh = mesh; long generation = TextureCache.Generation;
        bool same = ReferenceEquals(entry.VariantMesh, mesh) && entry.Materials == actor.MaterialRevision && entry.Paint == actor.Hsv && entry.Color == actor.Color;
        if (same && (!entry.Glass && entry.Textures == generation || (rayCapture + actor.Id) % RayCheckInterval != 0)) return entry.Variants;
        var variants = RayVariants(actor, mesh); entry.Textures = generation;
        if (same && SameRecords(variants, entry.Variants)) return entry.Variants;
        entry.VariantMesh = mesh; entry.Materials = actor.MaterialRevision; entry.Paint = actor.Hsv; entry.Color = actor.Color; entry.Glass = Array.Exists(variants, v => ((object[])v)[4] != null);
        return entry.Variants = variants;
    }
    // Part, multiplier, paint and paths follow from the mesh, the actor's materials and its colours; textures and glass optics can change on their own.
    static bool SameRecords(object[] a, object[] b)
    {
        for (int p = 0; p < a.Length; p++)
        {
            var x = (object[])a[p]; var y = (object[])b[p]; var s = (object[])x[2]; var t = (object[])y[2];
            for (int i = 0; i < 4; i++) if (!Equals(s[i], t[i])) return false;
            var o = (object[])x[4]; var q = (object[])y[4]; if (o == null != (q == null)) return false;
            if (o != null && ((uint)o[4] != (uint)q[4] || !Equals(o[2], q[2]) || (bool)o[5] != (bool)q[5])) return false;
        }
        return true;
    }

    sealed class RayInstancedCache
    {
        public object Source; public uint Revision; public int Start, Count; public VulkanModel Model;
        public object[] Mesh; public BoundingBox Bounds;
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

    object[] RayMesh(VulkanModel model)
    {
        if (rayMeshes.TryGetValue(model, out var cached)) return cached;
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
        var mesh = new object[] { Interlocked.Increment(ref rayMeshRevision), vertices, indices, parts, false };
        rayMeshes.Add(model, mesh);
        return mesh;
    }

    /// <summary>
    /// One mesh for an instanced actor: the model repeated under each live instance's local matrix, in the actor's
    /// space. A model part becomes one contiguous part per paint (part[7]) among the instances.
    /// Returns null (unknown coverage) when the actor has no instance source or the bake is over the vertex limit.
    /// </summary>
    object[] RayInstancedMesh(ActorData actor, VulkanModel model, RayActor entry, out BoundingBox localBounds)
    {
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
        // The entry spares the table's lock; the table keeps a bake for an actor that leaves and returns.
        var cached = entry.Instanced; if (cached == null) rayInstanced.TryGetValue(actor, out cached);
        if (cached != null && ReferenceEquals(cached.Source, source) && cached.Revision == revision &&
            cached.Start == start && cached.Count == count && ReferenceEquals(cached.Model, model))
        { entry.Instanced = cached; localBounds = cached.Bounds; return cached.Mesh; }
        var live = new List<(ulong Paint, Vector3 Hsv, Matrix Local, Vector2 Shift, Vector3[] Bones)>(count);
        bool boned = HasBones(model);
        for (int i = 0; i < count; i++)
        {
            if (actor.StaticInstances != null) { live.Add((0, Vector3.Zero, actor.StaticInstances[i], Vector2.Zero, null)); continue; }
            if (buffer.Cubes != null)
            {
                var cube = buffer.Cubes[start + i];
                // Nonzero W dithers the cube (projections, build/fade states): not a certified blocker.
                if (cube.ColorMaskHSV.W != 0) continue;
                AddLive(new Vector3(cube.ColorMaskHSV), cube.LocalMatrix, boned ? CubeTextureShift(cube) : Vector2.Zero, boned ? CubeBones(cube) : null);
            }
            else
            {
                var generic = buffer.Generic[start + i];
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
        rayInstanced.Remove(actor);
        rayInstanced.Add(actor, entry.Instanced = new RayInstancedCache { Source = source, Revision = revision, Start = start, Count = count, Model = model, Mesh = mesh, Bounds = localBounds });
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
    object[] CollectRayScene()
    {
        var center = FrameView.CameraPosition;
        var meshes = new List<object[]>(); var meshIndices = new Dictionary<object[], int>(); var instances = new List<object[]>(rayActors.Count);
        rayCapture++; rayActorsNext.Clear();
        foreach (var actor in buildActors.Values)
        {
            if (actor.Actor == null) continue;
            var actorFrame = BuildFrameOf(actor); if (actorFrame.Destroyed || !actorFrame.Visible) continue;
            var model = actor.Model;
            // Light and other model-less actors are not render geometry (DX11 enumerates renderable components only).
            if (model == null) continue;
            // Instance buffers (cube cells, generic) and static groups bake into one mesh per actor.
            bool instanced = actor.StaticInstances != null || actor.InstanceBuffer != uint.MaxValue;
            // The actor's world AABB, as DX11 InRange uses; before its first update fall back to the (baked) model bounds.
            // The scene's own box (the game's WorldAabb is refreshed by its updater a frame later, outside the actor frames).
            var bounds = actorFrame.Bounds;
            bool frameBounds = bounds.Valid && bounds.Size.LengthSquared() > 0;
            if (frameBounds && bounds.DistanceSquared(center) > RayRange * RayRange) continue;
            if (!rayActors.TryGetValue(actor.Id, out var known)) known = new RayActor();
            rayActorsNext[actor.Id] = known;
            model = RayLod(actor, known, frameBounds ? bounds : ((BoundingBoxD)model.Bounds).TransformFast(actorFrame.World), actorFrame.World);
            bool usable = model.Vertices != null && model.Parts.Count != 0;
            object[] mesh = null; var instancedBounds = BoundingBox.CreateInvalid();
            // A character without its first pose stays an unknown occupant: its bind pose would stand where nothing is drawn.
            bool posed = !instanced && usable && actor.SkinMatrices != null && HasBones(model);
            if (usable && (posed || instanced || actor.Skeleton == null || !HasBones(model)))
                mesh = instanced ? RayInstancedMesh(actor, model, known, out instancedBounds) : ReferenceEquals(known.Model, model) && known.Mesh != null ? known.Mesh : RayMesh(model);
            if (instanced || !ReferenceEquals(known.Model, model)) { known.Model = instanced ? null : model; known.Mesh = null; known.Bones = posed ? BoneCount(model) : 0; }
            else if (posed && known.Bones == 0) known.Bones = BoneCount(model);
            if (!frameBounds)
                bounds = ((BoundingBoxD)(instanced && instancedBounds.Min.X <= instancedBounds.Max.X ? instancedBounds : model.Bounds)).TransformFast(actorFrame.World);
            if (!bounds.Valid || bounds.DistanceSquared(center) > RayRange * RayRange) continue;
            // Every instance dithered (a projection) or none live: no geometry, and not an unknown occupant.
            if (instanced && mesh != null && ((int[])mesh[2]).Length == 0) continue;
            // Unposed characters, unresolved geometry and over-limit instanced bakes stay unknown occupants, as on DX11.
            int meshIndex = -1; var variants = Array.Empty<object>();
            if (mesh != null && ((object[][])mesh[3]).Length != 0 && ((int[])mesh[2]).Length != 0)
            {
                if (!meshIndices.TryGetValue(mesh, out meshIndex)) { meshIndex = meshes.Count; meshIndices[mesh] = meshIndex; meshes.Add(mesh); }
                variants = RayRecords(actor, mesh, known); if (posed) variants = RayPosed(variants, actor.SkinMatrices, known.Bones);
            }
            var world = actorFrame.World; world.Translation -= center;
            instances.Add(new object[] { actor.Id, meshIndex, RayMatrix((Matrix)world), variants, RayBounds(bounds, center) });
        }
        // Actors out of range drop their records with their meshes.
        (rayActors, rayActorsNext) = (rayActorsNext, rayActors); rayActorsNext.Clear();
        foreach (var rock in rayRock)
        {
            var world = rock.World; world.Translation -= center;
            instances.Add(new object[] { rock.Actor, meshes.Count, RayMatrix((Matrix)world), rock.Variants, RayBounds(rock.Bounds, center) }); meshes.Add(rock.Mesh);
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
