using System;
using System.Collections.Generic;
using VRageMath;

namespace ClientPlugin.Rendering.Scene;

// MyLightsRendering.PostprocessCulling consumes an already ordered spatial
// query. Root lights keep that order; grouped overflow uses rounded actor
// distances and distance to the group's bounds. Keep the installed selection
// loop, including its strict group-fit comparison, separate from discovery.
internal static class StockLightSelection
{
    internal readonly struct Group
    {
        public readonly int Start,Count;
        public readonly float Distance;
        public Group(int start,int count,float distance){Start=start;Count=count;Distance=distance;}
    }
    readonly struct Row<T>
    {
        public readonly T Item;
        public readonly float Distance;
        public Row(T item,Func<T,float> distance){Item=item;Distance=MathHelper.RoundOn2(distance(item));}
    }
    static List<T> Items<T>(List<Row<T>> rows)=>rows.ConvertAll(row=>row.Item);
    // Within budget the candidates are returned as they are (no per-frame copy): callers only read the result, before
    // the next query clears the candidate list.
    public static List<T> Spots<T>(List<T> candidates,Func<T,float> distance)
    {
        if(candidates.Count<=32)return candidates;
        var rows=candidates.ConvertAll(item=>new Row<T>(item,distance));
        rows.Sort((a,b)=>a.Distance.CompareTo(b.Distance));
        rows.RemoveRange(32,rows.Count-32);return Items(rows);
    }
    public interface IShadowCaster
    {
        // MyLightComponent.ViewerDistanceSquared: camera to the light's bounds, 0 inside them.
        float ShadowDistance {get;}
        // This light's place in the last ranking, int.MaxValue when it got no shadow map.
        int LastSpotShadowIndex {get;set;}
    }
    // MyShadows.SetVisibleLights and PrepareSpotlights: the nearest lights get the shadow maps, and on equal distance the
    // light that had one keeps it. The query order must not decide: it changes as the view moves (incremental group
    // culling swaps entries, groups change between cached, incremental and tree results), so shadows would jump between
    // lights. Insertion sort: at most 32 lights, stable, no allocation. Ranks the lights in place.
    public static void RankShadowCasters<T>(List<T> casters,int limit) where T:class,IShadowCaster
    {
        for(int i=1;i<casters.Count;i++){
            var item=casters[i];float distance=item.ShadowDistance;int last=item.LastSpotShadowIndex,at=i;
            for(;at>0;at--){
                var other=casters[at-1];int order=other.ShadowDistance.CompareTo(distance);
                if(order<0||order==0&&other.LastSpotShadowIndex<=last)break;
                casters[at]=other;
            }
            casters[at]=item;
        }
        for(int i=0;i<casters.Count;i++)casters[i].LastSpotShadowIndex=i<limit?i:int.MaxValue;
    }
    public static List<T> Points<T>(List<T> candidates,List<Group> groups,int capacity,Func<T,float> distance)
    {
        if(capacity<=0)throw new ArgumentOutOfRangeException(nameof(capacity));
        if(candidates.Count<=capacity)return candidates;
        var rows=candidates.ConvertAll(item=>new Row<T>(item,distance));
        int roots=Math.Min(candidates.Count,Math.Min(capacity,groups.Count>0?groups[0].Start:candidates.Count));
        var selected=rows.GetRange(0,roots);
        if(roots<capacity){
            var orderedGroups=new List<Group>(groups);orderedGroups.Sort((a,b)=>a.Distance.CompareTo(b.Distance));
            float worst=float.MaxValue;
            foreach(var group in orderedGroups){
                int start=group.Start,count=Math.Min(candidates.Count-start,group.Count);
                if(start<0||count<=0||start+count>candidates.Count)continue;
                if(selected.Count+count<capacity){selected.AddRange(rows.GetRange(start,count));continue;}
                var range=rows.GetRange(start,count);bool changed=false;
                foreach(var row in range)if(worst>row.Distance){changed=true;selected.Add(row);}
                if(changed){
                    range.Clear();range.AddRange(selected);selected.Clear();count=range.Count;
                    range.Sort((a,b)=>a.Distance.CompareTo(b.Distance));
                    int remove=Math.Min(count,selected.Count+count-capacity);start=count-remove;
                    if(start>0&&remove>0&&start+remove<=range.Count)range.RemoveRange(start,remove);
                    if(range.Count>0)selected.AddRange(range);
                    if(selected.Count!=0)worst=selected[selected.Count-1].Distance;
                }
            }
        }
        return Items(selected);
    }
}
