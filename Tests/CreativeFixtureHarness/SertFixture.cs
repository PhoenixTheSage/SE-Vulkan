using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using Sandbox.Common.ObjectBuilders;
using Sandbox.Game.Entities;
using Sandbox.Game.World;
using VRage.Game;
using VRageMath;

namespace CreativeFixtureHarness;

/// <summary>
/// SE-RT live scene (Run-Isolated -SeRt, Vulkan only): a closed large-grid armor room with an interior light,
/// a spotlight, a full-height pillar and a floor box. Armor is cube-instanced, so the room exercises the
/// RayScene instanced bake. One process captures native lighting, SE-RT with hardware ray query, its
/// ray-coverage and light-visibility debug views, and native again, writing SE-RT's diagnostics at each step.
/// Visual acceptance stays a human review of these captures.
/// </summary>
public sealed partial class Plugin
{
    bool sertMode;
    int sertStage;
    double sertNext;
    Assembly sertAssembly;
    object sertConfig;
    MyCubeGrid sertRoom;
    static readonly Vector3D SertOrigin = new Vector3D(0, 40, 60);

    void InitializeSert()
    {
        string fixture = Environment.GetEnvironmentVariable("SE_VULKAN_SERT_FIXTURE");
        sertMotion = fixture == "motion"; sertCosts = fixture == "costs"; sertDenoisers = fixture == "denoisers"; sertWorld = sertCosts || sertDenoisers || fixture == "world"; sertMode = sertMotion || sertWorld || fixture == "1";
    }

    void SertSet(string name, object value)
    {
        var property = sertConfig.GetType().GetProperty(name) ?? throw new MissingMemberException("SE-RT Config", name);
        property.SetValue(sertConfig, value is string text && property.PropertyType.IsEnum ? Enum.Parse(property.PropertyType, text) : value);
    }

    string SertReport()
    {
        var plugin = sertAssembly.GetType("ClientPlugin.Plugin", true).GetProperty("Instance", BindingFlags.Public | BindingFlags.Static)?.GetValue(null)
            ?? throw new InvalidOperationException("SE-RT plugin instance is missing.");
        var diagnostics = plugin.GetType().GetMethod("CaptureDiagnostics", BindingFlags.Instance | BindingFlags.NonPublic)?.Invoke(plugin, null)
            ?? throw new MissingMethodException("SE-RT Plugin", "CaptureDiagnostics");
        return (string)diagnostics.GetType().GetMethod("ToReport").Invoke(diagnostics, null);
    }

    void SertWrite(string name)
    {
        string report = SertReport();
        File.WriteAllText(Path.Combine(reports, name + ".txt"), report);
        File.AppendAllText(Path.Combine(reports, "sert-history.txt"), "=== " + name + "\n" + report + "\n\n");
    }

