// SPDX-License-Identifier: GPL-3.0-or-later
using System.Text;
using System.Text.Json;
using AiDialogueMod.Models;

namespace AiDialogueMod.Services;

/// <summary>Прочитанный и обрезанный по лимиту документ лора.</summary>
public sealed record LoreDocument(string Id, string Text, bool Truncated);

/// <summary>
/// Работа с оглавлением <c>Lore/index.json</c> и безопасное чтение <c>.md</c>-файлов лора
/// (Read-on-Demand). Защита от Path Traversal: топик обязан быть в оглавлении, а итоговый
/// путь после <see cref="Path.GetFullPath(string)"/> — лежать внутри корня лора.
/// </summary>
public sealed class LoreIndexService
{
    private readonly string _loreRoot;
    private readonly string _indexPath;
    private readonly ModConfig _config;
    private readonly Action<string> _log;
    private readonly object _gate = new();

    private List<LoreIndexEntry> _index = [];
    private bool _loaded;

    /// <summary>Создаёт сервис для папки лора <paramref name="loreRoot"/> (обычно <c>Mods/AiDialogueMod/Lore</c>).</summary>
    public LoreIndexService(ModConfig config, string loreRoot, Action<string>? log = null)
    {
        _config = config ?? throw new ArgumentNullException(nameof(config));
        if (string.IsNullOrWhiteSpace(loreRoot)) throw new ArgumentException("loreRoot is required", nameof(loreRoot));

        _loreRoot = Path.GetFullPath(loreRoot);
        _indexPath = Path.Combine(_loreRoot, "index.json");
        _log = log ?? (_ => { });
    }

    /// <summary>Абсолютный путь к корню лора.</summary>
    public string LoreRoot => _loreRoot;

    /// <summary>Загружает (и кэширует) оглавление. При ошибке возвращает пустой список и пишет в лог.</summary>
    public IReadOnlyList<LoreIndexEntry> LoadIndex(bool forceReload = false)
    {
        lock (_gate)
        {
            if (_loaded && !forceReload) return _index;
            _loaded = true;
            _index = ReadIndexUnsafe();
            return _index;
        }
    }

    /// <summary>
    /// Текст оглавления для system-промпта: строки <c>- id | tags</c>.
    /// Детерминирован, чтобы не ломать KV-кэш llama-server.
    /// </summary>
    public string BuildIndexForPrompt()
    {
        IReadOnlyList<LoreIndexEntry> index = LoadIndex();
        if (index.Count == 0) return "(оглавление лора пусто)";

        var sb = new StringBuilder();
        foreach (LoreIndexEntry entry in index)
        {
            sb.Append("- ").Append(entry.Id);
            if (!string.IsNullOrWhiteSpace(entry.Tags)) sb.Append(" | ").Append(entry.Tags.Trim());
            sb.Append('\n');
        }
        return sb.ToString().TrimEnd();
    }

    /// <summary>
    /// Проверяет, что запрошенный моделью топик есть в оглавлении (регистронезависимо),
    /// и возвращает его канонический id.
    /// </summary>
    public bool TryResolveTopic(string? requestedId, out string canonicalId)
    {
        canonicalId = string.Empty;
        string? normalized = NormalizeTopicId(requestedId);
        if (normalized is null) return false;

        foreach (LoreIndexEntry entry in LoadIndex())
        {
            if (string.Equals(entry.Id, normalized, StringComparison.OrdinalIgnoreCase))
            {
                canonicalId = entry.Id;
                return true;
            }
        }
        return false;
    }

    /// <summary>
    /// Читает запрошенные топики: не больше <paramref name="maxFiles"/> (по умолчанию
    /// <see cref="ModConfig.LoreMaxFilesPerTurn"/>), каждый файл — не длиннее
    /// <see cref="ModConfig.LoreMaxCharsPerFile"/> символов. Неизвестные/небезопасные id
    /// пропускаются с записью в лог.
    /// </summary>
    public IReadOnlyList<LoreDocument> ReadTopics(IEnumerable<string>? requestedIds, int? maxFiles = null)
    {
        var result = new List<LoreDocument>();
        if (requestedIds is null) return result;

        int limit = Math.Max(1, maxFiles ?? _config.LoreMaxFilesPerTurn);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (string raw in requestedIds)
        {
            if (result.Count >= limit) break;

            if (!TryResolveTopic(raw, out string canonical))
            {
                _log($"[lore] топик '{raw}' отсутствует в index.json — пропуск");
                continue;
            }
            if (!seen.Add(canonical)) continue;

            if (!TryResolveMarkdownPath(canonical, out string path))
            {
                _log($"[lore] недопустимый путь для топика '{raw}' — пропуск");
                continue;
            }
            if (!File.Exists(path))
            {
                _log($"[lore] файл топика '{canonical}' не найден: {path}");
                continue;
            }

            try
            {
                (string text, bool truncated) = ReadCapped(path, _config.LoreMaxCharsPerFile);
                if (string.IsNullOrWhiteSpace(text))
                {
                    _log($"[lore] файл топика '{canonical}' пуст");
                    continue;
                }
                result.Add(new LoreDocument(canonical, text, truncated));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _log($"[lore] не удалось прочитать '{canonical}': {ex.Message}");
            }
        }

        return result;
    }

