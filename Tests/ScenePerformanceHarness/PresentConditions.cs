using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace ScenePerformanceHarness;

// Present conditions (Docs/Performance-2026-12-22-ExplosionStall.md). Runs made while the box sat idle presented
// at a flat 60 Hz (Vulkan) and 120 Hz (DX11) in every leg, controls included, while runs made minutes earlier with
// someone at the box presented near 250 Hz: Windows throttles presentation once the display idles off. The harness
// keeps the display on for the run (ES_DISPLAY_REQUIRED, held by the game thread that calls Init and released when
// the process exits) and records, once a second, whether the game window is foreground, how long local input has
// been idle and the refresh rate of the window's monitor, so a throttled run is visible in its own reports.
public sealed partial class Plugin
{
    [DllImport("kernel32.dll")] static extern uint SetThreadExecutionState(uint flags);
    [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr window,out uint process);
    [DllImport("user32.dll")] static extern IntPtr MonitorFromWindow(IntPtr window,uint flags);
    [DllImport("user32.dll",CharSet=CharSet.Unicode)] static extern bool GetMonitorInfo(IntPtr monitor,ref MonitorInfoEx info);
    [DllImport("user32.dll",CharSet=CharSet.Unicode)] static extern bool EnumDisplaySettings(string device,int mode,ref DevMode devMode);
    [DllImport("user32.dll")] static extern bool GetLastInputInfo(ref LastInput info);
    [StructLayout(LayoutKind.Sequential)] struct LastInput {public uint Size,Time;}
    [StructLayout(LayoutKind.Sequential,CharSet=CharSet.Unicode)] struct MonitorInfoEx {public int Size;public int L,T,R,B,WL,WT,WR,WB;public uint Flags;[MarshalAs(UnmanagedType.ByValTStr,SizeConst=32)]public string Device;}
    [StructLayout(LayoutKind.Sequential,CharSet=CharSet.Unicode)] struct DevMode {
        [MarshalAs(UnmanagedType.ByValTStr,SizeConst=32)]public string Name;public short SpecVersion,DriverVersion,Size,DriverExtra;public int Fields;
        public int X,Y,Orientation,FixedOutput;public short Color,Duplex,YResolution,TtOption,Collate;[MarshalAs(UnmanagedType.ByValTStr,SizeConst=32)]public string Form;
        public short LogPixels;public int BitsPerPel,Width,Height,DisplayFlags,Frequency;}

    sealed class ConditionLeg {public string Leg="";public int Samples,Foreground;public double MaxIdleSeconds;public int MinRefreshHz=int.MaxValue,MaxRefreshHz;}
    readonly List<ConditionLeg> conditionLegs=new();double conditionAt=-1;bool displayHeld;

    void HoldDisplayAwake(){
        const uint Continuous=0x80000000,System=0x1,Display=0x2;
        displayHeld=SetThreadExecutionState(Continuous|System|Display)!=0;
    }

    void SampleConditions(string leg,double now){
        if(now-conditionAt<1)return;conditionAt=now;
        var entry=conditionLegs.Count>0&&conditionLegs[^1].Leg==leg?conditionLegs[^1]:null;
        if(entry==null){entry=new ConditionLeg{Leg=leg};conditionLegs.Add(entry);}
        entry.Samples++;
        var foreground=GetForegroundWindow();GetWindowThreadProcessId(foreground,out uint pid);if(pid==(uint)Environment.ProcessId)entry.Foreground++;
        var input=new LastInput{Size=(uint)Marshal.SizeOf<LastInput>()};
        if(GetLastInputInfo(ref input))entry.MaxIdleSeconds=Math.Max(entry.MaxIdleSeconds,unchecked((uint)Environment.TickCount-input.Time)/1000.0);
        var window=GameWindow();var info=new MonitorInfoEx{Size=Marshal.SizeOf<MonitorInfoEx>()};
        if(window!=IntPtr.Zero&&GetMonitorInfo(MonitorFromWindow(window,2),ref info)){var mode=new DevMode{Size=(short)Marshal.SizeOf<DevMode>()};
            if(EnumDisplaySettings(info.Device,-1,ref mode)){entry.MinRefreshHz=Math.Min(entry.MinRefreshHz,mode.Frequency);entry.MaxRefreshHz=Math.Max(entry.MaxRefreshHz,mode.Frequency);}}
    }

    [DllImport("user32.dll")] static extern bool EnumWindows(EnumWindowsProc callback,IntPtr state);
    [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr window);
    delegate bool EnumWindowsProc(IntPtr window,IntPtr state);
    IntPtr gameWindow;int windowsSeen;
    // The game's largest visible top-level window (Process.MainWindowHandle found none for the game's render window).
    IntPtr GameWindow(){
        if(gameWindow!=IntPtr.Zero&&IsWindowVisible(gameWindow))return gameWindow;
        IntPtr best=IntPtr.Zero;uint self=(uint)Environment.ProcessId;
        EnumWindows((w,_)=>{GetWindowThreadProcessId(w,out uint pid);if(pid==self){windowsSeen++;if(IsWindowVisible(w)&&best==IntPtr.Zero)best=w;}return true;},IntPtr.Zero);
        return gameWindow=best;
    }
    void WriteConditions(){
        File.WriteAllText(Path.Combine(reports,"present-conditions.json"),JsonSerializer.Serialize(new{DisplayHeld=displayHeld,WindowsSeen=windowsSeen,GameWindowFound=gameWindow!=IntPtr.Zero,SessionId=Process.GetCurrentProcess().SessionId,
            Legs=conditionLegs.Select(l=>new{l.Leg,l.Samples,ForegroundFraction=l.Samples==0?0:Math.Round(l.Foreground/(double)l.Samples,2),
                MaxIdleSeconds=Math.Round(l.MaxIdleSeconds,0),MinRefreshHz=l.MinRefreshHz==int.MaxValue?0:l.MinRefreshHz,l.MaxRefreshHz})},new JsonSerializerOptions{WriteIndented=true}));
    }
}