    void BuildSertRoom()
    {
        sertAssembly = AppDomain.CurrentDomain.GetAssemblies().SingleOrDefault(a => a.GetName().Name == "SERT")
            ?? throw new InvalidOperationException("The SE-RT profile did not load SERT.");
        sertConfig = sertAssembly.GetType("ClientPlugin.Config", true).GetField("Current", BindingFlags.Public | BindingFlags.Static)?.GetValue(null)
            ?? throw new InvalidOperationException("SE-RT Config.Current is missing.");
        long owner = MySession.Static.LocalHumanPlayer?.Identity.IdentityId ?? 0;
        var room = Grid("SE-RT shadow room", MyCubeSize.Large, SertOrigin, true);
        // Shell: floor y=0, ceiling y=4, walls at x/z = +-3; interior x,z -2..2, y 1..3.
        for (int x = -3; x <= 3; x++)
            for (int y = 0; y <= 4; y++)
                for (int z = -3; z <= 3; z++)
                    if (x == -3 || x == 3 || y == 0 || y == 4 || z == -3 || z == 3)
                    {
                        var armor = Block<MyObjectBuilder_CubeBlock>("LargeBlockArmorBlock", new Vector3I(x, y, z), owner);
                        armor.ColorMaskHSV = new Vector3(0, -.8f, .2f);
                        room.CubeBlocks.Add(armor);
                    }
        for (int y = 1; y <= 3; y++) room.CubeBlocks.Add(Block<MyObjectBuilder_CubeBlock>("LargeBlockArmorBlock", new Vector3I(0, y, 0), owner));
        room.CubeBlocks.Add(Block<MyObjectBuilder_CubeBlock>("LargeBlockArmorBlock", new Vector3I(-1, 1, 2), owner));
        var battery = Block<MyObjectBuilder_BatteryBlock>("LargeBlockBatteryBlock", new Vector3I(2, 1, -2), owner);
        battery.CurrentStoredPower = 3; battery.MaxStoredPower = 3; battery.ChargeMode = 2; battery.OnlyDischargeEnabled = true;
        room.CubeBlocks.Add(battery);
        var lamp = Block<MyObjectBuilder_InteriorLight>("SmallLight", new Vector3I(-2, 3, -2), owner);
        lamp.Radius = 20; lamp.Intensity = 5; lamp.Falloff = 1; lamp.ColorRed = 1; lamp.ColorGreen = .9f; lamp.ColorBlue = .8f;
        room.CubeBlocks.Add(lamp);
        var spot = Block<MyObjectBuilder_ReflectorLight>("LargeBlockFrontLight", new Vector3I(-2, 3, 1), owner);
        spot.Radius = 8; spot.ReflectorRadius = 30; spot.Intensity = 2; spot.Falloff = 1.5f;
        spot.BlockOrientation = new SerializableBlockOrientation(Base6Directions.Direction.Down, Base6Directions.Direction.Forward);
        room.CubeBlocks.Add(spot);
        sertRoom = (MyCubeGrid)MyEntities.CreateFromObjectBuilderAndAdd(room, false) ?? throw new InvalidOperationException("SE-RT room creation failed.");
        sertRoom.Save = false;
        // Inside cell (2,2,2), looking at the pillar base; the lamp's pillar shadow falls toward the camera.
        Camera(SertOrigin + new Vector3D(1.6, 1.8, 1.6) * 2.5, SertOrigin + new Vector3D(-.2, .6, -.2) * 2.5);
        SertSet("Enabled", false);
        SertSet("HardwareAcceleration", true);
        SertSet("RayTracedShadows", true);
        SertSet("ShadowDebugView", "Lighting");
    }

