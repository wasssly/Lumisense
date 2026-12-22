using System.IO;
using System.Reflection;
using System.Text.Json;

namespace Lumisense;

// Перенос настроек одной страницы (текст песни, остров, мини-плеер…) отдельным маленьким файлом: его удобно отправить другому
// человеку, не отдавая весь профиль. Какие свойства входят в раздел, решает имя свойства; что именно разрешено применить
// на этом компьютере, решает та же проверка и тот же список, что и у полного профиля (LumiProfileIO).
internal sealed record LumiSection(string Id, string Title, Func<PropertyInfo, bool> Includes);

internal static class LumiSections
{
    public const string FileExtension = ".lumipart";
    public const string FileFilter = "Настройки раздела Lumisense (*.lumipart)|*.lumipart";

    private const long MaxFileBytes = 1024 * 1024;
    private static readonly HashSet<string> MachineSpecific = ["MiniPlayerLeft", "MiniPlayerTop", "IslandMonitor"];

    public static readonly IReadOnlyList<LumiSection> All =
    [
        new("Lyrics", "Текст песни", property => HasPrefix(property, "SyncedLyrics", "NowPlayingLyrics", "Lyrics", "CustomLyricsPresets")),
        new("Cover", "Обложка и Now Playing", property => HasPrefix(property, "NowPlaying", "CoverBase") && !HasPrefix(property, "NowPlayingLyrics")),
        new("Progress", "Прогресс и элементы", property => HasPrefix(property, "Progress", "Waveform", "SliderStyle", "ToggleStyle", "CardStyle")),
        new("MiniPlayer", "Мини-плеер", property => HasPrefix(property, "MiniPlayer")),
        new("Island", "Остров", property => HasPrefix(property, "Island")),
        new("Notifications", "Уведомления", property => HasPrefix(property, "TrackChangeToast")),
        new("Hotkeys", "Горячие клавиши", property => property.PropertyType == typeof(HotkeyBinding)),
    ];

    public static LumiSection? Find(string id) => All.FirstOrDefault(section => section.Id == id);

    // Горячие клавиши всегда в своём разделе, даже если имя свойства начинается с имени другого.
    private static bool HasPrefix(PropertyInfo property, params string[] prefixes) =>
        property.PropertyType != typeof(HotkeyBinding) && prefixes.Any(prefix => property.Name.StartsWith(prefix, StringComparison.Ordinal));

    private static IEnumerable<PropertyInfo> PropertiesOf(LumiSection section) =>
        typeof(AppSettings).GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Where(property => property.CanRead && property.CanWrite && property.GetCustomAttribute<System.Text.Json.Serialization.JsonIgnoreAttribute>() is null && !MachineSpecific.Contains(property.Name) && section.Includes(property));

    public static void Export(string filePath, AppSettings live, LumiSection section)
    {
        var values = new Dictionary<string, JsonElement>();
        foreach (PropertyInfo property in PropertiesOf(section))
            values[property.Name] = JsonSerializer.SerializeToElement(property.GetValue(live), property.PropertyType, LumiProfileIO.Options);

        var file = new SectionFile { Section = section.Id, Values = values };
        File.WriteAllText(filePath, JsonSerializer.Serialize(file, LumiProfileIO.Options));
    }

    // Применяет раздел к живым настройкам; возвращает число изменённых свойств, а null — если файл не подходит.
    public static int? TryApply(string filePath, AppSettings live, LumiSection section)
    {
        try
        {
            if (!File.Exists(filePath) || new FileInfo(filePath).Length > MaxFileBytes) return null;

            var file = JsonSerializer.Deserialize<SectionFile>(File.ReadAllText(filePath), LumiProfileIO.Options);
            if (file is null || file.FormatVersion != 1 || file.Section != section.Id || file.Values is null) return null;

            AppSettings candidate = Clone(live);
            var names = new List<PropertyInfo>();
            foreach (PropertyInfo property in PropertiesOf(section))
            {
                if (!file.Values.TryGetValue(property.Name, out JsonElement element)) continue;

                object? value = element.Deserialize(property.PropertyType, LumiProfileIO.Options);
                if (value is null && !IsNullable(property)) continue;

                property.SetValue(candidate, value);
                names.Add(property);
            }

            if (names.Count == 0 || !LumiProfileIO.IsSafeSettings(candidate)) return null;

            // Приведение значений к допустимым (диапазоны, нормализация) делает тот же код, что и при импорте профиля.
            AppSettings normalized = Clone(live);
            LumiProfileIO.CopyTransferableSettings(candidate, normalized);

            int changed = 0;
            foreach (PropertyInfo property in names)
            {
                object? before = property.GetValue(live), after = property.GetValue(normalized);
                if (JsonSerializer.Serialize(before, LumiProfileIO.Options) == JsonSerializer.Serialize(after, LumiProfileIO.Options)) continue;

                property.SetValue(live, after);
                changed++;
            }

            return changed;
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException or NotSupportedException or InvalidOperationException)
        {
            return null;
        }
    }

    private static bool IsNullable(PropertyInfo property) =>
        !property.PropertyType.IsValueType || Nullable.GetUnderlyingType(property.PropertyType) is not null;

    private static AppSettings Clone(AppSettings source) =>
        JsonSerializer.Deserialize<AppSettings>(JsonSerializer.Serialize(source, LumiProfileIO.Options), LumiProfileIO.Options)!;

    private sealed class SectionFile
    {
        public int FormatVersion { get; set; } = 1;
        public string Section { get; set; } = "";
        public DateTime ExportedAtUtc { get; set; } = DateTime.UtcNow;
        public Dictionary<string, JsonElement>? Values { get; set; }
    }
}
