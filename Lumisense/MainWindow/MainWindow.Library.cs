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

        _libraryResized = WindowState == WindowState.Normal;
        if (_libraryResized)
        {
            _libraryReturnBounds = new Rect(Left, Top, Width, Height);
            _libraryReturnMinWidth = MinWidth;
            _libraryReturnMinHeight = MinHeight;

            var work = SystemParameters.WorkArea;
            MinWidth = 860;
            MinHeight = 560;
            Width = Math.Min(1180, work.Width - 40);
            Height = Math.Min(800, work.Height - 40);
            ClampWindowToWorkArea();
        }

        _libraryView = new LibraryView(this, paths);
        _libraryView.CloseRequested += (_, _) => ExitLibraryView();
        LibraryHost.Child = _libraryView;
        LibraryHost.Visibility = Visibility.Visible;
        ContentHost.Visibility = Visibility.Collapsed;
        _isLibraryView = true;
        UpdateViewModeMenuChecks();
    }

    private void ExitLibraryView()
    {
        if (!_isLibraryView) return;

        _isLibraryView = false;
        _libraryView?.Shutdown();
        _libraryView = null;
        LibraryHost.Child = null;
        LibraryHost.Visibility = Visibility.Collapsed;
        ContentHost.Visibility = Visibility.Visible;

        if (_libraryResized && WindowState == WindowState.Normal)
        {
            MinWidth = _libraryReturnMinWidth;
            MinHeight = _libraryReturnMinHeight;
            Width = _libraryReturnBounds.Width;
            Height = _libraryReturnBounds.Height;
            Left = _libraryReturnBounds.Left;
            Top = _libraryReturnBounds.Top;
        }

        _libraryResized = false;
        UpdateViewModeMenuChecks();
    }
}
