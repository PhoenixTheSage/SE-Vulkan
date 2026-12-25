using System.Globalization;
using System.Text.Json;
using Sandbox.Engine.Physics;
using Sandbox.Game;
using Sandbox.Game.Entities;
using Sandbox.Game.World;
using Sandbox.ModAPI;
using VRage.Game.Entity;
using VRage.Game.ObjectBuilders.Components;
using VRageMath;

namespace ScenePerformanceHarness;

// SE_VULKAN_FLIGHT_EXPLOSIONS=1 (with SE_VULKAN_SPECTATOR_FLIGHT=1): replaces the flight path with explosion legs, for
// the stall on rocket hits against grids and asteroids. The camera holds still on a target, a quiet "-hold" leg
// records the control, and a "-boom" leg detonates a volley of stock-rocket explosions (MyMissile's own explosion
// info: 500 damage, 4 m radius, voxel cutout, deformation, decals, shrapnel and particle debris) every
// SE_VULKAN_FLIGHT_EXPLOSION_SECONDS (default 1.5) seconds, SE_VULKAN_FLIGHT_EXPLOSION_VOLLEY (default 4)
// explosions each. Targets: the grid with the most blocks within 5 km of the spawn that a safe zone does not protect,
// and the nearest asteroid. Points are physics ray hits from the camera, so explosions land on visible surfaces.
// The seed is fixed, so both backends see the same aim; the physical outcome can still differ between processes.
// Every present row carries the explosions detonated since the previous present (flight-frames.csv "booms"), and
// explosions.json records each volley and the target's block count, so a run that did no damage is visible.
// Diagnostic lane: run it with -CpuDetail for phase tails.
public sealed partial class Plugin
{
    static bool ExplosionsEnabled=>Environment.GetEnvironmentVariable("SE_VULKAN_FLIGHT_EXPLOSIONS")=="1";
    static readonly int explosionVolley=int.TryParse(Environment.GetEnvironmentVariable("SE_VULKAN_FLIGHT_EXPLOSION_VOLLEY"),out int v)&&v>0?v:4;
    static readonly double explosionSeconds=double.TryParse(Environment.GetEnvironmentVariable("SE_VULKAN_FLIGHT_EXPLOSION_SECONDS"),NumberStyles.Float,CultureInfo.InvariantCulture,out double s)&&s>0?s:1.5;
    static int boomsSincePresent;
    readonly Random boomRandom=new(1234);
    readonly List<object> boomLog=new();
    float boomDamage=500,boomRadius=4;
    MyCubeGrid boomGrid;int boomGridBlocks;

