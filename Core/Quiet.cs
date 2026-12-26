using System.Runtime.InteropServices;

namespace Perch.Core;

/// <summary>
/// Keeps Perch out of the way when nobody can see it. While a full-screen app covers the dock or the PC is locked,
/// the widgets, the samplers and nvidia-smi stop. Memory that opening cards needed is handed back to Windows
/// shortly after the last card closes.
/// </summary>
public static class Quiet
{
    public static bool Paused { get; private set; }

    /// <summary>Raised on the UI thread with the new state.</summary>
    public static event Action<bool>? Changed;

    /// <summary>Call on the UI thread.</summary>
    public static void Set(bool paused)
    {
        if (Paused == paused) return;
        Paused = paused;
        Changed?.Invoke(paused);
        if (paused) TidySoon(2);
    }

    static Timer? _tidy;

    /// <summary>Tidies up after a pause in use; calling it again starts the wait over.</summary>
    public static void TidySoon(int seconds = 20)
    {
        _tidy ??= new Timer(_ => Tidy(), null, Timeout.Infinite, Timeout.Infinite);
        _tidy.Change(seconds * 1000, Timeout.Infinite);
    }

    /// <summary>
    /// Drawing a card takes tens of MB of native memory for a moment. It is freed afterwards, but only once .NET
    /// has finalised the pictures, and then the Windows heaps keep the space for later. This does both now.
    /// </summary>
    public static void Tidy()
    {
        try
        {
            GC.Collect(2, GCCollectionMode.Aggressive, blocking: true, compacting: true);
            GC.WaitForPendingFinalizers();
            GC.Collect(2, GCCollectionMode.Aggressive, blocking: true, compacting: true);
            var info = new HeapOptimize { Version = 1 };
            HeapSetInformation(IntPtr.Zero, 3 /* HeapOptimizeResources */, ref info, (nuint)Marshal.SizeOf<HeapOptimize>());
        }
        catch (Exception ex) { Log.Error(ex, "memory could not be tidied"); }
    }

    [StructLayout(LayoutKind.Sequential)]
    struct HeapOptimize { public uint Version, Flags; }

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool HeapSetInformation(IntPtr heap, int infoClass, ref HeapOptimize info, nuint length);
}
