using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using ClientPlugin.Rendering;
using Sandbox.Game.World;
using VRageMath;

namespace CreativeFixtureHarness;

public sealed partial class Plugin
{
    /// <summary>
    /// Traces a grid of camera rays against the captured ray scene on the CPU and writes what each meets first, so a
    /// view that stays native can be told apart: rock in front (R facing the camera, r its back), blocks (b), nothing (.).
    /// </summary>
    void ProbeSertRays(string view)
    {
        object[] frame=null;string error=null;
        // The capture normally runs in the launch stage; from here it can meet a scene change and is simply repeated.
        for(int attempt=0;attempt<20&&frame==null;attempt++)try{frame=GuestBridge.CaptureRayScene();}catch(Exception e){error=e.ToString();}
        if(frame==null){File.WriteAllText(Path.Combine(reports,"rays-"+view+".txt"),"capture failed: "+error);return;}
        var meshes=(object[][])frame[0];var rows=(object[][])frame[1];var center=(double[])frame[5];
        var camera=MySector.MainCamera;var world=camera.WorldMatrix;var offset=(Vector3)(world.Translation-new Vector3D(center[0],center[1],center[2]));
        const int W=96,H=40;var map=new char[W*H];var notes=new string[W*H];float half=(float)Math.Tan(camera.FovWithZoom/2),aspect=camera.Viewport.Width/camera.Viewport.Height;
        Parallel.For(0,W*H,new ParallelOptions{MaxDegreeOfParallelism=6},i=>
        {
            float x=((i%W+.5f)/W*2-1)*half*aspect,y=(1-(i/W+.5f)/H*2)*half;
            var direction=(Vector3)Vector3D.Normalize(world.Forward+world.Right*x+world.Up*y);var ray=new Ray(offset,direction);
            float best=256,block=256;map[i]='.';
            foreach(var row in rows)
            {
                int index=(int)row[1];if(index<0)continue;var b=(float[])row[4];float? enter=new BoundingBox(new Vector3(b[0],b[1],b[2]),new Vector3(b[3],b[4],b[5])).Intersects(ray);if(enter==null||enter>best&&enter>block)continue;
                var mesh=meshes[index];bool rock=(bool)mesh[4];var vertices=(float[])mesh[1];var indices=(int[])mesh[2];var m=(float[])row[2];
                var matrix=new Matrix(m[0],m[1],m[2],m[3],m[4],m[5],m[6],m[7],m[8],m[9],m[10],m[11],m[12],m[13],m[14],m[15]);var inverse=Matrix.Invert(matrix);
                Vector3 o=Vector3.Transform(offset,inverse),d=Vector3.TransformNormal(direction,inverse);
                for(int t=0;t+2<indices.Length;t+=3)
                {
                    int a=indices[t]*16,p=indices[t+1]*16,q=indices[t+2]*16;Vector3 v=new Vector3(vertices[a],vertices[a+1],vertices[a+2]),e=new Vector3(vertices[p],vertices[p+1],vertices[p+2])-v,f=new Vector3(vertices[q],vertices[q+1],vertices[q+2])-v;
                    var c=Vector3.Cross(d,f);float det=Vector3.Dot(e,c);if(Math.Abs(det)<1e-12f)continue;var s=o-v;float u=Vector3.Dot(s,c)/det;if(u<0||u>1)continue;
                    var k=Vector3.Cross(s,e);float w=Vector3.Dot(d,k)/det;if(w<0||u+w>1)continue;float distance=Vector3.Dot(f,k)/det;if(distance<.02f)continue;
                    if(!rock){block=Math.Min(block,distance);if(distance<best){best=distance;map[i]='b';notes[i]=null;}continue;}
                    if(distance>=best)continue;best=distance;bool front=Vector3.Dot(d,new Vector3(vertices[a+3],vertices[a+4],vertices[a+5]))<0;map[i]=front?'R':'r';
                    notes[i]=$"{(front?"front":"back")} winding {(det>0?"+":"-")} actor {row[0]} scale {matrix.Right.Length():0}";
                }
            }
            if(notes[i]!=null)notes[i]+=$" at {(best<1?"<1":best<5?"1-5":best<30?"5-30":">30")} m, {(block<256?"block behind":"nothing behind")}";
        });
        var text=new StringBuilder().AppendLine($"camera {offset} from the capture; rows {rows.Length}, rock {rows.Count(r=>(int)r[1]>=0&&(bool)meshes[(int)r[1]][4])}");
        for(int y=0;y<H;y++)text.AppendLine(new string(map,y*W,W));
        foreach(var group in notes.Where(n=>n!=null).GroupBy(n=>n).OrderByDescending(g=>g.Count()))text.AppendLine($"{group.Count()} {group.Key}");
        File.WriteAllText(Path.Combine(reports,"rays-"+view+".txt"),text.ToString());
    }
}
