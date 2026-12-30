using System.Runtime.InteropServices;

internal sealed class SingleInstanceGuard : IDisposable
{
    public const string DefaultMutexName = @"Local\TETRA-Desktop-SingleInstance-v1";
    private const string ShowMessageName = "TETRA_SHOW_EXISTING_WINDOW_v1";
    private static readonly IntPtr HwndBroadcast = new(0xFFFF);
    private const uint AsfwAny = 0xFFFFFFFF;

    public static readonly int ShowExistingMessage = RegisterWindowMessage(ShowMessageName);

    private Mutex? mutex;
    private bool ownsMutex;

    public bool IsPrimary => ownsMutex;

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern int RegisterWindowMessage(string lpString);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PostMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AllowSetForegroundWindow(uint dwProcessId);

    private SingleInstanceGuard(Mutex? mutex, bool ownsMutex)
    {
        this.mutex = mutex;
        this.ownsMutex = ownsMutex;
    }

    public static SingleInstanceGuard TryAcquire(string mutexName = DefaultMutexName)
    {
        Mutex? created = null;
        try
        {
            created = new Mutex(initiallyOwned: true, name: mutexName, out bool createdNew);
            if (createdNew)
                return new SingleInstanceGuard(created, ownsMutex: true);

            // 若已有同名 Mutex 但已被上次异常进程遗弃，则尝试零等待接管
            try
            {
                if (created.WaitOne(0, exitContext: false))
                    return new SingleInstanceGuard(created, ownsMutex: true);
            }
            catch (AbandonedMutexException)
            {
                return new SingleInstanceGuard(created, ownsMutex: true);
            }

            created.Dispose();
            return new SingleInstanceGuard(null, ownsMutex: false);
        }
        catch (Exception ex)
        {
            AppLog.Warn("SingleInstance", $"创建单实例互斥锁失败，放行启动: {ex.Message}");
            created?.Dispose();
            return new SingleInstanceGuard(null, ownsMutex: true);
        }
    }

    public static void NotifyExistingInstance()
    {
        if (ShowExistingMessage == 0) return;
        try
        {
            AllowSetForegroundWindow(AsfwAny);
            PostMessage(HwndBroadcast, ShowExistingMessage, IntPtr.Zero, IntPtr.Zero);
        }
        catch (Exception ex)
        {
            AppLog.Warn("SingleInstance", $"通知已有实例置顶失败: {ex.Message}");
        }
    }

    public static bool IsShowMessage(Message message) =>
        ShowExistingMessage != 0 && message.Msg == ShowExistingMessage;

    public void Dispose()
    {
        if (mutex is null) return;
        try
        {
            if (ownsMutex) mutex.ReleaseMutex();
        }
        catch { }
        try { mutex.Dispose(); } catch { }
        mutex = null;
        ownsMutex = false;
    }
}
