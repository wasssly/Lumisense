using System.Windows;
using Xunit;

namespace Lumisense.Tests;

public sealed class WindowActivationTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void RestorePreservesPinAndDoesNotReopenHiddenWindow(bool pinned)
    {
        StaThread.Run(() =>
        {
            var window = new Window
            {
                Width = 60, Height = 60, Left = -30000, Top = -30000,
                ShowInTaskbar = false, ShowActivated = false, Topmost = pinned
            };
            try
            {
                window.Show();
                window.WindowState = WindowState.Minimized;
                WindowActivation.BringToFront(window);
                Assert.Equal(WindowState.Normal, window.WindowState);
                Assert.Equal(pinned, window.Topmost);
                window.Hide();
                WindowActivation.BringToFront(window);
                Assert.False(window.IsVisible);
            }
            finally
            {
                window.Close();
            }
        });
    }
}