    // ------------------------------------------------------------------ internals

    private List<LoreIndexEntry> ReadIndexUnsafe()
    {
        if (!File.Exists(_indexPath))
        {
            _log($"[lore] {_indexPath} не найден — лор недоступен");
            return [];
        }

        try
        {
            string json = File.ReadAllText(_indexPath, Encoding.UTF8);
            List<LoreIndexEntry>? entries =
                JsonSerializer.Deserialize<List<LoreIndexEntry>>(json, LlmJsonOptions.Read);
            if (entries is null) return [];

            var result = new List<LoreIndexEntry>(entries.Count);
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (LoreIndexEntry entry in entries)
            {
                if (string.IsNullOrWhiteSpace(entry.Id)) continue;
                string id = entry.Id.Trim().Replace('\\', '/');
                if (!seen.Add(id)) continue;
                result.Add(new LoreIndexEntry { Id = id, Tags = entry.Tags ?? string.Empty });
            }
            return result;
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            _log($"[lore] не удалось разобрать index.json: {ex.Message}");
            return [];
        }
    }

    /// <summary>Нормализует id топика и отсеивает подозрительные символы/последовательности.</summary>
    private static string? NormalizeTopicId(string? requestedId)
    {
        if (string.IsNullOrWhiteSpace(requestedId)) return null;

        string s = requestedId.Trim().Replace('\\', '/').TrimStart('/');
        while (s.Contains("//", StringComparison.Ordinal))
            s = s.Replace("//", "/", StringComparison.Ordinal);

        if (s.Length == 0 || s.Length > 200) return null;
        if (s.Contains("..", StringComparison.Ordinal)) return null;
        if (s.Contains(':')) return null;

        foreach (char ch in s)
        {
            if (!(char.IsLetterOrDigit(ch) || ch is '_' or '-' or '/' or '.')) return null;
        }

        if (s.EndsWith(".md", StringComparison.OrdinalIgnoreCase)) s = s[..^3];
        return s.Length == 0 ? null : s;
    }

    /// <summary>Собирает путь к <c>.md</c> и проверяет, что он не выходит за корень лора.</summary>
    private bool TryResolveMarkdownPath(string canonicalId, out string fullPath)
    {
        fullPath = string.Empty;

        string relative = canonicalId.Replace('/', Path.DirectorySeparatorChar) + ".md";
        string candidate;
        try
        {
            candidate = Path.GetFullPath(Path.Combine(_loreRoot, relative));
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }

        string rootWithSeparator = _loreRoot.EndsWith(Path.DirectorySeparatorChar)
            ? _loreRoot
            : _loreRoot + Path.DirectorySeparatorChar;

        if (!candidate.StartsWith(rootWithSeparator, StringComparison.OrdinalIgnoreCase)) return false;
        if (candidate.Length <= rootWithSeparator.Length) return false;

        fullPath = candidate;
        return true;
    }

    /// <summary>Читает не больше <paramref name="maxChars"/> символов, не разрывая суррогатную пару.</summary>
    private static (string Text, bool Truncated) ReadCapped(string path, int maxChars)
    {
        using var reader = new StreamReader(path, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        var buffer = new char[maxChars + 1];

        int total = 0;
        while (total < buffer.Length)
        {
            int read = reader.Read(buffer, total, buffer.Length - total);
            if (read <= 0) break;
            total += read;
        }

        bool truncated = total > maxChars;
        int take = Math.Min(total, maxChars);
        if (truncated && take > 0 && char.IsHighSurrogate(buffer[take - 1])) take--;

        string text = new string(buffer, 0, take)
            .Replace("\r\n", "\n", StringComparison.Ordinal)
            .Replace('\r', '\n')
            .Trim();
        if (truncated) text += "…";
        return (text, truncated);
    }
}
