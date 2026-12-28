using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;

namespace Lumisense;

internal static class WindowActivation
{
    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    public static void Show(Window window)
    {
        window.Show();
        BringToFront(window);
    }

    public static void BringToFront(Window window)
    {
        if (!window.IsVisible || !window.IsEnabled) return;
        if (window.WindowState == WindowState.Minimized) window.WindowState = WindowState.Normal;

        IntPtr handle = new WindowInteropHelper(window).Handle;
        if (handle == IntPtr.Zero || handle == GetForegroundWindow()) return;
        window.Activate();
        IntPtr foreground = GetForegroundWindow();
        if (foreground == handle) return;

        // Остров не активируется при клике. Windows может отказать в фокусе, но окно можно поднять в обычном Z-порядке.
        Raise(window, handle);
        window.Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
        {
            // Не перехватываем фокус, если пользователь за время раскладки уже перешёл в другое приложение.
            if (!window.IsVisible || !window.IsEnabled || window.WindowState == WindowState.Minimized ||
                GetForegroundWindow() != foreground || new WindowInteropHelper(window).Handle != handle) return;
            Raise(window, handle);
        }));
    }

    private static void Raise(Window window, IntPtr handle)
    {
        WindowSnapHelper.SetWindowPos(handle, window.Topmost ? WindowSnapHelper.HWND_TOPMOST : IntPtr.Zero,
            0, 0, 0, 0, WindowSnapHelper.SWP_NOMOVE | WindowSnapHelper.SWP_NOSIZE | WindowSnapHelper.SWP_NOACTIVATE);
    }
}
