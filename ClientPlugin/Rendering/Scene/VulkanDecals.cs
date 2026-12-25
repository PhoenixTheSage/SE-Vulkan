using System;
using System.Collections.Generic;
using System.Linq;
using ClientPlugin.Rendering.Interop;
using VRage;
using VRage.Render.Scene;
using VRageMath;
using VRageRender;
using VRageRender.Messages;
namespace ClientPlugin.Rendering.Scene;
internal sealed class VulkanDecals
{
    private sealed class Decal:DecalQueueEntry {public uint[] Parents;public MyDecalTopoData Topo;public MyDecalFlags Flags;public string Material;public int Index,Expiry;public float Distance;public double LastSeen;}
    // Residency follows DX11's MyScreenDecals (DecalQueue): past the quality limit the least recently drawn decal fades;
    // nothing is refused.
    private readonly DecalQueue<Decal> decals=new();private readonly Dictionary<string,MyDecalMaterialDesc[]> materials=new Dictionary<string,MyDecalMaterialDesc[]>(StringComparer.Ordinal);
    private readonly NativeBackend backend;private readonly VulkanScene scene;private double time;
    // Camera and quality of the last Draw, for DX11's placement test and queue limit when a decal is created.
    private Vector3D lastCamera;private bool hasCamera;private int lastQuality=2;private float lastFactor=1;
    public int Count=>decals.Count;public long Submitted {get;private set;}
    private readonly HashSet<uint> owners=new HashSet<uint>();private bool ownersDirty=true;
    public bool HasEntityDecals(uint owner){if(ownersDirty){owners.Clear();foreach(var d in decals.Values)foreach(uint parent in d.Parents)owners.Add(parent);ownersDirty=false;}return owners.Contains(owner);}
    static float QualityFactor(int quality)=>DecalQueue<Decal>.QualityIndex(quality) switch{0=>.11111f,1=>.44444f,_=>1f};
    // MyScreenDecals.CanBePlaced: a decal created beyond four times its quality-scaled draw distance is dropped unless
    // it survives off-screen deletion. A decal whose parent is not known yet is kept; Draw removes it if the parent
    // never appears.
    bool CanBePlaced(Decal d)
    {
        if(!hasCamera||d.Flags.HasFlag(MyDecalFlags.IgnoreOffScreenDeletion))return true;Vector3D position;
        if(d.Flags.HasFlag(MyDecalFlags.World))position=d.Topo.WorldPosition;else{var parent=MyIDTracker<MyActor>.FindByID(d.Parents[0]);if(parent==null)return true;position=((MatrixD)d.Topo.MatrixCurrent*parent.WorldMatrix).Translation;}
        return Vector3D.DistanceSquared(position,lastCamera)<=d.Distance*lastFactor*4;
    }
    public VulkanDecals(NativeBackend backend,VulkanScene scene){this.backend=backend;this.scene=scene;}
    // Frame split (milestone 3): Draw runs in Apply into its own list; LatchPackets hands it to Build, whose prologue
    // adds it to the backend after packet collection starts.
    private List<NativeDecalDraw> packets=new(),latchedPackets=new();
    public void LatchPackets(){(packets,latchedPackets)=(latchedPackets,packets);packets.Clear();}
    public void SubmitPackets()=>backend.DecalPackets.AddRange(latchedPackets);
    public bool Process(MyRenderMessageBase message)
    {
        ownersDirty=true;
        if(message is MyRenderMessageRegisterScreenDecalsMaterials m){foreach(var p in m.MaterialDescriptions)materials[p.Key]=p.Value.ToArray();return true;}
        if(message is MyRenderMessageSetDecalGlobals g){decals.SetLimits(g.Globals.DecalQueueSize,g.Globals.DecalTrailsQueueSize);return true;}
        if(message is MyRenderMessageCreateScreenDecal c)
        {
            if(c.ParentIDs==null||c.ParentIDs.Length==0)return true;
            var decal=new Decal{Id=c.ID,Parents=(uint[])c.ParentIDs.Clone(),Topo=c.TopoData,Flags=c.Flags,IgnoresLimit=c.Flags.HasFlag(MyDecalFlags.IgnoreRenderLimits),Material=c.Material,Index=c.MaterialIndex,Expiry=c.TimeUntilLive<0?int.MaxValue:c.TimeUntilLive,Trail=c.IsTrail,Distance=c.RenderSqDistance>0?c.RenderSqDistance:10000,LastSeen=time};
            if(CanBePlaced(decal))decals.Add(decal,lastQuality,time);return true;
        }
        if(message is MyRenderMessageUpdateScreenDecal u){foreach(var p in u.Decals)if(decals.TryGetValue(p.ID,out var d)){d.Topo.MatrixCurrent=p.Transform;d.Topo.WorldPosition=p.Position;}return true;}
        if(message is MyRenderMessageRemoveDecal r){if(r.Immediately)decals.Remove(r.ID);else if(decals.TryGetValue(r.ID,out var d))decals.StartFade(d,time);return true;}
        if(message is MyRenderMessageClearScreenDecals){Clear();return true;}return false;
    }
    public void Observe(MyRenderMessageBase message)
    {
        ownersDirty=true;
        if(message is MyRenderMessageRemoveRenderObject r)RemoveParent(r.ID);
        if(message is MyRenderMessageSetCharacterTransforms t){foreach(var b in t.BoneDecalUpdates)if(decals.TryGetValue(b.DecalID,out var d)){Matrix skin=default;for(int i=0;i<4;++i){float w=d.Topo.BoneWeights[i];if(w==0)break;skin+=scene.GetDecalBone(t.CharacterID,d.Topo.BoneIndices[i],t.BoneAbsoluteTransforms)*w;}d.Topo.MatrixCurrent=d.Topo.MatrixBinding*skin;}}
        if(message is MyRenderMessageUpdateRenderCubeInstanceBuffer c){foreach(var update in c.DecalsData)if(update.InstanceIndex>=0&&update.InstanceIndex<c.InstanceData.Count&&decals.TryGetValue(update.DecalId,out var d)){var cube=c.InstanceData[update.InstanceIndex];if(!cube.EnableSkinning)continue;Matrix deform=cube.ConstructDeformedCubeInstanceMatrix(ref d.Topo.BoneIndices,ref d.Topo.BoneWeights,out Matrix local);d.Topo.MatrixCurrent=d.Topo.MatrixBinding*Matrix.Invert(local)*deform;}}
    }
    // Its own method: the filter captures the removed id, and the compiler allocated that closure at the top of Observe,
    // which runs for every render message.
    void RemoveParent(uint parent){foreach(uint id in decals.Values.Where(d=>d.Parents.Contains(parent)).Select(d=>d.Id).ToArray())decals.Remove(id);}
    public void Draw(Vector3D camera,double now,long gameplayFrame,int quality)
    {
        time=now;int q=quality;float factor=QualityFactor(q);lastCamera=camera;hasCamera=true;lastQuality=q;lastFactor=factor;
        drawScratch.Clear();decals.Snapshot(drawScratch);
        foreach(var d in drawScratch)
        {
            if(d.Expiry<=gameplayFrame&&!d.Fading)d.Fade=time+DecalQueue<Decal>.FadeSeconds;if(d.Fade<=time){decals.Remove(d);continue;}
            if(d.Flags.HasFlag(MyDecalFlags.Closed))continue;
            MatrixD world=d.Topo.MatrixCurrent;if(d.Flags.HasFlag(MyDecalFlags.World))world.Translation=d.Topo.WorldPosition;else{var parent=MyIDTracker<MyActor>.FindByID(d.Parents[0]);if(parent==null){decals.Remove(d);continue;}if(!VulkanScene.IsVisible(parent)){if(!d.Flags.HasFlag(MyDecalFlags.IgnoreOffScreenDeletion)&&time-d.LastSeen>40)decals.Remove(d);continue;}world*=parent.WorldMatrix;}
            double distance=Vector3D.DistanceSquared(world.Translation,camera);
            if(distance>d.Distance*factor){if(!d.Flags.HasFlag(MyDecalFlags.IgnoreOffScreenDeletion)&&time-d.LastSeen>40)decals.Remove(d);continue;}
            // DX11 moves every decal it draws to the back, so the queue front is the least recently drawn.
            d.LastSeen=time;decals.MoveToBack(d);
            if(!materials.TryGetValue(d.Material??string.Empty,out var list)||d.Index<0||d.Index>=list.Length)continue;var material=list[d.Index];uint role=!string.IsNullOrEmpty(material.ColorMetalTexture)?1u:0u;if(!string.IsNullOrEmpty(material.NormalmapTexture))role|=2;if(!string.IsNullOrEmpty(material.ExtensionsTexture)&&role==3)role|=4;if(d.Flags.HasFlag(MyDecalFlags.Transparent))role=8;if(role==0)continue;
            world.Translation-=camera;var data=new byte[128];
            float fade=(float)Math.Min(1,(d.Fade-time)/6)*(1-MathHelper.Clamp((float)(distance/(d.Distance*factor*.9)),0,1));WriteConstants(data,world,fade);
            packets.Add(new NativeDecalDraw{Size=176,Role=role,Constants=data,Alpha=scene.TextureCache.GetTexture(material.AlphamaskTexture,false),Color=scene.TextureCache.GetTexture(material.ColorMetalTexture),Normal=scene.TextureCache.GetTexture(material.NormalmapTexture,false),Extensions=scene.TextureCache.GetTexture(material.ExtensionsTexture,true)});Submitted++;
        }
        ownersDirty=true;
    }
    // Same bytes the per-decal closure and temporary float arrays wrote: transposed world rows at 0, fade at 48, the
    // inverse world matrix row-major at 64.
    readonly List<Decal> drawScratch=new();
    static unsafe void WriteConstants(byte[] data,in MatrixD world,float fade)
    {
        MatrixD inverse=MatrixD.Invert(world);
        fixed(byte* bytes=data){float* f=(float*)bytes;
            f[0]=(float)world.M11;f[1]=(float)world.M21;f[2]=(float)world.M31;f[3]=(float)world.M41;
            f[4]=(float)world.M12;f[5]=(float)world.M22;f[6]=(float)world.M32;f[7]=(float)world.M42;
            f[8]=(float)world.M13;f[9]=(float)world.M23;f[10]=(float)world.M33;f[11]=(float)world.M43;
            f[12]=fade;
            f[16]=(float)inverse.M11;f[17]=(float)inverse.M12;f[18]=(float)inverse.M13;f[19]=(float)inverse.M14;
            f[20]=(float)inverse.M21;f[21]=(float)inverse.M22;f[22]=(float)inverse.M23;f[23]=(float)inverse.M24;
            f[24]=(float)inverse.M31;f[25]=(float)inverse.M32;f[26]=(float)inverse.M33;f[27]=(float)inverse.M34;
            f[28]=(float)inverse.M41;f[29]=(float)inverse.M42;f[30]=(float)inverse.M43;f[31]=(float)inverse.M44;}
    }
    public void Clear(){decals.Clear();owners.Clear();ownersDirty=false;packets.Clear();latchedPackets.Clear();backend.DecalPackets.Clear();}
}
