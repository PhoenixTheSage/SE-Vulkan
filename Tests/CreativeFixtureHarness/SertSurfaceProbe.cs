using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using ClientPlugin.Rendering;
using Sandbox;
using Sandbox.Engine.Utils;
using Sandbox.Game.Entities;
using Sandbox.Game.World;
using VRage;
using VRageMath;

namespace CreativeFixtureHarness;

/// <summary>
/// Run-Isolated -SeRtSurfaces (with -SeRtSweep): names the material behind every pixel SE-RT leaves native, why it was
/// refused, and what each glowing material emits, from SE-RT's own buffers. Then one picture per light signal.
/// </summary>
public sealed partial class Plugin
{
    static readonly bool sertSurfaces = Environment.GetEnvironmentVariable("SE_VULKAN_SERT_SURFACES") == "1";
    static readonly string[] SurfaceViews = { "SampleValidity", "SelectedLightKind", "BounceSources", "EmissiveLight", "Lighting" };
    static readonly float[] SurfaceStrengths = { 1, 4, 10 };
    List<(string Name, Action Set)> surfaceShots; Sandbox.Game.Entities.Blocks.MyTextPanel surfaceScreen; Vector3 glowFrom, glowTo; uint glowActor;
    int surfaceStep; double surfaceNext; volatile bool surfaceWanted; volatile string surfaceReport;

    bool StepSertSurfaces(double seconds)
    {
        if (seconds < surfaceNext || captureNames.Any(n => !File.Exists(Path.Combine(reports, n + ".png")))) return false;
        if (surfaceStep == 0) { surfaceStep = 1; surfaceWanted = true; surfaceNext = seconds + 1; return false; }
        if (surfaceWanted) return false;
        if (surfaceStep == 1) File.WriteAllText(Path.Combine(reports, "sert-surfaces.txt"), surfaceReport ?? sweepError ?? "nothing read");
        surfaceShots ??= SurfaceShots(); int shot = (surfaceStep - 1) / 2; if (shot >= surfaceShots.Count) return true;
        if (surfaceStep % 2 == 1) surfaceShots[shot].Set(); else Capture(surfaceShots[shot].Name);
        surfaceStep++; surfaceNext = seconds + 2; return false;
    }
    List<(string, Action)> SurfaceShots()
    {
        var shots = new List<(string, Action)>(); var eye = MySpectator.Static.Position; var up = MySpectator.Static.Orientation.Up;
        void Show(float strength, string view) { SertSet("EmissiveLight", strength); SertSet("ShadowDebugView", view); }
        foreach (string view in SurfaceViews) shots.Add(("surface-" + view, () => SertSet("ShadowDebugView", view)));
        // The block that lights the first view point most, seen from there.
        shots.Add(("glow-source", () =>
        {
            var look = eye + (Vector3D)glowTo; Camera(eye + (Vector3D)glowFrom + up * .8, look); MySpectator.Static.SetTarget(look, up); SertSet("ShadowDebugView", "Lighting");
            var block = MyEntities.GetEntities().OfType<MyCubeGrid>().SelectMany(g => g.GetFatBlocks()).FirstOrDefault(f => f.Render.RenderObjectIDs.Contains(glowActor) || f.Subparts != null && f.Subparts.Values.Any(s => s.Render.RenderObjectIDs.Contains(glowActor)));
            File.WriteAllText(Path.Combine(reports, "sert-glow-source.txt"), block == null ? "no block has render object " + glowActor : block.BlockDefinition.Id + " " + block.DisplayNameText + "; working " + block.IsWorking + ((block as Sandbox.Game.Entities.Blocks.MyLightingBlock) is { } l ? "; light " + l.Color + " range " + l.Radius + " intensity " + l.Intensity : ""));
        }));
        // Beside a screen, looking at what it can light: glow alone and the picture at each strength, the screen off, then without SE-RT.
        shots.Add(("screen-glow1", () => { FaceScreen(eye, up); Show(1, "EmissiveLight"); })); shots.Add(("screen-light1", () => Show(1, "Lighting")));
        foreach (float strength in SurfaceStrengths.Skip(1)) { shots.Add(("screen-glow" + strength, () => Show(strength, "EmissiveLight"))); shots.Add(("screen-light" + strength, () => Show(strength, "Lighting"))); }
        shots.Add(("screen-off-glow4", () => { if (surfaceScreen != null) surfaceScreen.Enabled = false; Show(4, "EmissiveLight"); })); shots.Add(("screen-off-light4", () => Show(4, "Lighting")));
        shots.Add(("screen-native", () => { if (surfaceScreen != null) surfaceScreen.Enabled = true; SertSet("Enabled", false); }));
        return shots;
    }
    void FaceScreen(Vector3D eye, Vector3D up)
    {
        var screens = MyEntities.GetEntities().OfType<MyCubeGrid>().SelectMany(g => g.GetFatBlocks().OfType<Sandbox.Game.Entities.Blocks.MyTextPanel>()).Where(s => s.IsWorking).OrderBy(s => Vector3D.DistanceSquared(s.PositionComp.GetPosition(), eye)).ToArray();
        var text = new StringBuilder(); bool done = false;
        foreach (var screen in screens.Take(30))
        {
            // The side with room is the one the screen faces.
            var at = screen.PositionComp.GetPosition(); double best = 0; Vector3D forward = default;
            foreach (var way in new[] { screen.WorldMatrix.Forward, screen.WorldMatrix.Backward })
            { var hit = MyEntities.GetIntersectionWithLine(ref Line(at + way * 1.4, at + way * 9), screen, null); double free = hit.HasValue ? Vector3D.Distance(at, hit.Value.IntersectionPointInWorldSpace) : 9; if (free > best) { best = free; forward = way; } }
            text.AppendLine(screen.BlockDefinition.Id.SubtypeName + " " + screen.CustomName + "; " + Vector3D.Distance(at, eye).ToString("0.0") + " m; room " + best.ToString("0.0") + " m");
            if (done || best < 3 || Math.Abs(Vector3D.Dot(forward, up)) > .5) continue; done = true; surfaceScreen = screen;
            var side = Vector3D.Cross(forward, up); var stand = at + forward * .5 + side * 1.9 + up * .3; var look = at + forward * Math.Min(4, best) - up * 2.2;
            Camera(stand, look); MySpectator.Static.SetTarget(look, up); text.AppendLine("^ shown");
        }
        File.WriteAllText(Path.Combine(reports, "sert-screens.txt"), text.ToString());
    }

