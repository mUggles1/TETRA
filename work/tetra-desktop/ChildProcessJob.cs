using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

// A task gets its own non-inheritable Windows job. Even when the WebView host
// exits without FormClosing, Windows closes its last handle and ends the tree.
internal sealed class ChildProcessJob : IDisposable
{
    private const uint KillOnJobClose = 0x2000;
    private const int ExtendedLimitInformation = 9;
    private readonly SafeFileHandle handle;

    [StructLayout(LayoutKind.Sequential)]
    private struct Limits
    {
        public long ProcessTime, JobTime;
        public uint Flags;
        public nuint MinimumWorkingSet, MaximumWorkingSet;
        public uint ProcessLimit;
        public nuint Affinity;
        public uint Priority, Scheduling;
        public ulong ReadOperations, WriteOperations, OtherOperations, ReadBytes, WriteBytes, OtherBytes;
        public nuint ProcessMemory, JobMemory, PeakProcessMemory, PeakJobMemory;
    }

    [DllImport("kernel32.dll", EntryPoint="CreateJobObjectW", SetLastError=true)]
    private static extern SafeFileHandle CreateJobObject(nint attributes, nint name);

    [DllImport("kernel32.dll", SetLastError=true)]
    private static extern bool SetInformationJobObject(SafeFileHandle job, int kind, ref Limits data, uint size);

    [DllImport("kernel32.dll", SetLastError=true)]
    private static extern bool AssignProcessToJobObject(SafeFileHandle job, SafeProcessHandle process);

    public ChildProcessJob()
    {
        handle=CreateJobObject(0,0);
        var limits=new Limits { Flags=KillOnJobClose };
        if(handle.IsInvalid || !SetInformationJobObject(handle,ExtendedLimitInformation,ref limits,(uint)Marshal.SizeOf<Limits>()))
        {
            int error=Marshal.GetLastWin32Error();
            handle.Dispose();
            throw new Win32Exception(error,"无法启用任务进程保护。");
        }
    }

    public void Attach(Process process)
    {
        if(AssignProcessToJobObject(handle,process.SafeHandle))return;
        int error=Marshal.GetLastWin32Error();
        if(process.HasExited)return;
        try { process.Kill(entireProcessTree:true); }
        catch(InvalidOperationException) { /* already exited */ }
        throw new Win32Exception(error,"无法关联任务进程，已停止执行。");
    }

    public void Dispose()=>handle.Dispose();
}