    List<FlightLeg> PlanExplosions(Vector3D spawn)
    {
        ReadStockMissile();
        var legs=new List<FlightLeg>();
        var grid=MyEntities.GetEntities().OfType<MyCubeGrid>()
            .Where(g=>!g.Closed&&g.Physics!=null&&!g.IsPreview&&g.Projector==null&&Vector3D.Distance(g.PositionComp.WorldVolume.Center,spawn)<5000&&MySessionComponentSafeZones.IsActionAllowed((MyEntity)g,MySafeZoneAction.Damage))
            .OrderByDescending(g=>g.BlocksCount).FirstOrDefault();
        if(grid!=null)
        {
            boomGrid=grid;boomGridBlocks=grid.BlocksCount;
            var start=grid.PositionComp.WorldVolume;var d=Vector3D.Normalize(spawn-start.Center);if(!d.IsValid()||d.LengthSquared()<.5)d=Vector3D.Forward;
            var up=Vector3D.Normalize(Vector3D.Cross(Vector3D.Cross(d,Math.Abs(d.Y)<.9?Vector3D.Up:Vector3D.Right),d));
            double distance=start.Radius*1.6+30;
            // The camera follows the grid's current center: a struck grid may drift or split.
            (Vector3D,Vector3D,Vector3D) Hold(double _){var c=grid.Closed?start.Center:grid.PositionComp.WorldVolume.Center;var p=c+d*distance;return (p,Vector3D.Normalize(c-p),up);}
            legs.Add(new FlightLeg{Name="grid-settle",Duration=10,Record=false,At=Hold});
            legs.Add(new FlightLeg{Name="grid-hold",Duration=8,At=Hold});
            legs.Add(new FlightLeg{Name="grid-boom",Duration=15,At=Hold,Tick=(t,leg)=>Volleys(t,leg,Hold(0).Item1,()=>grid.Closed?start.Center:grid.PositionComp.WorldVolume.Center,start.Radius*.6,grid)});
            legs.Add(new FlightLeg{Name="grid-after",Duration=8,At=Hold});
            flightEvidence.Add(new{Target="grid",grid.DisplayName,grid.EntityId,grid.BlocksCount,grid.GridSizeEnum,Center=start.Center,start.Radius});
        }
        var rock=MySession.Static.VoxelMaps.Instances.Where(m=>m is not MyPlanet&&m.RootVoxel==m).OrderBy(m=>Vector3D.Distance(m.PositionComp.WorldVolume.Center,spawn)).FirstOrDefault();
        if(rock!=null)
        {
            var c=rock.PositionComp.WorldVolume.Center;double r=rock.PositionComp.WorldVolume.Radius;
            var d=Vector3D.Normalize(spawn-c);if(!d.IsValid()||d.LengthSquared()<.5)d=Vector3D.Forward;
            var up=Vector3D.Normalize(Vector3D.Cross(Vector3D.Cross(d,Math.Abs(d.Y)<.9?Vector3D.Up:Vector3D.Right),d));
            // Close enough that 4 m craters are many pixels: the surface along d, then 60 m out.
            var surface=MyPhysics.CastRay(c+d*(r*2),c)?.Position??c+d*r*.6;var hold=surface+d*60;
            (Vector3D,Vector3D,Vector3D) Hold(double _)=>(hold,Vector3D.Normalize(surface-hold),up);
            legs.Add(new FlightLeg{Name="rock-settle",Duration=10,Record=false,At=Hold});
            legs.Add(new FlightLeg{Name="rock-hold",Duration=8,At=Hold});
            legs.Add(new FlightLeg{Name="rock-boom",Duration=15,At=Hold,Tick=(t,leg)=>Volleys(t,leg,hold,()=>surface,25,null)});
            legs.Add(new FlightLeg{Name="rock-after",Duration=8,At=Hold});
            flightEvidence.Add(new{Target="asteroid",rock.StorageName,Center=c,Radius=r,Surface=surface});
        }
        if(legs.Count==0)throw new Exception("No grid or asteroid for the explosion lane.");
        flightEvidence.Add(new{Explosions=new{Volley=explosionVolley,Seconds=explosionSeconds,Damage=boomDamage,Radius=boomRadius}});
        return legs;
    }
    // The stock rocket's explosion damage and radius from the loaded definitions (Ammos.sbc ships 500 and 4).
    void ReadStockMissile()
    {
        try{var ammo=Sandbox.Definitions.MyDefinitionManager.Static.GetAmmoDefinition(new VRage.Game.MyDefinitionId(typeof(Sandbox.Common.ObjectBuilders.Definitions.MyObjectBuilder_MissileAmmoDefinition),"Missile")) as Sandbox.Definitions.MyMissileAmmoDefinition;
            if(ammo!=null){boomDamage=ammo.MissileExplosionDamage;boomRadius=ammo.MissileExplosionRadius;}}catch{}
    }
    int boomVolleysDone;string boomLeg;
    void Volleys(double t,FlightLeg leg,Vector3D camera,Func<Vector3D> aim,double spread,MyCubeGrid grid)
    {
        if(boomLeg!=leg.Name){boomLeg=leg.Name;boomVolleysDone=0;}
        // First volley 1 s in, so the leg's first frames are quiet.
        int due=t<1?0:1+(int)((t-1)/explosionSeconds);
        while(boomVolleysDone<due){boomVolleysDone++;Volley(leg.Name,camera,aim(),spread,grid);}
    }
    void Volley(string leg,Vector3D camera,Vector3D center,double spread,MyCubeGrid grid)
    {
        var forward=Vector3D.Normalize(center-camera);var right=Vector3D.Normalize(Vector3D.Cross(forward,Math.Abs(forward.Y)<.9?Vector3D.Up:Vector3D.Right));var up=Vector3D.Cross(right,forward);
        int before=grid?.BlocksCount??0,fired=0,missed=0;
        for(int i=0;i<explosionVolley;i++)
        {
            var target=center+right*((boomRandom.NextDouble()*2-1)*spread)+up*((boomRandom.NextDouble()*2-1)*spread);
            var to=camera+Vector3D.Normalize(target-camera)*(Vector3D.Distance(camera,target)+spread*4);
            var hit=MyPhysics.CastRay(camera,to);if(hit==null){missed++;continue;}
            var point=hit.Value.Position;var entity=hit.Value.HkHitInfo.GetHitEntity() as MyEntity;
            var sphere=new BoundingSphereD(point,boomRadius);
            var info=new MyExplosionInfo
            {
                PlayerDamage=0,Damage=boomDamage,ExplosionType=MyExplosionTypeEnum.MISSILE_EXPLOSION,ExplosionSphere=sphere,LifespanMiliseconds=700,
                HitEntity=entity,ParticleScale=1,Direction=(Vector3)forward,VoxelExplosionCenter=point+boomRadius*forward*.25,
                ExplosionFlags=MyExplosionFlags.AFFECT_VOXELS|MyExplosionFlags.APPLY_FORCE_AND_DAMAGE|MyExplosionFlags.CREATE_DECALS|MyExplosionFlags.CREATE_SHRAPNELS|MyExplosionFlags.APPLY_DEFORMATION|MyExplosionFlags.CREATE_PARTICLE_DEBRIS|MyExplosionFlags.CREATE_PARTICLE_EFFECT,
                VoxelCutoutScale=.3f,PlaySound=true,ApplyForceAndDamage=true,KeepAffectedBlocks=true,IgnoreFriendlyFireSetting=true,CheckIntersections=true,
            };
            MyExplosions.AddExplosion(ref info);fired++;
        }
        Interlocked.Add(ref boomsSincePresent,fired);
        boomLog.Add(new{Leg=leg,Seconds=Math.Round(lifetime.Elapsed.TotalSeconds,3),Fired=fired,Missed=missed,GridBlocksBefore=grid==null?(int?)null:before,GridClosed=grid?.Closed});
        WriteExplosions();
    }
    // Also written when the flight finishes, with the grid's final block count against its count at planning.
    void WriteExplosions()=>File.WriteAllText(Path.Combine(reports,"explosions.json"),JsonSerializer.Serialize(new{
        Grid=boomGrid==null?null:(object)new{boomGrid.DisplayName,BlocksAtPlan=boomGridBlocks,BlocksNow=boomGrid.BlocksCount,boomGrid.Closed},Volleys=boomLog},sweepJson));
}
