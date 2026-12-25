using System;
using System.Collections.Generic;
namespace ClientPlugin.Rendering.Scene;
internal class DecalQueueEntry
{
    public uint Id;public bool Trail,IgnoresLimit;public double Fade=double.PositiveInfinity;internal LinkedListNode<DecalQueueEntry> Node;
    public bool Fading=>!double.IsPositiveInfinity(Fade);
}
// The decal residency rules of DX11's VRageRender.MyScreenDecals, kept free of game types so tests can run them.
// Two queues, ordinary and trail. A drawn decal and a decal that starts fading move to the back, so the front is the
// decal drawn least recently. Adding a decal to a queue above its limit fades the frontmost decal that is not already
// fading and does not ignore the limit: one per add. Nothing is refused; decals that ignore the limit are never trimmed.
internal sealed class DecalQueue<T> where T:DecalQueueEntry
{
    public const double FadeSeconds=6;
    public static readonly int[] DefaultOrdinaryLimits={512,1024,4096},DefaultTrailLimits={1024,2048,8192};
    readonly LinkedList<DecalQueueEntry> ordinary=new(),trails=new();readonly Dictionary<uint,T> ids=new();
    int[] ordinaryLimits=(int[])DefaultOrdinaryLimits.Clone(),trailLimits=(int[])DefaultTrailLimits.Clone();
    public int Count=>ids.Count;public int OrdinaryCount=>ordinary.Count;public int TrailCount=>trails.Count;
    public IEnumerable<T> Values=>ids.Values;
    public bool TryGetValue(uint id,out T entry)=>ids.TryGetValue(id,out entry);
    // MyScreenDecals.SetDecalGlobals: both arrays or neither, three entries each.
    public void SetLimits(int[] ordinaryQueue,int[] trailQueue){if(ordinaryQueue?.Length==3&&trailQueue?.Length==3){ordinaryLimits=(int[])ordinaryQueue.Clone();trailLimits=(int[])trailQueue.Clone();}}
    // MyScreenDecals.UpdateDecalsQuality: NORMAL is 1, HIGH and EXTREME share 2, LOW and anything else is 0.
    public static int QualityIndex(int quality)=>quality==1?1:quality==2||quality==3?2:0;
    public int Limit(bool trail,int quality)=>(trail?trailLimits:ordinaryLimits)[QualityIndex(quality)];
    public void Add(T entry,int quality,double now)
    {
        if(ids.TryGetValue(entry.Id,out var previous))Remove(previous);
        var list=QueueOf(entry);
        // DX11 counts every decal in the queue, fading or not, against the limit.
        if(list.Count>Limit(entry.Trail,quality)){for(var node=list.First;node!=null;node=node.Next){var candidate=node.Value;if(!candidate.Fading&&!candidate.IgnoresLimit){StartFade(candidate,now);break;}}}
        entry.Node=list.AddLast(entry);ids[entry.Id]=entry;
    }
    // MyScreenDecals.MarkForRemove: start a 6-second fade and move to the back. A decal already fading is left alone.
    public void StartFade(DecalQueueEntry entry,double now){if(entry.Fading||entry.Node?.List==null)return;entry.Fade=now+FadeSeconds;MoveToBack(entry);}
    public void MoveToBack(DecalQueueEntry entry){var list=entry.Node?.List;if(list==null||list.Last==entry.Node)return;list.Remove(entry.Node);list.AddLast(entry.Node);}
    public bool Remove(uint id)=>ids.TryGetValue(id,out var entry)&&Remove(entry);
    public bool Remove(T entry){if(!ids.TryGetValue(entry.Id,out var current)||!ReferenceEquals(current,entry))return false;ids.Remove(entry.Id);entry.Node?.List?.Remove(entry.Node);return true;}
    // Ordinary decals first, then trails, each from the front: DX11's iteration order.
    public void Snapshot(List<T> into){foreach(var e in ordinary)into.Add((T)e);foreach(var e in trails)into.Add((T)e);}
    public void Clear(){ids.Clear();ordinary.Clear();trails.Clear();}
    LinkedList<DecalQueueEntry> QueueOf(T entry)=>entry.Trail?trails:ordinary;
}
