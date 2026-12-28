// SPDX-License-Identifier: GPL-3.0-or-later
using System.Text;
using System.Text.Json;
using AiDialogueMod.Models;

namespace AiDialogueMod.Services;

/// <summary>
/// Долгосрочная память прохождения: <c>world_events.json</c> и <c>npcs/&lt;npc_id&gt;.json</c>.
/// Память привязана к активному сейву:
/// <list type="bullet">
///   <item>основное хранилище — <c>&lt;папка сейва&gt;/ai_memory/</c> (путь берётся из <c>world.Start.SaveFolder</c>);</item>
///   <item>резервная копия — <c>&lt;папка мода&gt;/Memory/&lt;SaveName&gt;/</c>.</item>
/// </list>
/// Все операции сериализуются через <see cref="SemaphoreSlim"/>, записи атомарные (tmp + move).
/// </summary>
public sealed class MemoryStorageService
{
    /// <summary>Имя сейва-заглушки, пока сейв не определён (новая игра).</summary>
    public const string UnsavedSaveName = "unsaved";

    private const string WorldEventsFileName = "world_events.json";
    private const string NpcsDirName = "npcs";
    private const string FactionProgressFileName = "faction_progress.json";

    /// <summary>Данные прогресса фракций игрока (выданные униформы и т.п.).</summary>
    public sealed class FactionProgress
    {
        public List<string> UniformIssuedFactions { get; set; } = new();

        /// <summary>Получил ли игрок стартовую униформу в указанной фракции.</summary>
        public bool HasUniform(string factionName) =>
            UniformIssuedFactions.Any(f => string.Equals(f, factionName, StringComparison.OrdinalIgnoreCase));

        /// <summary>Отмечает, что униформа выдана в указанной фракции.</summary>
        public void MarkUniformIssued(string factionName)
        {
            if (!HasUniform(factionName))
                UniformIssuedFactions.Add(factionName);
        }
    }

    /// <summary>Читает данные прогресса фракций (загружает при первом вызове и кэширует).</summary>
    private FactionProgress? _cachedFactionProgress;

    private async Task<FactionProgress> LoadFactionProgressAsync(CancellationToken cancellationToken)
    {
        if (_cachedFactionProgress is not null) return _cachedFactionProgress;

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            string? path = PickNewestExisting(FactionProgressPaths());
            if (path is null)
            {
                _cachedFactionProgress = new FactionProgress();
                return _cachedFactionProgress;
            }

            await using FileStream stream = File.OpenRead(path);
            FactionProgress? progress =
                await JsonSerializer.DeserializeAsync<FactionProgress>(stream, LlmJsonOptions.Read, cancellationToken).ConfigureAwait(false);
            _cachedFactionProgress = progress ?? new FactionProgress();
            return _cachedFactionProgress;
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task SaveFactionProgressAsync(FactionProgress progress, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (PrimaryMemoryDir is { } primary)
                await TryWriteAsync(primary, FactionProgressFileName, progress, cancellationToken).ConfigureAwait(false);
            await TryWriteAsync(MirrorMemoryDir, FactionProgressFileName, progress, cancellationToken).ConfigureAwait(false);
            _cachedFactionProgress = progress;
        }
        finally
        {
            _gate.Release();
        }
    }

    private List<string> FactionProgressPaths()
    {
        var paths = new List<string>(2);
        if (PrimaryMemoryDir is { } primary) paths.Add(Path.Combine(primary, FactionProgressFileName));
        paths.Add(Path.Combine(MirrorMemoryDir, FactionProgressFileName));
        return paths;
    }

    private readonly ModConfig _config;
    private readonly string _modFolder;
    private readonly Action<string> _log;
    private readonly SemaphoreSlim _gate = new(1, 1);

    private volatile string? _saveFolder;
    private volatile string _saveName = UnsavedSaveName;
    private volatile bool _unsavedUsed;

    /// <summary>Создаёт сервис. <paramref name="modFolder"/> — папка мода (для зеркального кэша).</summary>
    public MemoryStorageService(ModConfig config, string modFolder, Action<string>? log = null)
    {
        _config = config ?? throw new ArgumentNullException(nameof(config));
        if (string.IsNullOrWhiteSpace(modFolder)) throw new ArgumentException("modFolder is required", nameof(modFolder));

        _modFolder = Path.GetFullPath(modFolder);
        _log = log ?? (_ => { });
    }