    sealed class SurfaceScene
    {
        const BindingFlags Hidden = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
        public readonly int[] Triangles, Instances, Nodes, Materials; public readonly float[] Positions, InstanceValues, NodeValues, MaterialValues; public readonly object[][] Sources;
        public readonly uint Top; public readonly (uint, uint)[] Emitters;
        static int[] Words(Array source)
        {
            if (source.Length == 0) return Array.Empty<int>();
            var words = new int[Marshal.SizeOf(source.GetType().GetElementType()) / 4 * source.Length]; var pin = GCHandle.Alloc(source, GCHandleType.Pinned);
            try { Marshal.Copy(pin.AddrOfPinnedObject(), words, 0, words.Length); } finally { pin.Free(); } return words;
        }
        static float[] Floats(int[] words) { var f = new float[words.Length]; Buffer.BlockCopy(words, 0, f, 0, words.Length * 4); return f; }
        public SurfaceScene(object scene)
        {
            scene.GetType().GetMethod("Flatten").Invoke(scene, null);
            object Get(string n) => scene.GetType().GetField(n, Hidden).GetValue(scene);
            Triangles = Words((Array)Get("Triangles")); Instances = Words((Array)Get("Instances")); Nodes = Words((Array)Get("Nodes")); Materials = Words((Array)Get("Materials"));
            Positions = Floats(Words((Array)Get("Vertices"))); InstanceValues = Floats(Instances); NodeValues = Floats(Nodes); MaterialValues = Floats(Materials);
            var rows = (Array)Get("Instances"); var identity = rows.GetType().GetElementType().GetField("Identity");
            // Per instance: the actor and its parts.
            Sources = ((object[][])Get("InstanceParts")).Select((parts, i) => new[] { identity.GetValue(rows.GetValue(i)), parts }).ToArray(); Top = (uint)Get("TlasRoot"); Emitters = ((uint, uint)[])Get("Emitters");
        }
        // Instance: world 0..15, inverse 16..31, min 32, root 35, max 36, identity 39, material base 40. Vertex: position 0, u 3, v 7.
        public Matrix Row(int i, int at) { int k = i * 44 + at; var v = InstanceValues; return new Matrix(v[k], v[k + 1], v[k + 2], v[k + 3], v[k + 4], v[k + 5], v[k + 6], v[k + 7], v[k + 8], v[k + 9], v[k + 10], v[k + 11], v[k + 12], v[k + 13], v[k + 14], v[k + 15]); }
        public Vector3 Vertex(int t, int corner) { int k = Triangles[t * 4 + corner] * 8; return new Vector3(Positions[k], Positions[k + 1], Positions[k + 2]); }
        bool Box(int n, Vector3 o, Vector3 inv, float far)
        {
            float a = 0, b = far; n *= 8;
            for (int j = 0; j < 3; j++) { float s = o.GetDim(j), i = inv.GetDim(j), p = (NodeValues[n + j] - s) * i, q = (NodeValues[n + 4 + j] - s) * i; a = Math.Max(a, Math.Min(p, q)); b = Math.Min(b, Math.Max(p, q)); }
            return b >= a;
        }
        static Vector3 Inverse(Vector3 d) => new Vector3(1 / (Math.Abs(d.X) < 1e-12f ? 1e-12f : d.X), 1 / (Math.Abs(d.Y) < 1e-12f ? 1e-12f : d.Y), 1 / (Math.Abs(d.Z) < 1e-12f ? 1e-12f : d.Z));
        /// <summary>Every triangle the ray meets, near to far, whatever its material.</summary>
        public List<(float At, int Instance, int Triangle)> Hits(Vector3 o, Vector3 d, float far)
        {
            var hits = new List<(float, int, int)>(); var stack = new Stack<int>(); stack.Push((int)Top); var inv = Inverse(d);
            while (stack.Count != 0)
            {
                int n = stack.Pop(); if (!Box(n, o, inv, far)) continue; int left = Nodes[n * 8 + 3], count = Nodes[n * 8 + 7];
                if (count == 0) { stack.Push(left); stack.Push(left + 1); continue; }
                for (int i = left; i < left + count; i++)
                {
                    int root = Instances[i * 44 + 35]; if (root == -1) continue; var back = Row(i, 16); Vector3 lo = Vector3.Transform(o, back), ld = Vector3.TransformNormal(d, back), li = Inverse(ld);
                    var inner = new Stack<int>(); inner.Push(root);
                    while (inner.Count != 0)
                    {
                        int b = inner.Pop(); if (!Box(b, lo, li, far)) continue; int first = Nodes[b * 8 + 3], many = Nodes[b * 8 + 7];
                        if (many == 0) { inner.Push(first); inner.Push(first + 1); continue; }
                        for (int t = first; t < first + many; t++)
                        {
                            Vector3 v = Vertex(t, 0), e = Vertex(t, 1) - v, f = Vertex(t, 2) - v, c = Vector3.Cross(ld, f); float det = Vector3.Dot(e, c); if (Math.Abs(det) < 1e-12f) continue;
                            var s = lo - v; float u = Vector3.Dot(s, c) / det; if (u < 0 || u > 1) continue; var k = Vector3.Cross(s, e); float w = Vector3.Dot(ld, k) / det; if (w < 0 || u + w > 1) continue;
                            float at = Vector3.Dot(f, k) / det; if (at > .0005f && at < far) hits.Add((at, i, t));
                        }
                    }
                }
            }
            hits.Sort((a, b) => a.Item1.CompareTo(b.Item1)); return hits;
        }
        public int Material(int instance, int triangle) => Instances[instance * 44 + 40] + Triangles[triangle * 4 + 3];
        public string Name(int instance, int triangle)
        {
            var variant = (object[])((object[])Sources[instance][1])[Triangles[triangle * 4 + 3]]; var part = (object[])variant[0]; var textures = (object[])variant[2]; var paths = (string[])variant[5];
            string Short(string p) => string.IsNullOrEmpty(p) ? "-" : p.Length > 46 ? ".." + p.Substring(p.Length - 44) : p;
            return part[3] + "/" + part[5] + " flags " + Materials[Material(instance, triangle) * 24 + 9] + " missing " + string.Join("", textures.Select(t => t == null ? "x" : "o")) + " " + Short(paths[0]) + " | " + Short(paths[2]);
        }
    }

