using System.Runtime.InteropServices;
using System.Windows.Threading;

namespace Lumisense;

// Сообщает о смене окна переднего плана и о сворачивании/разворачивании окон сразу, а не при очередном тике таймера.
internal sealed class ForegroundChangeWatcher : IDisposable
{
    private const uint EventSystemForeground = 0x0003, EventSystemMinimizeStart = 0x0016, EventSystemMinimizeEnd = 0x0017;
    private const uint WinEventOutOfContext = 0x0000;

    private readonly Dispatcher _dispatcher;
    private readonly Action _changed;
    private readonly WinEventProc _callback;
    private readonly List<IntPtr> _hooks = [];

    public ForegroundChangeWatcher(Dispatcher dispatcher, Action changed)
    {
        _dispatcher = dispatcher;
        _changed = changed;
        _callback = OnEvent;
        foreach (uint eventId in new[] { EventSystemForeground, EventSystemMinimizeStart, EventSystemMinimizeEnd })
        {
            IntPtr hook = SetWinEventHook(eventId, eventId, IntPtr.Zero, _callback, 0, 0, WinEventOutOfContext);
            if (hook != IntPtr.Zero) _hooks.Add(hook);
        }
    }

    private void OnEvent(IntPtr hook, uint eventType, IntPtr hwnd, int idObject, int idChild, uint thread, uint time)
    {
        if (idObject != 0) return;
        _dispatcher.BeginInvoke(DispatcherPriority.Normal, _changed);
    }

    public void Dispose()
    {
        foreach (IntPtr hook in _hooks) UnhookWinEvent(hook);
        _hooks.Clear();
    }

    private delegate void WinEventProc(IntPtr hook, uint eventType, IntPtr hwnd, int idObject, int idChild, uint thread, uint time);

    [DllImport("user32.dll")]
    private static extern IntPtr SetWinEventHook(uint eventMin, uint eventMax, IntPtr module, WinEventProc callback, uint processId, uint threadId, uint flags);

    [DllImport("user32.dll")]
    private static extern bool UnhookWinEvent(IntPtr hook);
}