    /// <summary>Имя активного сейва (имя папки сейва) или <see cref="UnsavedSaveName"/>.</summary>
    public string SaveName => _saveName;

    /// <summary>Полный путь к папке активного сейва; <c>null</c>, пока сейв не определён.</summary>
    public string? SaveFolder => _saveFolder;

    /// <summary>Основная папка памяти внутри сейва (<c>&lt;сейв&gt;/ai_memory</c>); <c>null</c> для новой игры.</summary>
    public string? PrimaryMemoryDir => _saveFolder is { Length: > 0 } folder
        ? Path.Combine(folder, "ai_memory")
        : null;

    /// <summary>Резервная папка памяти в моде (<c>&lt;мод&gt;/Memory/&lt;SaveName&gt;</c>).</summary>
    public string MirrorMemoryDir => Path.Combine(_modFolder, "Memory", SafeSegment(_saveName));

    /// <summary>
    /// Сообщает сервису папку текущего сейва (из <c>world.Start.SaveFolder</c>; <c>null</c> — новая игра).
    /// Имя сейва — последний сегмент пути.
    /// </summary>
    public void SetSaveFolder(string? saveFolder)
    {
        string? normalized = string.IsNullOrWhiteSpace(saveFolder)
            ? null
            : saveFolder.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

        string name = normalized is null
            ? UnsavedSaveName
            : SafeSegment(Path.GetFileName(normalized));
        if (string.IsNullOrEmpty(name)) name = UnsavedSaveName;

        string previousName = _saveName;
        _saveFolder = normalized;
        _saveName = name;

        // Новая игра: если в этой сессии память уже писалась в зеркало «unsaved» — переносим её в папку настоящего сейва.
        if (previousName == UnsavedSaveName && name != UnsavedSaveName && _unsavedUsed)
        {
            MigrateMirror(UnsavedSaveName, name);
            _unsavedUsed = false;
        }

        _log($"[memory] активный сейв: '{name}' (папка: {normalized ?? "нет"})");
    }

    /// <summary>Копирует файлы зеркала из одной папки сейва в другую (только отсутствующие).</summary>
    private void MigrateMirror(string fromName, string toName)
    {
        try
        {
            string fromDir = Path.Combine(_modFolder, "Memory", SafeSegment(fromName));
            string toDir = Path.Combine(_modFolder, "Memory", SafeSegment(toName));
            if (!Directory.Exists(fromDir)) return;

            Directory.CreateDirectory(toDir);
            foreach (string source in Directory.GetFiles(fromDir, "*", SearchOption.AllDirectories))
            {
                string relative = Path.GetRelativePath(fromDir, source);
                string dest = Path.Combine(toDir, relative);
                if (File.Exists(dest)) continue;

                string? parent = Path.GetDirectoryName(dest);
                if (!string.IsNullOrEmpty(parent)) Directory.CreateDirectory(parent);
                File.Copy(source, dest, overwrite: false);
            }
        }
        catch (Exception)
        {
            // перенос зеркала не критичен
        }
    }

    // ------------------------------------------------------------------ world_events.json

