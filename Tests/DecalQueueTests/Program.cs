using ClientPlugin.Rendering.Scene;

// DecalQueue must keep DX11's MyScreenDecals residency: per-quality limits, one fade per add past the limit, least
// recently drawn first, limit-ignoring decals untouched, and no refusal at any count.
int checks=0;void Check(bool yes,string text){if(!yes)throw new Exception(text);checks++;Console.WriteLine("PASS "+text);}
Entry Make(uint id,bool trail=false,bool ignores=false)=>new Entry{Id=id,Trail=trail,IgnoresLimit=ignores};

{var q=new DecalQueue<Entry>();
 Check(new[]{0,1,2,3}.Select(x=>q.Limit(false,x)).SequenceEqual(new[]{512,1024,4096,4096}),"default ordinary limits by quality LOW/NORMAL/HIGH/EXTREME are 512/1024/4096/4096");
 Check(new[]{0,1,2,3}.Select(x=>q.Limit(true,x)).SequenceEqual(new[]{1024,2048,8192,8192}),"default trail limits by quality are 1024/2048/8192/8192");
 Check(q.Limit(false,-1)==512&&q.Limit(false,7)==512,"unknown quality uses the LOW limit, as DX11's default case");
 q.SetLimits(new[]{1,2,3},null);Check(q.Limit(false,2)==4096,"globals without both arrays are ignored");
 q.SetLimits(new[]{1,2},new[]{4,5});Check(q.Limit(false,2)==4096,"globals with the wrong length are ignored");
 var given=new[]{10,20,30};q.SetLimits(given,new[]{40,50,60});given[2]=99;Check(q.Limit(false,3)==30&&q.Limit(true,1)==50,"globals with three entries each are copied and used");}

foreach(int quality in new[]{0,1,2,3})
{
    var q=new DecalQueue<Entry>();int limit=q.Limit(false,quality),count=40000;
    for(uint i=0;i<count;i++)q.Add(Make(i),quality,0);
    var live=q.Values.Where(e=>!e.Fading).Select(e=>e.Id).OrderBy(x=>x).ToArray();
    Check(q.Count==count,$"quality {quality}: 40,000 creates are all accepted, none refused");
    Check(live.Length==limit+1&&live[0]==count-limit-1,$"quality {quality}: {limit + 1} newest decals stay live and every older one fades, as DX11");
}

{var q=new DecalQueue<Entry>();q.SetLimits(new[]{3,3,3},new[]{2,2,2});
 for(uint i=0;i<4;i++)q.Add(Make(i),2,0);
 q.MoveToBack(q.TryGetValue(0,out var first)?first:null);
 q.Add(Make(10),2,1);
 Check(q.TryGetValue(1,out var e1)&&e1.Fading&&!first.Fading,"a drawn decal moves to the back, so the least recently drawn one fades first");
 Check(e1.Fade==1+DecalQueue<Entry>.FadeSeconds,"the trimmed decal fades over six seconds");
 q.StartFade(e1,5);Check(e1.Fade==7,"a decal already fading keeps its fade time");
 for(uint i=20;i<24;i++)q.Add(Make(i,trail:true),2,1);
 Check(q.Values.Count(e=>!e.Trail&&e.Fading)==1&&q.TryGetValue(20,out var t20)&&t20.Fading&&q.Values.Count(e=>e.Trail&&e.Fading)==1,"trails have their own queue and limit");
 var order=new List<Entry>();q.Snapshot(order);
 Check(order.TakeWhile(e=>!e.Trail).Count()==q.OrdinaryCount&&order.Skip(q.OrdinaryCount).All(e=>e.Trail),"iteration visits ordinary decals, then trails");}

{var q=new DecalQueue<Entry>();q.SetLimits(new[]{2,2,2},new[]{2,2,2});
 for(uint i=0;i<100;i++)q.Add(Make(i,ignores:true),2,0);
 Check(q.Count==100&&q.Values.All(e=>!e.Fading),"decals that ignore the limit are never trimmed and never refused");
 q.Add(Make(500),2,0);q.Add(Make(501),2,0);q.Add(Make(502),2,0);
 Check(q.TryGetValue(500,out var e)&&e.Fading,"past the limit the oldest decal that does not ignore it fades");}

{var q=new DecalQueue<Entry>();var old=Make(7);q.Add(old,2,0);var replacement=Make(7);q.Add(replacement,2,0);
 Check(q.Count==1&&q.OrdinaryCount==1&&q.TryGetValue(7,out var current)&&ReferenceEquals(current,replacement),"a create with an existing id replaces the decal");
 Check(!q.Remove(old)&&q.Count==1,"removing a replaced decal leaves its replacement");
 Check(q.Remove(7)&&q.Count==0&&q.OrdinaryCount==0,"remove by id unlinks the decal from its queue");}

Console.WriteLine($"{checks} checks passed");
sealed class Entry:DecalQueueEntry{}
