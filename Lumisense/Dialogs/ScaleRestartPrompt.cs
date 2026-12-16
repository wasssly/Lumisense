using System.Diagnostics;
using System.Windows;

namespace Lumisense;

// Вопрос о перезапуске после смены масштаба интерфейса: тот же диалог приложения, что и у остальных сообщений.
internal static class ScaleRestartPrompt
{
    public static void Show(Window owner, AppSettings settings)
    {
        MessageBoxResult answer = LocalizedMessageBox.Show(owner,
            "Новый масштаб будет применён после перезапуска Lumisense. Перезапустить сейчас?\n\nЕсли выбрать «Нет», плеер продолжит работу, а масштаб применится при следующем запуске.",
            "Изменение масштаба интерфейса", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No);
        if (answer != MessageBoxResult.Yes) return;

        // Фиксируем выбранный масштаб до запуска новой копии, чтобы после перезапуска
        // приложение сразу использовало актуальное значение.
        SettingsManager.Save(settings);

        string? processPath = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(processPath)) return;

        try
        {
            Process.Start(new ProcessStartInfo(processPath) { UseShellExecute = true });
            Application.Current.Shutdown();
        }
        catch
        {
            // Если новая копия не запустилась, оставляем текущее приложение рабочим: настройка уже сохранена
            // и будет применена при следующем запуске.
        }
    }
}
