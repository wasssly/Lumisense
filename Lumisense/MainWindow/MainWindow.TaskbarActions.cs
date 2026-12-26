using System.Windows;
using System.Windows.Shell;

namespace Lumisense;

public partial class MainWindow
{
    private readonly object _jumpListGate = new();
    private int _jumpListRevision;

    public void RefreshTaskbarJumpList()
    {
        if (Environment.ProcessPath is not { } exe || Application.Current is null) return;

        var entries = TaskbarActions.All
            .Where(action => _settings.TaskbarActions.Contains(action.Id, StringComparer.Ordinal))
            .Select(action => (action.Id, Title: LocalizationService.Translate(action.Title)))
            .ToArray();
        int revision = Interlocked.Increment(ref _jumpListRevision);

        // Оболочка Windows требует STA и при первом обращении может задержать отрисовку острова.
        var thread = new Thread(() =>
        {
            try
            {
                lock (_jumpListGate)
                {
                    if (revision != Volatile.Read(ref _jumpListRevision)) return;
                    CreateTaskbarJumpList(exe, entries).Apply();
                }
            }
            catch (Exception ex)
            {
                Logger.Warn($"Не удалось обновить меню значка на панели задач: {ex.Message}");
            }
        }) { IsBackground = true, Name = "Lumisense Jump List" };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
    }

    internal static JumpList CreateTaskbarJumpList(string exe, IEnumerable<(string Id, string Title)> entries)
    {
        var jumpList = new JumpList { ShowRecentCategory = false, ShowFrequentCategory = false };
        foreach (var (id, title) in entries)
        {
            jumpList.JumpItems.Add(new JumpTask
            {
                Title = title,
                ApplicationPath = exe,
                Arguments = TaskbarActions.ArgumentPrefix + id,
                IconResourcePath = exe,
                WorkingDirectory = AppContext.BaseDirectory
            });
        }

        return jumpList;
    }

    // Действие из меню значка: приходит из второго запуска (App) и выполняется как нажатие соответствующей кнопки.
    public void RunTaskbarAction(string id)
    {
        Dispatcher.BeginInvoke(() =>
        {
            var host = (IIntegrationHost)this;
            var args = new RoutedEventArgs();
            switch (id)
            {
                case TaskbarActions.PlayPause: host.PlayPauseButton_Click(this, args); break;
                case TaskbarActions.Next: host.PlayNextTrack(); break;
                case TaskbarActions.Previous: host.PrevButton_Click(this, args); break;
                case TaskbarActions.Shuffle: host.ShuffleButton_Click(this, args); break;
                case TaskbarActions.Mute: host.ToggleMute(); break;
                case TaskbarActions.Mini: host.ToggleMiniPlayerHotkey(); break;
                case TaskbarActions.Library: BrowseLibraryMenuItem_Click(this, args); break;
            }
        });
    }
}
