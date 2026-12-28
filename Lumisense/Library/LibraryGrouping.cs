namespace Lumisense;

internal sealed record LibraryEntry(string Path, string Artist, string Album, int Year, int TrackNumber, string Title, string? Performer = null, bool LiteralCommas = false);

internal sealed record LibraryAlbum(string Name, int Year, IReadOnlyList<LibraryEntry> Tracks);

internal sealed record LibraryArtist(string Name, IReadOnlyList<LibraryAlbum> Albums)
{
    public int TrackCount => Albums.Sum(album => album.Tracks.Count);
}

// Раскладка плейлиста по исполнителям и альбомам для окна обзора. Пустые исполнитель и альбом остаются пустой строкой:
// подпись «Неизвестный исполнитель» и «Без альбома» подставляет окно на текущем языке.
internal static class LibraryGrouping
{
    // Общая сетка и история сохраняют альбом целиком. В разделе исполнителя показываем только его треки.
    public static List<LibraryArtist> Build(IEnumerable<LibraryEntry> entries) =>
        Group(entries.SelectMany(entry => ArtistCredits.Split(entry.Performer ?? entry.Artist, entry.LiteralCommas), (entry, name) => (name, entry)));

    internal static List<LibraryArtist> BuildAlbums(IEnumerable<LibraryEntry> entries) =>
        Group(entries.Select(entry => (entry.Artist.Trim(), entry)));

    private static List<LibraryArtist> Group(IEnumerable<(string Name, LibraryEntry Entry)> credits) =>
        credits
            .GroupBy(item => item.Name, item => item.Entry, StringComparer.OrdinalIgnoreCase)
            .Select(artist => new LibraryArtist(
                artist.Key,
                artist
                    .GroupBy(entry => entry.Album.Trim(), StringComparer.OrdinalIgnoreCase)
                    .Select(album => new LibraryAlbum(
                        album.Key,
                        album.Select(entry => entry.Year).Where(year => year > 0).DefaultIfEmpty(0).Min(),
                        album
                            .OrderBy(entry => entry.TrackNumber > 0 ? 0 : 1)
                            .ThenBy(entry => entry.TrackNumber)
                            .ThenBy(entry => entry.Title, StringComparer.CurrentCultureIgnoreCase)
                            .ToList()))
                    // Альбом без названия идёт в конце списка исполнителя.
                    .OrderBy(album => album.Name.Length == 0 ? 1 : 0)
                    .ThenBy(album => album.Year > 0 ? 0 : 1)
                    .ThenBy(album => album.Year)
                    .ThenBy(album => album.Name, StringComparer.CurrentCultureIgnoreCase)
                    .ToList()))
            // Неизвестный исполнитель — в конце.
            .OrderBy(artist => artist.Name.Length == 0 ? 1 : 0)
            .ThenBy(artist => artist.Name, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
}

internal enum LibrarySort
{
    Artist,
    Album,
    YearNewest,
    Plays
}

internal static class LibrarySorter
{
    // Альбомы без исполнителя, названия или года всегда в конце: пустое значение не должно выходить в начало списка.
    public static List<T> Sort<T>(
        IEnumerable<T> items, LibrarySort sort, Func<T, string> artist, Func<T, string> album, Func<T, int> year, Func<T, int> plays)
    {
        IOrderedEnumerable<T> ordered = sort switch
        {
            LibrarySort.Album => items.OrderBy(item => album(item).Length == 0 ? 1 : 0)
                .ThenBy(album, StringComparer.CurrentCultureIgnoreCase),
            LibrarySort.YearNewest => items.OrderBy(item => year(item) > 0 ? 0 : 1)
                .ThenByDescending(year),
            LibrarySort.Plays => items.OrderByDescending(plays),
            _ => items.OrderBy(item => artist(item).Length == 0 ? 1 : 0)
                .ThenBy(artist, StringComparer.CurrentCultureIgnoreCase)
        };

        return ordered
            .ThenBy(artist, StringComparer.CurrentCultureIgnoreCase)
            .ThenBy(album, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
    }
}
