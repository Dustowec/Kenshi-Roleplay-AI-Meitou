// SPDX-License-Identifier: GPL-3.0-or-later
namespace AiDialogueMod.Meitou;

/// <summary>Автор строки в истории диалога.</summary>
public enum DialogueLineKind
{
    Player,
    Npc,
    System,
    Error,
}

/// <summary>Одна строка истории диалога.</summary>
public sealed record DialogueLine(DialogueLineKind Kind, string Text);

/// <summary>Неизменный снимок состояния окна диалога для отрисовки на UI-потоке.</summary>
public sealed record DialogueUiSnapshot(
    bool IsOpen,
    string NpcName,
    string NpcMeta,
    bool Busy,
    bool Ready,
    string Input,
    string Error,
    IReadOnlyList<DialogueLine> Lines);

/// <summary>
/// Потокобезопасное состояние окна диалога: его меняют UI-поток (хоткей, кнопки, поле ввода),
/// игровой поток (команды) и фоновые задачи (ответы LLM), а читает UI-поток раз в кадр.
/// </summary>
public sealed class DialogueUiState
{
    private const int MaxStoredLines = 60;

    private readonly object _gate = new();
    private readonly List<DialogueLine> _lines = [];

    private bool _isOpen;
    private string _npcName = string.Empty;
    private string _npcMeta = string.Empty;
    private bool _busy;
    private bool _ready;
    private string _input = string.Empty;
    private string _error = string.Empty;

    /// <summary>Открыто ли окно диалога.</summary>
    public bool IsOpen
    {
        get { lock (_gate) return _isOpen; }
    }

    /// <summary>Идёт ли сейчас запрос к модели (окно занято).</summary>
    public bool IsBusy
    {
        get { lock (_gate) return _busy; }
    }

    /// <summary>Открывает окно под новый диалог.</summary>
    public void Open(string npcName, string npcMeta)
    {
        lock (_gate)
        {
            _isOpen = true;
            _npcName = npcName ?? string.Empty;
            _npcMeta = npcMeta ?? string.Empty;
            _busy = true;
            _ready = false;
            _input = string.Empty;
            _error = string.Empty;
            _lines.Clear();
        }
    }

    /// <summary>Обновляет имя/подпись собеседника.</summary>
    public void SetNpc(string npcName, string npcMeta)
    {
        lock (_gate)
        {
            _npcName = npcName ?? string.Empty;
            _npcMeta = npcMeta ?? string.Empty;
        }
    }

    /// <summary>Сессия начата — можно писать.</summary>
    public void SetReady()
    {
        lock (_gate)
        {
            _ready = true;
            _busy = false;
            _error = string.Empty;
        }
    }

    /// <summary>Занято/свободно (идёт запрос к модели).</summary>
    public void SetBusy(bool busy)
    {
        lock (_gate) _busy = busy;
    }

    /// <summary>Показывает ошибку в окне.</summary>
    public void SetError(string error)
    {
        lock (_gate) _error = error ?? string.Empty;
    }

    /// <summary>Добавляет строку в историю.</summary>
    public void Append(DialogueLineKind kind, string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return;

        lock (_gate)
        {
            if (!_isOpen) return;
            _lines.Add(new DialogueLine(kind, text.Trim()));
            if (_lines.Count > MaxStoredLines) _lines.RemoveRange(0, _lines.Count - MaxStoredLines);
        }
    }

    /// <summary>Поле ввода сохраняет текущий текст.</summary>
    public void SetInput(string text)
    {
        lock (_gate) _input = text ?? string.Empty;
    }

    /// <summary>Забирает текст из поля ввода и очищает его (обрезанный по краям).</summary>
    public string TakeInput()
    {
        lock (_gate)
        {
            string text = (_input ?? string.Empty).Trim();
            _input = string.Empty;
            return text;
        }
    }

    /// <summary>Закрывает окно и очищает состояние.</summary>
    public void Close()
    {
        lock (_gate)
        {
            _isOpen = false;
            _busy = false;
            _ready = false;
            _input = string.Empty;
            _error = string.Empty;
            _lines.Clear();
            _npcName = string.Empty;
            _npcMeta = string.Empty;
        }
    }

    /// <summary>Снимок для отрисовки.</summary>
    public DialogueUiSnapshot Snapshot()
    {
        lock (_gate)
        {
            return new DialogueUiSnapshot(
                _isOpen,
                _npcName,
                _npcMeta,
                _busy,
                _ready,
                _input,
                _error,
                _lines.ToArray());
        }
    }
}
