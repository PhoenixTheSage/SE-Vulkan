using ClientPlugin.Rendering.Scene;
using VRageMath;
using VRageRender.Messages;

partial class Program
{
    // Live crash "invalid resident pose bounds": the first third-person camera in a cockpit is not a number for one
    // frame, and MyRenderComponentPlanet.Draw makes an object matrix with a NaN scale and a valid translation from it.
    static void NonfiniteInputChecks(VulkanScene scene,Func<byte[]> frame,Action<bool,string> check)
    {
        void World(uint id,MatrixD matrix)=>scene.Process(new MyRenderMessageUpdateRenderObject{ID=id,Data=new MyRenderObjectUpdateData{HasWorldMatrix=true,WorldMatrix=matrix}});
        void Local(uint id,Matrix matrix)=>scene.Process(new MyRenderMessageUpdateRenderObject{ID=id,Data=new MyRenderObjectUpdateData{HasLocalMatrix=true,LocalMatrix=matrix}});
        void Bounds(uint id,BoundingBox box)=>scene.Process(new MyRenderMessageUpdateRenderObject{ID=id,Data=new MyRenderObjectUpdateData{HasLocalAABB=true,LocalAABB=box}});
        void Same(byte[] expected,string name)
        {
            string failure=null;bool equal=false;
            try{equal=frame().SequenceEqual(expected)&&frame().SequenceEqual(expected);}catch(Exception e){failure=e.Message;}
            check(failure==null&&equal,name+(failure==null?"":" ("+failure+")"));
        }
        var baseline=frame();
        var scaled=MatrixD.CreateScale(double.NaN);scaled.Translation=new Vector3D(.5,.5,.5);
        World(100,scaled);Same(baseline,"root with a NaN scale keeps its last valid place");
        World(100,MatrixD.CreateTranslation(double.PositiveInfinity,0,0));Same(baseline,"root at infinity keeps its last valid place");
        Local(200,Matrix.CreateScale(float.NaN));Same(baseline,"child with a NaN local matrix keeps its last valid place");
        Bounds(200,new BoundingBox(new Vector3(float.NaN),new Vector3(float.NaN)));Same(baseline,"NaN bounds are ignored");
        scene.Process(new MyRenderMessageSetParentCullObject{ID=200,CullObjectID=100,ChildToParent=Matrix.CreateScale(float.NaN)});Same(baseline,"NaN parent link keeps the last valid one");
        World(100,MatrixD.CreateTranslation(1,0,0));var moved=frame();
        check(!moved.SequenceEqual(baseline),"the next valid matrix moves the object");
        World(100,scaled);Same(moved,"a later NaN matrix holds the moved place, not the first one");
        World(100,MatrixD.Identity);Same(baseline,"the object returns to its first place exactly");
    }
}
