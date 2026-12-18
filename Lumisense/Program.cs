using System;
using System.IO;
using System.Windows;
using Velopack;
using Velopack.Locators;

namespace Lumisense;

/// <summary>Точка входа для Velopack: Run() должен выполниться до создания App и любого UI.</summary>
internal static class Program
{
    [STAThread]
    public static void Main()
    {
        SettingsManager.BeginPreload();

        // Хуки Velopack вызывает только Update.exe из каталога установки Velopack (рядом с папкой current): в остальных сборках
        // Run() лишь ищет его и сообщает, что установка не найдена, — это около 100 мс на каждом старте.
        if (File.Exists(Path.Combine(AppContext.BaseDirectory, "..", "Update.exe"))) EnsureVelopackLocator();

        StartupTrace.Mark("velopack-run");
        var app = new App();
        app.InitializeComponent();
        app.Run();
    }

    // Без Run() у UpdateManager нет локатора установки, поэтому окно обновлений вызывает это до его создания.
    internal static void EnsureVelopackLocator()
    {
        if (VelopackLocator.IsCurrentSet) return;

        try
        {
            VelopackApp.Build()
                // Штатный лог Velopack остаётся включённым; это добавляет безопасную копию
                // диагностических сообщений в журнал Lumisense для разбора update fallback.
                .SetLogger(new LumisenseVelopackLogger())
                // Обновление применяется только после явного действия пользователя в диалоге.
                // Это не допускает незаметной замены версии во время запуска.
                .SetAutoApplyOnStartup(false)
                // Hook лишь создаёт marker. Никаких диалогов, удаления legacy Inno Setup или
                // обращения к настройкам здесь нет: Run() должен быстро завершать lifecycle path.
                .OnFirstRun(version => VelopackMigrationLifecycle.MarkFirstVelopackRun(version.ToString()))
                // Удаление: плеер сам регистрировал ассоциацию, меню и автозапуск в HKCU, поэтому и снимает их сам.
                .OnBeforeUninstallFastCallback(_ => ShellIntegrationCleanup.RemoveAll())
                .Run();
        }
        catch (Exception ex)
        {
            // Запуск из IDE, старой Inno Setup-установки или portable-папки не должен блокироваться Velopack;
            // логгер ещё не инициализирован, поэтому без UI продолжаем прежний путь запуска.
            System.Diagnostics.Debug.WriteLine($"Velopack bootstrap skipped: {ex.Message}");
        }
    }
}
