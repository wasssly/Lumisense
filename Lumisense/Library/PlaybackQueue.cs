using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace Lumisense;

// Очередь "Играть следующим" — временная вставка перед обычным продолжением плейлиста.
// Сам плейлист не меняет; когда опустеет, воспроизведение идёт как было бы без неё.
public sealed class PlaybackQueue
{
    private readonly List<string> _items = new();
    private List<string>? _orderBeforeSort;

    public IReadOnlyList<string> Items => _items;
    public int Count => _items.Count;

    public event Action? Changed;

    // Порядок paths сохраняется как есть в начале очереди (InsertRange, а не Insert по
    // одному, что дало бы обратный порядок).
    public void PlayNext(IEnumerable<string> paths)
    {
        var list = paths as IList<string> ?? paths.ToList();
        if (list.Count == 0) return;

        _orderBeforeSort?.InsertRange(0, list);
        _items.InsertRange(0, list);
        Changed?.Invoke();
    }

    public void AddToEnd(IEnumerable<string> paths)
    {
        var list = paths as IList<string> ?? paths.ToList();
        if (list.Count == 0) return;

        _orderBeforeSort?.AddRange(list);
        _items.AddRange(list);
        Changed?.Invoke();
    }

    public string? PeekNext() => _items.Count > 0 ? _items[0] : null;

    // Единственная точка реального потребления очереди при воспроизведении. Быстрая прокрутка зажатой
    // клавишей её не использует (см. CommitPendingHotkeyTrackStep), чтобы не съедать непроигранные элементы.
    public string? PopNext()
    {
        if (_items.Count == 0) return null;

        string next = _items[0];
        RemoveAt(0);
        return next;
    }

    public void RemoveAt(int index, string? expectedPath = null)
    {
        if (index < 0 || index >= _items.Count) return;
        string path = _items[index];
        if (expectedPath != null && !PlaylistPaths.Equal(path, expectedPath)) return;

        if (_orderBeforeSort != null)
        {
            // Стабильная сортировка сохраняет относительный порядок одинаковых путей.
            int occurrence = 0;
            for (int i = 0; i < index; i++)
                if (PlaylistPaths.Equal(_items[i], path)) occurrence++;

            int original = _orderBeforeSort.FindIndex(p => PlaylistPaths.Equal(p, path) && occurrence-- == 0);
            _orderBeforeSort.RemoveAt(original);
            if (_orderBeforeSort.Count == 0) _orderBeforeSort = null;
        }

        _items.RemoveAt(index);
        Changed?.Invoke();
    }

    public bool Remove(string path)
    {
        int index = PlaylistPaths.IndexOf(_items, path);
        if (index < 0) return false;

        RemoveAt(index);
        return true;
    }

    public void Clear()
    {
        if (_items.Count == 0) return;

        _items.Clear();
        _orderBeforeSort = null;
        Changed?.Invoke();
    }

    // Сортировка намеренно меняет сам FIFO-порядок, а не только внешний список: пользователь
    // видит ровно ту последовательность, в которой треки будут сыграны после текущего.
    public void SortByDisplayName(bool descending)
    {
        if (_items.Count < 2) return;

        _orderBeforeSort ??= _items.ToList();
        IEnumerable<string> ordered = descending
            ? _items.OrderByDescending(Path.GetFileNameWithoutExtension, StringComparer.OrdinalIgnoreCase)
            : _items.OrderBy(Path.GetFileNameWithoutExtension, StringComparer.OrdinalIgnoreCase);
        List<string> sorted = ordered.ToList();
        if (_items.SequenceEqual(sorted, StringComparer.OrdinalIgnoreCase)) return;

        _items.Clear();
        _items.AddRange(sorted);
        Changed?.Invoke();
    }

    public void RestoreInsertionOrder()
    {
        if (_orderBeforeSort is null) return;

        var restored = _orderBeforeSort;
        _orderBeforeSort = null;

        if (_items.SequenceEqual(restored, StringComparer.OrdinalIgnoreCase)) return;
        _items.Clear();
        _items.AddRange(restored);
        Changed?.Invoke();
    }

    // Меняет пути в очереди после переименования файлов (например, нормализации имён). Без этого PruneMissing молча
    // выбросил бы переименованные треки как пропавшие. remap возвращает исходный путь, если менять его не нужно.
    public void RemapPaths(Func<string, string> remap)
    {
        bool changed = false;
        for (int i = 0; i < _items.Count; i++)
        {
            string remapped = remap(_items[i]);
            if (string.Equals(remapped, _items[i], StringComparison.Ordinal)) continue;

            _items[i] = remapped;
            changed = true;
        }

        // Порядок до сортировки хранит те же пути: без замены «вернуть порядок добавления» потеряет переименованные.
        if (_orderBeforeSort is not null)
        {
            for (int i = 0; i < _orderBeforeSort.Count; i++)
                _orderBeforeSort[i] = remap(_orderBeforeSort[i]);
        }

        if (changed) Changed?.Invoke();
    }

    public int PruneMissing()
    {
        int removed = _items.RemoveAll(path => !File.Exists(path));
        if (removed == 0) return 0;

        if (_items.Count == 0) _orderBeforeSort = null;
        else if (_orderBeforeSort != null)
        {
            var remaining = PlaylistPaths.ToSet(_items);
            _orderBeforeSort.RemoveAll(path => !remaining.Contains(path));
        }

        Changed?.Invoke();
        return removed;
    }

    internal bool PrepareAlbum(IReadOnlyList<string> paths, string? resumePath)
    {
        if (PlaylistPaths.Equal(paths[0], resumePath)) return true;

        LoadFrom(paths.Skip(1));
        return false;
    }

    public void LoadFrom(IEnumerable<string> paths)
    {
        _items.Clear();
        _orderBeforeSort = null;
        _items.AddRange(paths);
        Changed?.Invoke();
    }
}
