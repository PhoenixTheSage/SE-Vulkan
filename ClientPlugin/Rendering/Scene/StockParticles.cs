using System;
using System.Reflection;
using System.Collections.Concurrent;
using System.Linq.Expressions;
using VRage;
using VRage.Render.Particles;
using VRage.Render.Scene;
using VRageMath;
using VRageRender;
using VRageRender.Messages;
namespace ClientPlugin.Rendering.Scene;
internal static class StockParticles
{
    internal static readonly Assembly Assembly=System.Reflection.Assembly.Load("VRage.Render11");
    internal static Type Type(string name)=>Assembly.GetType(name,true);
    internal static readonly Type Emitters=Type("VRageRender.MyGPUEmitters"),Render=Type("VRageRender.MyRender11"),Common=Type("VRageRender.MyCommon"),Managers=Type("VRage.Render11.Common.MyManagers"),Light=Type("VRage.Render11.Particles.MyParticleLight");
    internal static object Get(object target,string name)=>MemberGet(target.GetType(),target,name);
    internal static object StaticGet(Type type,string name)=>MemberGet(type,null,name);
    private static readonly ConcurrentDictionary<(Type,string,bool),MemberInfo> members=new ConcurrentDictionary<(Type,string,bool),MemberInfo>();
    private static readonly ConcurrentDictionary<(Type,string,bool),MethodInfo> methods=new ConcurrentDictionary<(Type,string,bool),MethodInfo>();
    // Static factories read the key: a capturing lambda allocated a closure on every lookup, cached or not (about
    // 140 MB over a 1500 m/s planet leg, from the per-light particle wrappers).
    private static MemberInfo Member(Type type,string name,bool isStatic)=>members.GetOrAdd((type,name,isStatic),static key=>{var (type,name,isStatic)=key;var flags=BindingFlags.Public|BindingFlags.NonPublic|(isStatic?BindingFlags.Static:BindingFlags.Instance);return (MemberInfo)type.GetField(name,flags)??type.GetProperty(name,flags)??throw new MissingMemberException(type.FullName,name);});
    private static object MemberGet(Type type,object target,string name){var m=Member(type,name,target==null);return m is FieldInfo f?f.GetValue(target):((PropertyInfo)m).GetValue(target,null);}
    internal static void Set(object target,string name,object value)=>MemberSet(target.GetType(),target,name,value);
    internal static void StaticSet(Type type,string name,object value)=>MemberSet(type,null,name,value);
    private static void MemberSet(Type type,object target,string name,object value){var m=Member(type,name,target==null);if(m is FieldInfo f)f.SetValue(target,value);else ((PropertyInfo)m).SetValue(target,value,null);}
    internal static object Call(object target,string name,params object[] args)=>Invoke(target.GetType(),target,name,args);
    internal static object StaticCall(Type type,string name,params object[] args)=>Invoke(type,null,name,args);
    private static object Invoke(Type type,object target,string name,object[] args){try{return methods.GetOrAdd((type,name,target==null),static key=>{var (type,name,isStatic)=key;return type.GetMethod(name,BindingFlags.Public|BindingFlags.NonPublic|(isStatic?BindingFlags.Static:BindingFlags.Instance))??throw new MissingMethodException(type.FullName,name);}).Invoke(target,args);}catch(TargetInvocationException e){throw e.InnerException??e;}}
    internal static object Manager=>StaticGet(Managers,"ParticleEffectsManager");
    // Typed accessors for the per-light update: compiled once per member, they read and write without boxing. Through
    // FieldInfo every float, vector, matrix and the 264-byte light data struct boxed on each access, several times
    // per light per frame (about 60 KB a frame in particle updates). SE_VULKAN_PARTICLE_TYPED_ACCESS=0 uses reflection.
    static readonly bool TypedAccess=Environment.GetEnvironmentVariable("SE_VULKAN_PARTICLE_TYPED_ACCESS")!="0";
    internal static T GetAs<T>(object target,string name)=>TypedAccess?Typed<T>.Getter(target.GetType(),name)(target):(T)Get(target,name);
    internal static void SetAs<T>(object target,string name,T value){if(TypedAccess)Typed<T>.Setter(target.GetType(),name)(target,value);else Set(target,name,value);}
    internal static T CallAs<T>(object target,string name)=>TypedAccess?Typed<T>.Caller(target.GetType(),name)(target):(T)Call(target,name);
    // The per-frame particle draw's static writes and one-argument calls, compiled like the typed accessors: through
    // reflection the 384-byte render settings, the frame delta and their argument arrays were boxed every frame.
    internal static void StaticSetAs<T>(Type type,string name,T value){if(TypedAccess)TypedStatic<T>.Setter(type,name)(value);else StaticSet(type,name,value);}
    internal static void StaticCallWith<T>(Type type,string name,T argument){if(TypedAccess)TypedStatic<T>.Caller(type,name)(argument);else StaticCall(type,name,argument);}
    static class TypedStatic<T>
    {
        static readonly ConcurrentDictionary<(Type,string),Action<T>> setters=new ConcurrentDictionary<(Type,string),Action<T>>(),callers=new ConcurrentDictionary<(Type,string),Action<T>>();
        public static Action<T> Setter(Type type,string name)=>setters.GetOrAdd((type,name),static key=>{
            var value=Expression.Parameter(typeof(T));var access=Expression.MakeMemberAccess(null,Member(key.Item1,key.Item2,true));
            return Expression.Lambda<Action<T>>(Expression.Assign(access,Typed<T>.As(value,access.Type)),value).Compile();});
        public static Action<T> Caller(Type type,string name)=>callers.GetOrAdd((type,name),static key=>{
            var value=Expression.Parameter(typeof(T));var method=key.Item1.GetMethod(key.Item2,BindingFlags.Public|BindingFlags.NonPublic|BindingFlags.Static,null,new[]{typeof(T)},null)??throw new MissingMethodException(key.Item1.FullName,key.Item2);
            return Expression.Lambda<Action<T>>(Expression.Call(method,value),value).Compile();});
    }
    static class Typed<T>
    {
        static readonly ConcurrentDictionary<(Type,string),Func<object,T>> getters=new ConcurrentDictionary<(Type,string),Func<object,T>>(),callers=new ConcurrentDictionary<(Type,string),Func<object,T>>();
        static readonly ConcurrentDictionary<(Type,string),Action<object,T>> setters=new ConcurrentDictionary<(Type,string),Action<object,T>>();
        internal static Expression As(Expression value,Type type)=>value.Type==type?value:Expression.Convert(value,type);
        public static Func<object,T> Getter(Type type,string name)=>getters.GetOrAdd((type,name),static key=>{
            var target=Expression.Parameter(typeof(object));var member=Member(key.Item1,key.Item2,false);
            return Expression.Lambda<Func<object,T>>(As(Expression.MakeMemberAccess(Expression.Convert(target,key.Item1),member),typeof(T)),target).Compile();});
        public static Action<object,T> Setter(Type type,string name)=>setters.GetOrAdd((type,name),static key=>{
            var target=Expression.Parameter(typeof(object));var value=Expression.Parameter(typeof(T));var access=Expression.MakeMemberAccess(Expression.Convert(target,key.Item1),Member(key.Item1,key.Item2,false));
            return Expression.Lambda<Action<object,T>>(Expression.Assign(access,As(value,access.Type)),target,value).Compile();});
        public static Func<object,T> Caller(Type type,string name)=>callers.GetOrAdd((type,name),static key=>{
            var target=Expression.Parameter(typeof(object));var method=key.Item1.GetMethod(key.Item2,BindingFlags.Public|BindingFlags.NonPublic|BindingFlags.Instance,null,System.Type.EmptyTypes,null)??throw new MissingMethodException(key.Item1.FullName,key.Item2);
            return Expression.Lambda<Func<object,T>>(As(Expression.Call(Expression.Convert(target,key.Item1),method),typeof(T)),target).Compile();});
    }
}
internal sealed class StockEffect
{
    // Wrappers live for one light update, during which the effect does not change: each reflected read is
    // taken once (every read used to box through reflection, several times per light per frame).
    private readonly object value;internal StockEffect(object value){this.value=value;}
    // One wrapper per stock effect, its reads cleared at each light update (a new wrapper per light per frame before).
    static readonly System.Runtime.CompilerServices.ConditionalWeakTable<object,StockEffect> wrappers=new System.Runtime.CompilerServices.ConditionalWeakTable<object,StockEffect>();
    internal static StockEffect For(object value){var effect=wrappers.GetValue(value,static key=>new StockEffect(key));effect.elapsed=effect.loop=effect.scale=effect.multiplier=null;effect.stopped=null;effect.parent=null;effect.world=null;effect.gravity=null;return effect;}
    float? elapsed,loop,scale,multiplier;bool? stopped;uint? parent;MatrixD? world;Vector3? gravity;
    public float GetElapsedTime()=>elapsed??=StockParticles.CallAs<float>(value,"GetElapsedTime");public float GetLoopTime()=>loop??=StockParticles.CallAs<float>(value,"GetLoopTime");public float GetScale()=>scale??=StockParticles.CallAs<float>(value,"GetScale");
    public float UserBirthMultiplier=>multiplier??=StockParticles.GetAs<float>(value,"UserBirthMultiplier");public bool IsStopped=>stopped??=StockParticles.GetAs<bool>(value,"IsStopped");public uint ParentID=>parent??=StockParticles.GetAs<uint>(value,"ParentID");public MatrixD WorldMatrix=>world??=StockParticles.GetAs<MatrixD>(value,"WorldMatrix");public Vector3 Gravity=>gravity??=StockParticles.GetAs<Vector3>(value,"Gravity");
}
internal sealed class StockLight
{
    private readonly object value;internal StockLight(object value){this.value=value;}
    static readonly System.Runtime.CompilerServices.ConditionalWeakTable<object,StockLight> wrappers=new System.Runtime.CompilerServices.ConditionalWeakTable<object,StockLight>();
    // Reused per stock light: an update reads through it once, so its cached data and effect are cleared on each use.
    internal static StockLight For(object value){var light=wrappers.GetValue(value,static key=>new StockLight(key));light.data=null;light.effect=null;return light;}
    private T G<T>(string n)=>StockParticles.GetAs<T>(value,n);private void S<T>(string n,T v)=>StockParticles.SetAs(value,n,v);
    MyParticleLightData? data;StockEffect effect;
    public MyParticleLightData m_data=>data??=G<MyParticleLightData>("m_data");public StockEffect m_effect=>effect??=StockEffect.For(StockParticles.GetAs<object>(value,"m_effect"));
    public MyActor m_light{get=>G<MyActor>("m_light");set=>S("m_light",value);}public bool Enabled=>G<bool>("Enabled");public string Name=>G<string>("Name");
public Vector3D m_position{get=>G<Vector3D>("m_position");set=>S("m_position",value);}
public Vector4 m_color{get=>G<Vector4>("m_color");set=>S("m_color",value);}
public float m_range{get=>G<float>("m_range");set=>S("m_range",value);}
public float m_intensity{get=>G<float>("m_intensity");set=>S("m_intensity",value);}
public float m_falloff{get=>G<float>("m_falloff");set=>S("m_falloff",value);}
public Vector3 m_localPositionVarRnd{get=>G<Vector3>("m_localPositionVarRnd");set=>S("m_localPositionVarRnd",value);}
public float m_colorVarRnd{get=>G<float>("m_colorVarRnd");set=>S("m_colorVarRnd",value);}
public float m_lastVarianceTime{get=>G<float>("m_lastVarianceTime");set=>S("m_lastVarianceTime",value);}
public float m_rangeVarRnd{get=>G<float>("m_rangeVarRnd");set=>S("m_rangeVarRnd",value);}
public float m_intensityRnd{get=>G<float>("m_intensityRnd");set=>S("m_intensityRnd",value);}
public uint m_parentID{get=>G<uint>("m_parentID");set=>S("m_parentID",value);}
public UpdateRenderLightData m_renderLightData{get=>G<UpdateRenderLightData>("m_renderLightData");set=>S("m_renderLightData",value);}
}
