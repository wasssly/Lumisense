using System.IO;
using System.Text.Json;

namespace Lumisense;

// Пресеты эквалайзера в настройках: сохранение, импорт и экспорт. Звук и сохранение файла настроек остаются за MainWindow.
internal static class EqualizerPresetStore
{
    private const long MaxPresetBytes = 512 * 1024;

    // Сохраняет ТЕКУЩИЕ значения полос; занятое имя тихо перезаписывается: чаще всего пресет пересохраняют после донастройки.
    // Возвращает false, если имя пустое.
    public static bool Save(AppSettings settings, string name)
    {
        name = name.Trim();
        if (name.Length == 0) return false;

        var gains = (double[])settings.EqualizerBandGainsDb.Clone();
        var existing = settings.EqualizerPresets.FirstOrDefault(p => p.Name == name);
        if (existing != null)
            existing.GainsDb = gains;
        else
            settings.EqualizerPresets.Add(new EqualizerPreset { Name = name, GainsDb = gains });

        return true;
    }

    // Тот же формат, что в settings.json (EqualizerPreset): файл можно переслать и импортировать без отдельного протокола.
    public static void Export(EqualizerPreset preset, string filePath) =>
        File.WriteAllText(filePath, JsonSerializer.Serialize(preset, new JsonSerializerOptions { WriteIndented = true }));

    // Занятое имя получает суффикс " (2)", " (3)", а не перезаписывает чужую настройку; null, если файл не похож на пресет.
    public static EqualizerPreset? Import(AppSettings settings, string filePath)
    {
        EqualizerPreset? preset;
        try
        {
            if (!File.Exists(filePath) || new FileInfo(filePath).Length > MaxPresetBytes)
                return null;

            preset = JsonSerializer.Deserialize<EqualizerPreset>(File.ReadAllText(filePath), new JsonSerializerOptions { MaxDepth = 8 });
        }
        catch
        {
            // Любой сбой чтения или JSON означает «это не пресет»; окно показывает одно общее сообщение.
            return null;
        }

        if (preset == null || string.IsNullOrWhiteSpace(preset.Name) || preset.Name.Length > 200 ||
            preset.GainsDb is null || preset.GainsDb.Length == 0 || preset.GainsDb.Length > 32 ||
            preset.GainsDb.Any(g => !double.IsFinite(g)))
            return null;

        // Фильтр режет усиление до ±12 дБ: без этого слайдер показывал бы значение, которого в звуке нет.
        preset.GainsDb = preset.GainsDb
            .Select(g => Math.Clamp(g, EqualizerSampleProvider.MinGainDb, EqualizerSampleProvider.MaxGainDb))
            .ToArray();

        string baseName = preset.Name.Trim();
        string name = baseName;
        int suffix = 2;
        while (settings.EqualizerPresets.Any(p => p.Name == name))
            name = $"{baseName} ({suffix++})";
        preset.Name = name;

        settings.EqualizerPresets.Add(preset);
        return preset;
    }
}
