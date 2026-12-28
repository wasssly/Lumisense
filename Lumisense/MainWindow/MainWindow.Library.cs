using System.Windows;

namespace Lumisense;

// Вид «Библиотека»: вместо плеера показывается LibraryView, окно на это время увеличивается и затем возвращается к прежнему размеру.
public partial class MainWindow
{
    internal IReadOnlyList<string> RecentLibraryTracks => _shuffleSession.RecentPlayed;

    internal void ClearListeningHistory()
    {
        _shuffleSession.ClearRecentPlayed();
        PersistPlaybackAndPlaylistState(asyncSave: true);
    }

    private LibraryView? _libraryView;
    private bool _isLibraryView;
    private Rect _libraryReturnBounds;
    private double _libraryReturnMinWidth;
    private double _libraryReturnMinHeight;
    private bool _libraryResized;

    private void LibraryViewMenuItem_Click(object sender, RoutedEventArgs e)
    {
        if (_isLibraryView) ExitLibraryView();
        else EnterLibraryView();
        UpdateViewModeMenuChecks();
    }

    internal static Rect LibraryBounds(Rect player, Rect work)
    {
        double width = Math.Min(Math.Max(1180, player.Width), Math.Max(work.Width - 40, Math.Min(860, work.Width)));
        double height = Math.Min(Math.Max(800, player.Height), Math.Max(work.Height - 40, Math.Min(560, work.Height)));
        double left = Math.Clamp(player.Left + (player.Width - width) / 2, work.Left, work.Right - width);
        double top = Math.Clamp(player.Top + (player.Height - height) / 2, work.Top, work.Bottom - height);
        return new Rect(left, top, width, height);
    }

    private void EnterLibraryView()
    {
        if (_isLibraryView) return;

        var paths = _folders
            .Where(folder => !folder.IsFavoritesGroup)
            .SelectMany(folder => folder.Tracks)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (paths.Count == 0) return;

        // Из мини-плеера сначала возвращаемся в обычное окно.
        if (_isMiniMode) SetPlayerViewMode(_preMiniViewMode);
        if (!IsVisible) Show();
        WindowActivation.BringToFront(this);

        _libraryView = new LibraryView(this, paths);
        _libraryView.CloseRequested += (_, _) => ExitLibraryView();
        _isLibraryView = true;
        ContentHost.Visibility = Visibility.Collapsed;

        _libraryResized = WindowState == WindowState.Normal;
        if (_libraryResized)
        {
            _libraryReturnBounds = new Rect(Left, Top, ActualWidth, ActualHeight);
            _libraryReturnMinWidth = MinWidth;
            _libraryReturnMinHeight = MinHeight;

            Rect work = SystemParameters.WorkArea;
            if (ScreenOfWindow(this, parked: false) is { } screen &&
                PresentationSource.FromVisual(this)?.CompositionTarget is { } target)
            {
                var area = screen.WorkingArea;
                work = Rect.Transform(new Rect(area.X, area.Y, area.Width, area.Height), target.TransformFromDevice);
            }

            var bounds = LibraryBounds(_libraryReturnBounds, work);
            MinWidth = Math.Min(860, bounds.Width);
            MinHeight = Math.Min(560, bounds.Height);
            Left = bounds.Left;
            Top = bounds.Top;
            Width = bounds.Width;
            Height = bounds.Height;
        }

        LibraryHost.Child = _libraryView;
        LibraryHost.Visibility = Visibility.Visible;
        UpdateViewModeMenuChecks();
    }

    private void ExitLibraryView()
    {
        if (!_isLibraryView) return;

        _libraryView?.Shutdown();
        _libraryView = null;
        LibraryHost.Child = null;
        LibraryHost.Visibility = Visibility.Collapsed;

        if (_libraryResized)
        {
            MinWidth = _libraryReturnMinWidth;
            MinHeight = _libraryReturnMinHeight;
            Width = _libraryReturnBounds.Width;
            Height = _libraryReturnBounds.Height;
            Left = _libraryReturnBounds.Left;
            Top = _libraryReturnBounds.Top;
        }

        _libraryResized = false;
        _isLibraryView = false;
        ContentHost.Visibility = Visibility.Visible;
        UpdateViewModeMenuChecks();
    }
}