    /// <summary>Bends the pillar and the far walls and floor by up to 0.8 m through the grid's own skeleton, as a collision does.</summary>
    void DamageSertRoom()
    {
        int bent = 0;
        var skeleton = typeof(MyCubeGrid).GetField("Skeleton", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(sertRoom); var setBone = skeleton.GetType().GetMethod("SetBone");
        foreach (var block in sertRoom.GetBlocks().Where(b => b.BlockDefinition.Id.SubtypeName == "LargeBlockArmorBlock").ToArray())
        {
            var cell = block.Position; bool pillar = cell.X == 0 && cell.Z == 0 && cell.Y >= 1 && cell.Y <= 3;
            if (!pillar && cell.X != -3 && cell.Z != -3 && cell.Y != 0) continue;
            for (int i = 0; i < 27; i++)
            {
                var corner = new Vector3I(i % 3, i / 3 % 3, i / 9); var bone = cell * 2 + corner;
                // The same offset for every cube that shares the bone, so the walls stay closed.
                var offset = new Vector3((float)Math.Sin(bone.X * 2.1 + bone.Y * 1.3), (float)Math.Sin(bone.Y * 1.7 + bone.Z), (float)Math.Sin(bone.Z * 2.3 + bone.X * .7)) * .8f;
                setBone.Invoke(skeleton, new object[] { bone, offset });
            }
            bent++;
        }
        foreach (var block in sertRoom.GetBlocks().ToArray()) sertRoom.SetBlockDirty(block);
        Report("SE-RT room damaged: " + bent + " armor blocks bent.");
    }

    // Captures are queued for the render thread: never change a setting in the step that captures.
    void ExerciseSert(double seconds)
    {
        if (sertMotion) { ExerciseSertMotion(seconds); return; }
        if (sertWorld) { ExerciseSertWorld(seconds); return; }
        if (seconds < sertNext) return;
        switch (sertStage)
        {
            case 0: BuildSertRoom(); Report("SE-RT room created; SE-RT disabled for the native capture."); sertNext = seconds + 20; break;
            case 1: SertWrite("sert-native"); Capture("sert-native"); sertNext = seconds + 3; break;
            case 2: SertSet("Enabled", true); Report("SE-RT enabled with hardware acceleration."); sertNext = seconds + 30; break;
            case 3: SertWrite("sert-on"); Capture("sert-on"); sertNext = seconds + 3; break;
            case 4: SertSet("ShadowDebugView", "RayCoverage"); sertNext = seconds + 6; break;
            case 5: SertWrite("sert-coverage"); Capture("sert-coverage"); sertNext = seconds + 3; break;
            case 6: SertSet("ShadowDebugView", "SelectedLightVisibility"); sertNext = seconds + 6; break;
            case 7: SertWrite("sert-light-visibility"); Capture("sert-light-visibility"); sertNext = seconds + 3; break;
            case 8: SertSet("ShadowDebugView", "HistoryLength"); sertNext = seconds + 8; break;
            case 9: SertWrite("sert-history-length"); Capture("sert-history-length"); sertNext = seconds + 3; break;
            case 10: SertSet("ShadowDebugView", "DirectLighting"); sertNext = seconds + 8; break;
            case 11: SertWrite("sert-direct"); Capture("sert-direct"); sertNext = seconds + 3; break;
            case 12: SertSet("ShadowDebugView", "IndirectLighting"); sertNext = seconds + 8; break;
            case 13: SertWrite("sert-indirect"); Capture("sert-indirect"); sertNext = seconds + 3; break;
            case 14: SertSet("ShadowDebugView", "SelectedLightKind"); sertNext = seconds + 8; break;
            case 15: SertWrite("sert-light-kind"); Capture("sert-light-kind"); sertNext = seconds + 3; break;
            case 16: SertSet("ShadowDebugView", "BounceSources"); sertNext = seconds + 8; break;
            case 17: SertWrite("sert-bounce-sources"); Capture("sert-bounce-sources"); sertNext = seconds + 3; break;
            case 18: SertSet("RefinementAllowance", 0f); SertSet("ShadowDebugView", "DirectLighting"); sertNext = seconds + 8; break;
            case 19: SertWrite("sert-direct-no-refine"); Capture("sert-direct-no-refine"); sertNext = seconds + 3; break;
            case 20: SertSet("ShadowDebugView", "Lighting"); sertNext = seconds + 8; break;
            case 21: SertWrite("sert-no-refine"); Capture("sert-no-refine"); sertNext = seconds + 3; break;
            // Damaged armor: the ray mesh must follow the bent walls, or rays stop at the straight ones (magenta in the coverage view).
            case 22: DamageSertRoom(); sertNext = seconds + 6; break;
            case 23: SertWrite("sert-damage"); Capture("sert-damage"); sertNext = seconds + 3; break;
            case 24: SertSet("ShadowDebugView", "RayCoverage"); sertNext = seconds + 6; break;
            case 25: SertWrite("sert-damage-coverage"); Capture("sert-damage-coverage"); sertNext = seconds + 3; break;
            case 26: SertSet("ShadowDebugView", "Lighting"); SertSet("Enabled", false); sertNext = seconds + 8; break;
            case 27: SertWrite("sert-native-after"); Capture("sert-native-after"); sertNext = seconds + 8; break;
            case 28:
                var missing = captureNames.Where(name => !File.Exists(Path.Combine(reports, name + ".png"))).ToArray();
                if (missing.Length != 0) { sertNext = seconds + 2; return; }
                completed = true; completedAt = clock.Elapsed.TotalSeconds;
                File.WriteAllText(Path.Combine(reports, "fixture-completed.txt"), DateTime.UtcNow.ToString("u"));
                Report("SE-RT captures and diagnostics written; visual acceptance remains under review.");
                break;
        }
        sertStage++;
    }
}