    void ProbeSertSurfaces(Func<string, object> get, Func<object, ulong> id, Action<ulong, int, long, byte[]> read, byte[] identity, byte[] position)
    {
        var metadata = new byte[position.Length]; read(id(get("previousMetadata")), 0, 0, metadata);
        var scene = new SurfaceScene(get("builtScene"));
        if (scene.Nodes.Length == 0) { File.WriteAllText(Path.Combine(reports, "sert-surfaces.txt"), "No trees to probe: hardware tracing keeps them on the GPU."); return; }
        int width = (int)get("width"); var text = new StringBuilder(); int total = 0;
        var tallies = new Dictionary<string, Dictionary<string, int>>(); var random = new Random(1);
        void Count(string group, string name) { if (!tallies.TryGetValue(group, out var g)) tallies[group] = g = new Dictionary<string, int>(); g[name] = g.TryGetValue(name, out int n) ? n + 1 : 1; }
        for (int i = 0; i < identity.Length / 8; i++)
        {
            float F(int c) => BitConverter.ToSingle(position, i * 16 + c * 4); if (F(3) <= 0) continue; total++;
            bool matched = BitConverter.ToUInt32(identity, i * 8) != 0, valid = BitConverter.ToSingle(metadata, i * 16) > 0; if (matched && valid) continue;
            var p = new Vector3(F(0), F(1), F(2)); float depth = p.Length(); var d = p / depth; int reason = matched ? (int)(BitConverter.ToSingle(metadata, i * 16 + 4) + .5f) : 0;
            Count("pixels", matched ? "ray unknown, reason " + reason : "no surface matched");
            if (random.Next(matched ? 4 : 2) != 0) continue;
            var hits = scene.Hits(Vector3.Zero, d, depth + 1); var near = hits.OrderBy(h => Math.Abs(h.At - depth)).FirstOrDefault(); float gap = hits.Count == 0 ? 99 : Math.Abs(near.At - depth);
            string surface = gap > .5f ? "nothing near the depth" : scene.Name(near.Instance, near.Triangle) + (gap > .05f ? " off by over 5 cm" : "");
            if (!matched) { var first = hits.FirstOrDefault(h => h.At < depth - .05f && (scene.Materials[scene.Material(h.Instance, h.Triangle) * 24 + 9] & (32 | 128)) == 0); Count("no surface matched", surface + (first.At > 0 ? "  BEHIND " + scene.Name(first.Instance, first.Triangle) : "")); continue; }
            Count("ray unknown " + reason + ", from surface", surface);
            var n = Vector3.Normalize(Vector3.Cross(scene.Vertex(near.Triangle, 1) - scene.Vertex(near.Triangle, 0), scene.Vertex(near.Triangle, 2) - scene.Vertex(near.Triangle, 0)));
            n = Vector3.Normalize(Vector3.TransformNormal(n, scene.Row(near.Instance, 0))); if (Vector3.Dot(n, d) > 0) n = -n;
            for (int k = 0; k < 6; k++)
            {
                var v = Vector3.Normalize(n + Vector3.Normalize(new Vector3(random.NextDouble() - .5, random.NextDouble() - .5, random.NextDouble() - .5)));
                foreach (var h in scene.Hits(p + n * .002f, v, 32)) { int flags = scene.Materials[scene.Material(h.Instance, h.Triangle) * 24 + 9]; if ((flags & (2 | 8 | 16)) != 0) { Count("ray unknown " + reason + ", rays from there meet", scene.Name(h.Instance, h.Triangle)); break; } if ((flags & (1 | 32)) == 0) break; }
            }
        }
        text.AppendLine("pixels with a surface " + total);
        foreach (var g in tallies.OrderBy(g => g.Key == "pixels" ? "" : g.Key)) { int sum = g.Value.Values.Sum(); text.AppendLine("== " + g.Key + ": " + sum); foreach (var e in g.Value.OrderByDescending(e => e.Value).Take(14)) text.AppendLine($"{100f * e.Value / sum,5:F1}%  {e.Key}"); }
        // Glow: the tile SE-RT samples, per material, with the area that carries it.
        var tiles = new Dictionary<int, (float Mean, float Glow)>(); var glow = new Dictionary<string, (int Count, float Area, float Power, float Near, float Mean, float Tile, float Mult)>();
        (float Mean, float Glow) Tile(int tile)
        {
            if (tiles.TryGetValue(tile, out var known)) return known; var color = new byte[64 * 64 * 8]; var extra = new byte[color.Length];
            read(id(get("colorAtlas")), tile, 0, color); read(id(get("extensionAtlas")), tile, 0, extra); double light = 0, mask = 0;
            float Half(byte[] b, int at) => HalfToFloat(BitConverter.ToUInt16(b, at));
            for (int i = 0; i < 4096; i++) { float e = Math.Max(0, Half(extra, i * 8) - 1f / 255); mask += e; light += e * (1 - Half(color, i * 8 + 6)) * (.2126 * Half(color, i * 8) + .7152 * Half(color, i * 8 + 2) + .0722 * Half(color, i * 8 + 4)); }
            return tiles[tile] = ((float)(light / 4096), (float)(mask / 4096));
        }
        foreach (var (i, t) in scene.Emitters)
        {
            int m = scene.Material((int)i, (int)t); var world = scene.Row((int)i, 0); Vector3 a = Vector3.Transform(scene.Vertex((int)t, 0), world), b = Vector3.Transform(scene.Vertex((int)t, 1), world), c = Vector3.Transform(scene.Vertex((int)t, 2), world);
            float area = Vector3.Cross(b - a, c - a).Length() / 2, near = a.Length(); var tile = Tile(scene.Materials[m * 24 + 8]); float mult = scene.MaterialValues[m * 24 + 4]; string name = scene.Name((int)i, (int)t);
            glow.TryGetValue(name, out var g); glow[name] = (g.Count + 1, g.Area + area, g.Power + area * tile.Mean * mult, g.Count == 0 ? near : Math.Min(g.Near, near), tile.Mean, tile.Glow, mult);
        }
        text.AppendLine("== glowing materials " + glow.Count + ", triangles " + scene.Emitters.Length);
        void Row(KeyValuePair<string, (int Count, float Area, float Power, float Near, float Mean, float Tile, float Mult)> g) => text.AppendLine($"power {g.Value.Power,8:F3}  area {g.Value.Area,8:F2} m2  triangles {g.Value.Count,6}  nearest {g.Value.Near,5:F1} m  light {g.Value.Mean:F4}  glow {g.Value.Tile:F3}  x{g.Value.Mult:F2}  {g.Key}");
        foreach (var g in glow.OrderByDescending(g => g.Value.Power).Take(45)) Row(g);
        text.AppendLine("== nearest, within 12 m"); foreach (var g in glow.Where(g => g.Value.Near < 12).OrderBy(g => g.Value.Near).Take(40)) Row(g);
        // What lights the tunnel floor in the saved view: every glowing triangle it sees, with its color.
        var tints = new Dictionary<int, Vector3>();
        Vector3 Tint(int tile)
        {
            if (tints.TryGetValue(tile, out var known)) return known; var color = new byte[64 * 64 * 8]; var extra = new byte[color.Length]; double r = 0, g = 0, bl = 0;
            read(id(get("colorAtlas")), tile, 0, color); read(id(get("extensionAtlas")), tile, 0, extra);
            float Half(byte[] x, int at) => HalfToFloat(BitConverter.ToUInt16(x, at));
            for (int i = 0; i < 4096; i++) { float e = Math.Max(0, Half(extra, i * 8) - 1f / 255) * (1 - Half(color, i * 8 + 6)) / 4096; r += e * Half(color, i * 8); g += e * Half(color, i * 8 + 2); bl += e * Half(color, i * 8 + 4); }
            return tints[tile] = new Vector3(r, g, bl);
        }
        foreach (var spot in new[] { (.45f, .74f), (.36f, .60f), (.75f, .45f) })
        {
            int height = position.Length / 16 / width, at = (int)(spot.Item2 * height) * width + (int)(spot.Item1 * width); var p = new Vector3(BitConverter.ToSingle(position, at * 16), BitConverter.ToSingle(position, at * 16 + 4), BitConverter.ToSingle(position, at * 16 + 8));
            var lit = new Dictionary<string, (Vector3 Light, int Count, float Near, string Detail)>(); float strongest = 0; var eye = p * (1 - .01f / Math.Max(p.Length(), 1e-3f));
            foreach (var (i, t) in scene.Emitters)
            {
                var world = scene.Row((int)i, 0); Vector3 a = Vector3.Transform(scene.Vertex((int)t, 0), world), v = Vector3.Transform(scene.Vertex((int)t, 1), world), c = Vector3.Transform(scene.Vertex((int)t, 2), world);
                var mid = (a + v + c) / 3; var to = mid - eye; float far = to.Length(); if (far < .05f || far > 60) continue; to /= far; var cross = Vector3.Cross(v - a, c - a);
                int m = scene.Material((int)i, (int)t); float seen = Math.Abs(Vector3.Dot(cross, to)) / 2 / (far * far) * scene.MaterialValues[m * 24 + 4]; var light = Tint(scene.Materials[m * 24 + 8]) * new Vector3(scene.MaterialValues[m * 24], scene.MaterialValues[m * 24 + 1], scene.MaterialValues[m * 24 + 2]) * seen;
                if (light.Length() < 1e-7f || scene.Hits(eye, to, far - .02f).Any(h => (scene.Materials[scene.Material(h.Instance, h.Triangle) * 24 + 9] & (32 | 128)) == 0 && h.Triangle != t)) continue;
                if (spot.Item1 == .45f && light.Length() > strongest) { strongest = light.Length(); glowFrom = p; glowTo = mid; glowActor = (uint)scene.Sources[(int)i][0]; }
                string name = "actor " + scene.Sources[(int)i][0] + " " + scene.Name((int)i, (int)t); lit.TryGetValue(name, out var l);
                lit[name] = (l.Light + light, l.Count + 1, l.Count == 0 ? far : Math.Min(l.Near, far), $"fixture {(scene.Instances[(int)i * 44 + 42] & 1) != 0} tint {scene.MaterialValues[m * 24]:F3} {scene.MaterialValues[m * 24 + 1]:F3} {scene.MaterialValues[m * 24 + 2]:F3} glow x{scene.MaterialValues[m * 24 + 4]:F2} paint {scene.MaterialValues[m * 24 + 20]:F3} {scene.MaterialValues[m * 24 + 21]:F3} {scene.MaterialValues[m * 24 + 22]:F3} at {mid.X:F1} {mid.Y:F1} {mid.Z:F1}");
            }
            text.AppendLine($"== glow reaching view point {spot.Item1:F2} {spot.Item2:F2} (at {p.X:F1} {p.Y:F1} {p.Z:F1})");
            foreach (var l in lit.OrderByDescending(l => l.Value.Light.Length()).Take(10)) text.AppendLine($"rgb {l.Value.Light.X * 1e6:F1} {l.Value.Light.Y * 1e6:F1} {l.Value.Light.Z * 1e6:F1} e-6  triangles {l.Value.Count}  nearest {l.Value.Near:F1} m  {l.Value.Detail}  {l.Key}");
        }
        surfaceReport = text.ToString();
    }
    static float HalfToFloat(ushort h)
    {
        int e = h >> 10 & 31, m = h & 1023; float v = e == 0 ? m / 16777216f : e == 31 ? 65504 : (float)((1 + m / 1024.0) * Math.Pow(2, e - 15)); return (h & 32768) != 0 ? -v : v;
    }
}
