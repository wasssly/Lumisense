using System.Windows;
using System.Windows.Shell;

namespace Lumisense;

public partial class MainWindow
{
    // Меню значка на панели задач строится из настроек; Windows хранит его отдельно от процесса, поэтому его нужно перезаписывать
    // при запуске и при каждом изменении набора действий.
    public void RefreshTaskbarJumpList()
    {
        try
        {
            string? exe = Environment.ProcessPath;
            if (exe is null || Application.Current is null) return;

            var jumpList = new JumpList { ShowRecentCategory = false, ShowFrequentCategory = false };
            foreach (var (id, title) in TaskbarActions.All)
            {
                if (!_settings.TaskbarActions.Contains(id, StringComparer.Ordinal)) continue;

                jumpList.JumpItems.Add(new JumpTask
                {
                    Title = LocalizationService.Translate(title),
                    ApplicationPath = exe,
                    Arguments = TaskbarActions.ArgumentPrefix + id,
                    IconResourcePath = exe,
                    WorkingDirectory = AppContext.BaseDirectory
                });
            }

            JumpList.SetJumpList(Application.Current, jumpList);
            jumpList.Apply();
        }
        catch (Exception ex)
        {
            // Меню на панели задач — удобство: сбой (например, оболочка Windows недоступна) не должен ломать плеер.
            Logger.Warn($"Не удалось обновить меню значка на панели задач: {ex.Message}");
        }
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