    /// <summary>Читает последние <paramref name="maxCount"/> мировых событий (в хронологическом порядке).</summary>
    public async Task<IReadOnlyList<WorldEvent>> ReadWorldEventsAsync(int maxCount, CancellationToken cancellationToken = default)
    {
        if (maxCount <= 0) return [];

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            List<WorldEvent> all = await LoadWorldEventsUnsafeAsync(cancellationToken).ConfigureAwait(false);
            if (all.Count > maxCount) all = all.GetRange(all.Count - maxCount, maxCount);
            return all;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Дописывает событие в <c>world_events.json</c>, оставляя не больше
    /// <see cref="ModConfig.MaxWorldEvents"/> последних записей.
    /// </summary>
    public async Task AppendWorldEventAsync(WorldEvent worldEvent, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(worldEvent);

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            List<WorldEvent> all = await LoadWorldEventsUnsafeAsync(cancellationToken).ConfigureAwait(false);
            all.Add(worldEvent);

            int max = Math.Max(1, _config.MaxWorldEvents);
            if (all.Count > max) all = all.GetRange(all.Count - max, max);

            await WriteWorldEventsUnsafeAsync(all, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    // ------------------------------------------------------------------ npcs/<id>.json

    /// <summary>Читает последние <paramref name="maxCount"/> заметок NPC.</summary>
    public async Task<IReadOnlyList<NpcNote>> ReadNpcNotesAsync(string npcId, int maxCount, CancellationToken cancellationToken = default)
    {
        if (maxCount <= 0 || string.IsNullOrWhiteSpace(npcId)) return [];

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            NpcMemoryFile memory = await LoadNpcMemoryUnsafeAsync(npcId, cancellationToken).ConfigureAwait(false);
            List<NpcNote> notes = memory.Notes;
            if (notes.Count > maxCount) return notes.GetRange(notes.Count - maxCount, maxCount);
            return notes.ToList();
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Добавляет заметку NPC. Если заметок становится больше <see cref="ModConfig.MaxNotesPerNpc"/>,
    /// самые старые сжимаются в одну общую запись «Ранее: …».
    /// </summary>
    public async Task<IReadOnlyList<NpcNote>> AddNpcNoteAsync(string npcId, int day, string summary, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(npcId)) throw new ArgumentException("npcId is required", nameof(npcId));
        if (string.IsNullOrWhiteSpace(summary)) return await ReadNpcNotesAsync(npcId, _config.MaxNotesPerNpc, cancellationToken).ConfigureAwait(false);

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            NpcMemoryFile memory = await LoadNpcMemoryUnsafeAsync(npcId, cancellationToken).ConfigureAwait(false);
            memory.NpcId = npcId;
            memory.Notes.Add(new NpcNote { Day = day, Summary = summary.Trim() });

            int max = Math.Max(1, _config.MaxNotesPerNpc);
            if (memory.Notes.Count > max)
            {
                int collapseCount = memory.Notes.Count - max + 1;
                List<NpcNote> oldest = memory.Notes.GetRange(0, collapseCount);

                int mergedDay = oldest[^1].Day;
                string merged = "Ранее: " + string.Join("; ", oldest.Select(n => n.Summary));
                merged = Truncate(merged, 800);

                memory.Notes.RemoveRange(0, collapseCount);
                memory.Notes.Insert(0, new NpcNote { Day = mergedDay, Summary = merged });
            }

            await WriteNpcMemoryUnsafeAsync(npcId, memory, cancellationToken).ConfigureAwait(false);
            return memory.Notes.ToList();
        }
        finally
        {
            _gate.Release();
        }
    }

    // ------------------------------------------------------------------ file helpers

    private List<string> WorldEventPaths()
    {
        var paths = new List<string>(2);
        if (PrimaryMemoryDir is { } primary) paths.Add(Path.Combine(primary, WorldEventsFileName));
        paths.Add(Path.Combine(MirrorMemoryDir, WorldEventsFileName));
        return paths;
    }

    private List<string> NpcPaths(string npcId)
    {
        string relative = Path.Combine(NpcsDirName, SafeSegment(npcId) + ".json");
        var paths = new List<string>(2);
        if (PrimaryMemoryDir is { } primary) paths.Add(Path.Combine(primary, relative));
        paths.Add(Path.Combine(MirrorMemoryDir, relative));
        return paths;
    }

    /// <summary>Из нескольких копий файла выбирает самую свежую существующую.</summary>
    private static string? PickNewestExisting(IReadOnlyList<string> paths)
    {
        string? best = null;
        DateTime bestTime = DateTime.MinValue;

        foreach (string path in paths)
        {
            if (!File.Exists(path)) continue;
            DateTime time = File.GetLastWriteTimeUtc(path);
            if (best is null || time > bestTime)
            {
                best = path;
                bestTime = time;
            }
        }
        return best;
    }

    private async Task<List<WorldEvent>> LoadWorldEventsUnsafeAsync(CancellationToken cancellationToken)
    {
        string? path = PickNewestExisting(WorldEventPaths());
        if (path is null) return [];

        try
        {
            await using FileStream stream = File.OpenRead(path);
            List<WorldEvent>? list =
                await JsonSerializer.DeserializeAsync<List<WorldEvent>>(stream, LlmJsonOptions.Read, cancellationToken).ConfigureAwait(false);
            return list ?? [];
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _log($"[memory] не удалось прочитать {path}: {ex.Message}");
            return [];
        }
    }

    private async Task<NpcMemoryFile> LoadNpcMemoryUnsafeAsync(string npcId, CancellationToken cancellationToken)
    {
        string? path = PickNewestExisting(NpcPaths(npcId));
        if (path is null) return new NpcMemoryFile { NpcId = npcId };

        try
        {
            await using FileStream stream = File.OpenRead(path);
            NpcMemoryFile? memory =
                await JsonSerializer.DeserializeAsync<NpcMemoryFile>(stream, LlmJsonOptions.Read, cancellationToken).ConfigureAwait(false);
            if (memory is null) return new NpcMemoryFile { NpcId = npcId };

            memory.Notes ??= [];
            return memory;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _log($"[memory] не удалось прочитать {path}: {ex.Message}");
            return new NpcMemoryFile { NpcId = npcId };
        }
    }

    /// <summary>Пишет файл во все доступные цели: основную папку сейва (если есть) и зеркало в моде.</summary>
    private async Task WriteWorldEventsUnsafeAsync(List<WorldEvent> events, CancellationToken cancellationToken)
    {
        if (PrimaryMemoryDir is { } primary)
            await TryWriteAsync(primary, WorldEventsFileName, events, cancellationToken).ConfigureAwait(false);
        await TryWriteAsync(MirrorMemoryDir, WorldEventsFileName, events, cancellationToken).ConfigureAwait(false);
    }

    private async Task WriteNpcMemoryUnsafeAsync(string npcId, NpcMemoryFile memory, CancellationToken cancellationToken)
    {
        string relative = Path.Combine(NpcsDirName, SafeSegment(npcId) + ".json");
        if (PrimaryMemoryDir is { } primary)
            await TryWriteAsync(primary, relative, memory, cancellationToken).ConfigureAwait(false);
        await TryWriteAsync(MirrorMemoryDir, relative, memory, cancellationToken).ConfigureAwait(false);
    }

    private async Task TryWriteAsync<T>(string directory, string relativePath, T value, CancellationToken cancellationToken)
    {
        try
        {
            if (_saveName == UnsavedSaveName) _unsavedUsed = true;

            string fullPath = Path.Combine(directory, relativePath);
            string? parent = Path.GetDirectoryName(fullPath);
            if (!string.IsNullOrEmpty(parent)) Directory.CreateDirectory(parent);

            string tempPath = fullPath + ".tmp";
            await using (FileStream stream = File.Create(tempPath))
            {
                await JsonSerializer.SerializeAsync(stream, value, LlmJsonOptions.Write, cancellationToken).ConfigureAwait(false);
            }
            File.Move(tempPath, fullPath, overwrite: true);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _log($"[memory] не удалось записать {Path.Combine(directory, relativePath)}: {ex.Message}");
        }
    }

    // ------------------------------------------------------------------ sanitizers

    /// <summary>Делает строку безопасным сегментом пути (убирает разделители, запрещённые символы, хвостовые точки).</summary>
    private static string SafeSegment(string value)
    {
        if (string.IsNullOrWhiteSpace(value)) return "_";

        char[] invalid = Path.GetInvalidFileNameChars();
        var sb = new StringBuilder(value.Length);

        foreach (char ch in value.Trim())
        {
            char c = ch;
            if (c is '/' or '\\' or ':' || Array.IndexOf(invalid, c) >= 0) c = '_';
            sb.Append(c);
        }

        string result = sb.ToString().Trim().TrimEnd('.', ' ');
        if (result.Length == 0 || result is "." or "..") return "_";
        if (result.Length > 100) result = result[..100];
        return result;
    }

    private static string Truncate(string? text, int max)
    {
        if (string.IsNullOrEmpty(text)) return string.Empty;
        return text.Length <= max ? text : text[..max] + "…";
    }
}
