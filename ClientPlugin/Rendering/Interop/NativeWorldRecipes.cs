using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
namespace ClientPlugin.Rendering.Interop;
public sealed partial class NativeBackend
{
    public bool WorldRecipesEnabled {get;set;}=Environment.GetEnvironmentVariable("SE_VULKAN_WORLD_RECIPES")!="0";
    public sealed class WorldRecipe
    {
        internal NativeBackend Owner;internal bool Alive;internal ulong Handle;internal RecipeKey Key;
        public ulong NativeHandle=>Handle;
    }
    internal struct RecipeKey:IEquatable<RecipeKey>
    {
        public uint Pipeline,Bytes;public ulong Mesh,Color,Normal,Extensions,Alpha;
        public bool Equals(RecipeKey b)=>Pipeline==b.Pipeline&&Bytes==b.Bytes&&Mesh==b.Mesh&&Color==b.Color&&Normal==b.Normal&&Extensions==b.Extensions&&Alpha==b.Alpha;
        public override bool Equals(object obj)=>obj is RecipeKey key&&Equals(key);
        public override int GetHashCode(){unchecked{int h=(int)Pipeline*397^(int)Bytes;h=h*397^Mesh.GetHashCode();h=h*397^Color.GetHashCode();h=h*397^Normal.GetHashCode();h=h*397^Extensions.GetHashCode();h=h*397^Alpha.GetHashCode();return h;}}
    }
    [StructLayout(LayoutKind.Sequential,Pack=8)] private struct RecipeDefinition{public uint Size,Pipeline,Bytes,Reserved;public ulong Mesh,Color,Normal,Extensions,Alpha;}
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int RegisterRecipeFn(IntPtr context,ref RecipeDefinition recipe,out ulong handle);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int QueueRecipesFn(IntPtr context,byte[] frame,uint bytes,float[] projection,float[] inverse,IntPtr draws,uint count,IntPtr objects,uint objectBytes,IntPtr instances,uint instanceBytes);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int RecipeStatsFn(IntPtr context,ref NativeRecipeStats stats);
    private RegisterRecipeFn registerRecipe;private QueueRecipesFn queueRecipes;private RecipeStatsFn recipeStatsGet;
    private readonly Dictionary<RecipeKey,WorldRecipe> worldRecipes=new();
    // Recipe keys by mesh, so a world-mesh removal touches only its own recipes. Scanning every
    // recipe per removal cost ~118 us at 10-15k recipes; a fast planet flight removes ~80k meshes.
    private readonly Dictionary<ulong,List<RecipeKey>> worldRecipesByMesh=new();
    private NativeRecipeDraw[] recipeScratch=Array.Empty<NativeRecipeDraw>();
    public WorldRecipe EnsureWorldRecipe(ref WorldRecipe hint,uint pipeline,ulong mesh,ulong color,ulong normal,ulong extensions,ulong alpha,int bytes)
    {
        var key=new RecipeKey{Pipeline=pipeline,Bytes=checked((uint)bytes),Mesh=mesh,Color=color,Normal=normal,Extensions=extensions,Alpha=alpha};
        if(hint!=null&&hint.Alive&&ReferenceEquals(hint.Owner,this)&&hint.Key.Equals(key))return hint;
        // Forked producers (voxel emit-ahead) may resolve recipes while the render thread traverses actors.
        lock(worldRecipes){
        if(worldRecipes.TryGetValue(key,out hint)&&hint.Alive)return hint;
        if(registerRecipe==null)registerRecipe=(RegisterRecipeFn)Marshal.GetDelegateForFunctionPointer(GetSymbol("sevk_register_world_recipe"),typeof(RegisterRecipeFn));
        var definition=new RecipeDefinition{Size=56,Pipeline=pipeline,Bytes=key.Bytes,Mesh=mesh,Color=color,Normal=normal,Extensions=extensions,Alpha=alpha};
        Check(registerRecipe(context,ref definition,out ulong handle),context);
        bool known=worldRecipes.ContainsKey(key);hint=new WorldRecipe{Owner=this,Alive=true,Handle=handle,Key=key};worldRecipes[key]=hint;
        if(!known){if(!worldRecipesByMesh.TryGetValue(mesh,out var keys))worldRecipesByMesh.Add(mesh,keys=new List<RecipeKey>(2));keys.Add(key);}
        return hint;
        }
    }
    public struct WorldRecipeRequest {public uint Pipeline;public int Bytes;public ulong Mesh,Color,Normal,Extensions,Alpha;public WorldRecipe Hint;}
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int RegisterRecipesFn(IntPtr context,[In] RecipeDefinition[] recipes,uint count,[Out] ulong[] handles);
    private RegisterRecipesFn registerRecipes;private bool registerRecipesProbed;
    private RecipeDefinition[] batchDefinitions=new RecipeDefinition[64];private ulong[] batchHandles=new ulong[64];private RecipeKey[] batchKeys=new RecipeKey[64];
    private readonly Dictionary<RecipeKey,int> batchAt=new();private int[] batchSlot=new int[64];
    // EnsureWorldRecipe for many requests: the recipes not yet live register in one native call (each single
    // registration waited for the recording and the cell-emission job). results[i] answers requests[i].
    public void EnsureWorldRecipes(WorldRecipeRequest[] requests,int count,WorldRecipe[] results)
    {
        if(!registerRecipesProbed){registerRecipesProbed=true;try{registerRecipes=(RegisterRecipesFn)Marshal.GetDelegateForFunctionPointer(GetSymbol("sevk_register_world_recipes"),typeof(RegisterRecipesFn));}catch(EntryPointNotFoundException){}}
        if(registerRecipes==null){for(int i=0;i<count;i++){var h=requests[i].Hint;ref var q=ref requests[i];results[i]=EnsureWorldRecipe(ref h,q.Pipeline,q.Mesh,q.Color,q.Normal,q.Extensions,q.Alpha,q.Bytes);}return;}
        lock(worldRecipes){
            int n=0;batchAt.Clear();if(batchSlot.Length<count)Array.Resize(ref batchSlot,Math.Max(count,batchSlot.Length*2));
            for(int i=0;i<count;i++)
            {
                ref var q=ref requests[i];var key=new RecipeKey{Pipeline=q.Pipeline,Bytes=checked((uint)q.Bytes),Mesh=q.Mesh,Color=q.Color,Normal=q.Normal,Extensions=q.Extensions,Alpha=q.Alpha};
                var hint=q.Hint;batchSlot[i]=-1;
                if(hint!=null&&hint.Alive&&ReferenceEquals(hint.Owner,this)&&hint.Key.Equals(key)){results[i]=hint;continue;}
                if(worldRecipes.TryGetValue(key,out hint)&&hint.Alive){results[i]=hint;continue;}
                results[i]=null;
                if(!batchAt.TryGetValue(key,out int at)){at=n++;batchAt.Add(key,at);
                    if(batchDefinitions.Length<n){Array.Resize(ref batchDefinitions,n*2);Array.Resize(ref batchHandles,n*2);Array.Resize(ref batchKeys,n*2);}
                    batchKeys[at]=key;batchDefinitions[at]=new RecipeDefinition{Size=56,Pipeline=key.Pipeline,Bytes=key.Bytes,Mesh=key.Mesh,Color=key.Color,Normal=key.Normal,Extensions=key.Extensions,Alpha=key.Alpha};}
                batchSlot[i]=at;
            }
            if(n==0)return;
            Check(registerRecipes(context,batchDefinitions,(uint)n,batchHandles),context);
            var made=new WorldRecipe[n];
            for(int k=0;k<n;k++)
            {
                var key=batchKeys[k];bool known=worldRecipes.ContainsKey(key);var recipe=made[k]=new WorldRecipe{Owner=this,Alive=true,Handle=batchHandles[k],Key=key};worldRecipes[key]=recipe;
                if(!known){if(!worldRecipesByMesh.TryGetValue(key.Mesh,out var keys))worldRecipesByMesh.Add(key.Mesh,keys=new List<RecipeKey>(2));keys.Add(key);}
            }
            for(int i=0;i<count;i++)if(batchSlot[i]>=0)results[i]=made[batchSlot[i]];
        }
    }
    private WorldRecipe PacketRecipe(in WorldPacket packet){var recipe=packet.Recipe;return EnsureWorldRecipe(ref recipe,packet.Pipeline,packet.Mesh,packet.Color,packet.Normal,packet.Extensions,packet.Alpha,packet.Constants.Length);}
    // Advanced whenever handles may retire; native cell parts then recommit.
    public uint WorldRecipeRevision {get;private set;}
    // Advanced when the native context (and with it every recipe and resident cell) is created or destroyed.
    public uint ContextRevision {get;private set;}
    private void ResetWorldRecipes(){WorldRecipeRevision++;ContextRevision++;ResetNativeModels();lock(worldRecipes){foreach(var recipe in worldRecipes.Values)recipe.Alive=false;worldRecipes.Clear();worldRecipesByMesh.Clear();}}
    private void DropWorldRecipes(uint kind,ulong id){
        if(kind!=3)return;
        lock(worldRecipes){
            if(worldRecipes.Count==0)return;nativeModelResourceRevision++;
            if(!worldRecipesByMesh.TryGetValue(id,out var keys))return;worldRecipesByMesh.Remove(id);
            foreach(var key in keys)if(worldRecipes.TryGetValue(key,out var recipe)){recipe.Alive=false;worldRecipes.Remove(key);}
            if(keys.Count!=0)WorldRecipeRevision++;
        }
    }
    public NativeRecipeStats GetRecipeStats(){if(recipeStatsGet==null)recipeStatsGet=(RecipeStatsFn)Marshal.GetDelegateForFunctionPointer(GetSymbol("sevk_get_recipe_stats"),typeof(RecipeStatsFn));var stats=new NativeRecipeStats{Size=40,AbiVersion=AbiVersion};Check(recipeStatsGet(context,ref stats),context);return stats;}
}
[StructLayout(LayoutKind.Sequential,Pack=8)] internal struct NativeRecipeDraw {public ulong Recipe;public uint Count,Flags,Cascades,ObjectOffset,InstanceOffset,Reserved;public float OriginX,OriginY,OriginZ,Radius;}
[StructLayout(LayoutKind.Sequential,Pack=4)] public struct NativeRecipeStats {public uint Size,AbiVersion,Enabled,Draws,Registered,Revalidated,MaterialsReused,GeometryReused,Live,Retired;}
