namespace ClientPlugin.Bootstrap;
// Headless stand-in for the Pulsar splash progress the stock catalog builder reports to.
internal sealed class ShaderStartupProgress : System.IDisposable
{
    public ShaderStartupProgress(string stage,int total=0){}
    public void Begin(){}
    public void Advance(){}
    public void Dispose(){}
}
