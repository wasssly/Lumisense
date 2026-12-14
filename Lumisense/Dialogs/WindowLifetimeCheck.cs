using System.Runtime.CompilerServices;
using System.Text;
using System.Windows;
using System.Windows.Threading;

namespace Lumisense;

// Проверка «окно действительно освобождается после закрытия»: самый частый источник утечек WPF — забытая подписка на статическое
// событие или таймер, из-за которой закрытое окно остаётся в памяти. Окно открывается и закрывается несколько раз, затем идёт
// сборка мусора, и по WeakReference видно, сколько окон выжило.
internal static class WindowLifetimeCheck
{
    internal sealed record Result(string Name, int Survivors);

    public static async Task<IReadOnlyList<Result>> RunAsync(AppSettings settings, int cycles, CancellationToken token)
    {
        var targets = new (string Name, Func<Window> Create)[]
        {
            (nameof(StatisticsWindow), () => new StatisticsWindow(settings)),
            (nameof(ChangelogWindow), () => new ChangelogWindow(settings))
        };

        var results = new List<Result>();
        foreach ((string name, Func<Window> create) in targets)
        {
            var references = new List<WeakReference>();
            for (int i = 0; i < cycles; i++)
                references.Add(await OpenAndCloseAsync(create, token));

            results.Add(new Result(name, await CountSurvivorsAsync(references, token)));
        }

        return results;
    }

    // Без инлайна и в отдельном методе: ссылка на окно не должна жить в кадре вызывающего метода и скрывать утечку (или выдумывать её).
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static async Task<WeakReference> OpenAndCloseAsync(Func<Window> create, CancellationToken token)
    {
        Window window = create();
        var weak = new WeakReference(window);
        try
        {
            window.Show();
            // Окно успевает загрузить данные: закрытие посреди загрузки проверяло бы другое.
            await Task.Delay(2500, token);
        }
        finally
        {
            window.Close();
            window = null!;
        }

        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        return weak;
    }

    private static async Task<int> CountSurvivorsAsync(List<WeakReference> references, CancellationToken token)
    {
        for (int attempt = 0; attempt < 3; attempt++)
        {
            await Task.Delay(400, token);
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
        }

        return references.Count(reference => reference.IsAlive);
    }

    public static string BuildReport(IReadOnlyList<Result> results, int cycles)
    {
        var text = new StringBuilder();
        text.AppendLine(LocalizationService.Translate("Закрытие окон"));
        text.AppendLine(LocalizationService.Format("Каждое окно открыто и закрыто {0} раз(а), затем выполнена сборка мусора.", cycles));
        text.AppendLine();
        foreach (Result result in results)
        {
            string verdict = result.Survivors switch
            {
                0 => LocalizationService.Translate("все окна освобождены"),
                1 => LocalizationService.Translate("осталось одно окно: вероятно, его держит сам WPF (последнее окно с фокусом), это не утечка"),
                _ => LocalizationService.Translate("подозрение на утечку: закрытые окна остаются в памяти")
            };
            text.AppendLine(LocalizationService.Format("{0}: осталось в памяти {1} из {2}, {3}", result.Name, result.Survivors, cycles, verdict));
        }

        return text.ToString();
    }
}
