// SPDX-License-Identifier: GPL-3.0-or-later
using System.Numerics;
using System.Text;
using Meitou.Data.Ui;
using Meitou.Game.Host.Input;
using Meitou.Game.Ui;

namespace AiDialogueMod.Meitou;

/// <summary>
/// Окно диалога в интерфейсе Meitou: overlay-вклад в слот <see cref="UiSlots.Overlay"/>
/// (история реплик с прокруткой, статус «Собеседник думает...», поле ввода, кнопки
/// «Отправить» / «Закончить разговор») плюс перехват клавиши V («м» в русской раскладке)
/// для начала разговора с выбранным NPC.
/// </summary>
public sealed class DialogueWindowExtension : IUiExtension
{
    /// <summary>Id расширения (префикс ключей стилей/действий).</summary>
    public const string ExtensionId = "AiDialogueMod";

    private const string Font = "Kenshi_StandardFont_Medium";

    private const float WindowWidth = 780f;
    private const float WindowHeight = 540f;

    // Геометрия области истории (прокручиваемого списка реплик).
    private const string HistoryNodeId = "ai-dialogue-history";
    private const float HistoryMargin = 16f;
    private const float HistoryTop = 54f;
    private const float HistoryHeight = 372f;
    private const float HistoryPadding = 8f;
    private const float HistoryBarWidth = 16f;
    private const int MaxVisibleHistoryLines = 240;

    private readonly DialogueHost _host;
    private readonly Action<string> _log;

    private UiRegistration? _registration;

    private string _stylePanel = string.Empty;
    private string _styleTitle = string.Empty;
    private string _styleHistory = string.Empty;
    private string _styleHistoryLine = string.Empty;
    private string _styleStatus = string.Empty;
    private string _styleInput = string.Empty;
    private string _styleInputText = string.Empty;
    private string _styleButton = string.Empty;

    private string _actionSend = string.Empty;
    private string _actionEnd = string.Empty;
    private string _actionInput = string.Empty;

    // Отслеживание изменений истории для автопрокрутки вниз.
    private int _historyRenderedLines = -1;
    private string _historyLastText = string.Empty;

    public DialogueWindowExtension(DialogueHost host, Action<string>? log = null)
    {
        _host = host ?? throw new ArgumentNullException(nameof(host));
        _log = log ?? (_ => { });
    }

    /// <inheritdoc/>
    public string Id => ExtensionId;

    /// <inheritdoc/>
    public void Register(UiRegistration registration)
    {
        ArgumentNullException.ThrowIfNull(registration);
        _registration = registration;

        // ---- стили
        _stylePanel = registration.RegisterStyle("panel", new UiStyle
        {
            Background = new Vector4(0.075f, 0.07f, 0.062f, 0.95f),
            Text = new Vector4(0.90f, 0.87f, 0.80f, 1f),
        });

        _styleTitle = registration.RegisterStyle("title", new UiStyle
        {
            Background = new Vector4(0.13f, 0.115f, 0.09f, 0.95f),
            Text = new Vector4(0.96f, 0.86f, 0.58f, 1f),
            TextScale = 1.15f,
            TextAlign = "Left VCenter",
            TextPadding = new UiInsets(10, 0, 10, 0),
        });

        _styleHistory = registration.RegisterStyle("history", new UiStyle
        {
            Background = new Vector4(0.045f, 0.042f, 0.038f, 0.85f),
            Text = new Vector4(0.90f, 0.88f, 0.82f, 1f),
            TextAlign = "Left Top",
        });

        // Строка истории: без фона, без отступов — фон и отступы даёт сам ScrollView.
        _styleHistoryLine = registration.RegisterStyle("history-line", new UiStyle
        {
            Background = new Vector4(0f, 0f, 0f, 0f),
            Text = new Vector4(0.90f, 0.88f, 0.82f, 1f),
            TextAlign = "Left VCenter",
            TextPadding = new UiInsets(0, 0, 0, 0),
        });

        _styleStatus = registration.RegisterStyle("status", new UiStyle
        {
            Background = new Vector4(0f, 0f, 0f, 0f),
            Text = new Vector4(0.72f, 0.68f, 0.58f, 1f),
            TextAlign = "Left VCenter",
            TextPadding = new UiInsets(4, 0, 4, 0),
        });

        _styleInput = registration.RegisterStyle("input", new UiStyle
        {
            Background = new Vector4(0.14f, 0.13f, 0.11f, 0.95f),
            Text = new Vector4(0.96f, 0.94f, 0.89f, 1f),
            TextAlign = "Left VCenter",
            TextPadding = new UiInsets(8, 4, 8, 4),
        });

        // Видимый текст поля ввода (обрезанный «хвост» строки поверх нативного EditBox).
        _styleInputText = registration.RegisterStyle("input-text", new UiStyle
        {
            Background = new Vector4(0f, 0f, 0f, 0f),
            Text = new Vector4(0.96f, 0.94f, 0.89f, 1f),
            TextAlign = "Left VCenter",
            TextPadding = new UiInsets(8, 4, 8, 4),
        });

        _styleButton = registration.RegisterStyle("button", new UiStyle
        {
            Background = new Vector4(0.22f, 0.185f, 0.13f, 0.95f),
            Text = new Vector4(0.95f, 0.90f, 0.78f, 1f),
            Hover = new Vector4(0.31f, 0.26f, 0.17f, 1f),
            Active = new Vector4(0.40f, 0.33f, 0.21f, 1f),
            Disabled = new Vector4(0.13f, 0.12f, 0.10f, 0.8f),
            TextAlign = "HCenter VCenter",
            TextPadding = new UiInsets(6, 2, 6, 2),
        });

        // ---- действия
        _actionSend = registration.RegisterAction("send", _ => _host.OnSend());
        _actionEnd = registration.RegisterAction("end", _ => _host.OnEnd());
        _actionInput = registration.RegisterAction("input", OnInputAction);

        // ---- клавиша начала разговора (до игровых привязок, поэтому V не конфликтует с PushToTalk)
        registration.AddKeyInput(OnKeyInput);

        // ---- окно поверх HUD/игровых окон
        registration.Contribute(UiSlots.Overlay, Build, order: 100);

        _log("[ui] window registered");
    }

    private void OnInputAction(UiActionContext context)
    {
        try
        {
            switch (context.Kind)
            {
                case UiEventKind.Text:
                case UiEventKind.Submit:
                    _host.OnInputChanged(context.Text ?? string.Empty);
                    if (context.Kind == UiEventKind.Submit) _host.OnSend();
                    break;

                case UiEventKind.Press:
                    _host.OnInputChanged(context.Text ?? string.Empty);
                    break;
            }
        }
        catch (Exception ex)
        {
            _log($"[ui] input action: {ex.Message}");
        }
    }

    private bool OnKeyInput(UiKeyInput input)
    {
        try
        {
            return _host.TryStartFromKey(input);
        }
        catch (Exception ex)
        {
            _log($"[ui] key input: {ex.Message}");
            return false;
        }
    }

    // ------------------------------------------------------------------ окно

    private UiNode Build(UiFrameContext frame)
    {
        DialogueUiSnapshot snap = _host.State.Snapshot();
        if (!snap.IsOpen)
        {
            _historyRenderedLines = -1;
            _historyLastText = string.Empty;
            return new UiNode("ai-dialogue-hidden") { Visible = false };
        }

        float left = Math.Max(8f, (frame.Viewport.Width - WindowWidth) / 2f);
        float top = Math.Max(8f, (frame.Viewport.Height - WindowHeight) / 2f - 20f);

        var root = new UiNode("ai-dialogue-root", UiNodeKind.Panel)
        {
            Placement = new UiPlacement(WindowWidth, WindowHeight, left, top),
            Style = _stylePanel,
            Flow = UiFlow.Absolute,
            Layer = UiOverlayLayer.Popup,
        };

        // Заголовок: имя + фракция/должность
        string title = string.IsNullOrEmpty(snap.NpcMeta) ? snap.NpcName : snap.NpcName + " — " + snap.NpcMeta;
        root.Children.Add(new UiNode("ai-dialogue-title", UiNodeKind.Label)
        {
            Placement = new UiPlacement(WindowWidth - 240f, 34f, 16f, 12f),
            Style = _styleTitle,
            Text = title,
        });

        // Кнопка «Закончить разговор»
        root.Children.Add(new UiNode("ai-dialogue-end", UiNodeKind.Button)
        {
            Placement = new UiPlacement(200f, 30f, WindowWidth - 16f - 200f, 14f),
            Style = _styleButton,
            Text = "Закончить разговор",
            Action = _actionEnd,
        });

        // История реплик: прокручиваемый список (колесо мыши / полоса прокрутки),
        // по одной Label-строке на визуальную строку, в хронологическом порядке.
        root.Children.Add(BuildHistory(frame, snap));

        // Статус/ошибка
        root.Children.Add(new UiNode("ai-dialogue-status", UiNodeKind.Label)
        {
            Placement = new UiPlacement(WindowWidth - 32f, 26f, 16f, 432f),
            Style = _styleStatus,
            Text = BuildStatusText(snap),
        });

        // Поле ввода: нативный EditBox (принимает ввод), его caption скрыт (alpha=0),
        // поскольку он не обрезается/не прокручивается; видимый текст рисует Label поверх.
        const float inputWidth = WindowWidth - 32f - 170f;
        const float inputHeight = 40f;
        const float inputTop = 468f;

        root.Children.Add(new UiNode("ai-dialogue-input", UiNodeKind.TextBox)
        {
            Placement = new UiPlacement(inputWidth, inputHeight, 16f, inputTop),
            Style = _styleInput,
            Text = snap.Input,
            MaxLength = 400,
            Action = _actionInput,
            Focus = !snap.Busy,
            Enabled = !snap.Busy,
            TextColour = new Vector4(0f, 0f, 0f, 0f),
            Layer = UiOverlayLayer.Popup,
        });

        (string inputView, Vector4 inputViewColour) = BuildInputView(frame, snap, inputWidth - 16f - 12f);
        root.Children.Add(new UiNode("ai-dialogue-input-view", UiNodeKind.Label)
        {
            Placement = new UiPlacement(inputWidth, inputHeight, 16f, inputTop),
            Style = _styleInputText,
            Text = inputView,
            TextColour = inputViewColour,
            Pickable = false,
            Pointer = UiPointerEvents.None,
            Layer = UiOverlayLayer.Popup,
        });

        // Кнопка «Отправить»
        root.Children.Add(new UiNode("ai-dialogue-send", UiNodeKind.Button)
        {
            Placement = new UiPlacement(150f, inputHeight, WindowWidth - 16f - 150f, inputTop),
            Style = _styleButton,
            Text = "Отправить",
            Action = _actionSend,
            Enabled = !snap.Busy,
        });

        return root;
    }

    private static string BuildStatusText(DialogueUiSnapshot snap)
    {
        if (!string.IsNullOrWhiteSpace(snap.Error))
            return "#FF6B5B" + EscapeMarkup(snap.Error);

        if (snap.Busy) return "Собеседник думает...";
        if (snap.Ready) return "Введите реплику и нажмите Enter или «Отправить».";
        return "Загрузка...";
    }

    // ------------------------------------------------------------------ история

    /// <summary>
    /// Собирает прокручиваемую историю: ScrollView + по Label-строке на визуальную строку
    /// (в хронологическом порядке, старые сверху). Новые строки автопрокручивают список вниз.
    /// </summary>
    private UiNode BuildHistory(UiFrameContext frame, DialogueUiSnapshot snap)
    {
        float contentWidth = WindowWidth - 2f * HistoryMargin - 2f * HistoryPadding - HistoryBarWidth;

        float lineHeight = frame.Measure("Ag", Font, 1f).Y;
        if (!(lineHeight > 0f) || !float.IsFinite(lineHeight)) lineHeight = 17f;
        lineHeight = MathF.Ceiling(lineHeight);

        // Разворачиваем сообщения в плоский список визуальных строк (старые → новые).
        var lines = new List<(string StyleTag, string Text)>();
        foreach (DialogueLine line in snap.Lines)
        {
            (string tag, string prefix) = line.Kind switch
            {
                DialogueLineKind.Player => ("#9FD3FF", "Вы: "),
                DialogueLineKind.Npc => ("#F2E6C9", snap.NpcName + ": "),
                DialogueLineKind.Error => ("#FF6B5B", "! "),
                _ => ("#B9B09A", "• "),
            };

            string body = EscapeMarkup(line.Text);
            float prefixWidth = frame.Measure(prefix, Font, 1f).X;
            List<string> wrapped = WrapText(frame, body, Math.Max(120f, contentWidth - prefixWidth - 8f), 60);

            for (int k = 0; k < wrapped.Count; k++)
            {
                string text = k == 0 ? prefix + wrapped[k] : "    " + wrapped[k];
                lines.Add((tag, text));
            }
        }

        // Оставляем только последние MaxVisibleHistoryLines строк (самые свежие).
        int skipped = Math.Max(0, lines.Count - MaxVisibleHistoryLines);
        int visibleCount = lines.Count - skipped;

        var history = new UiNode(HistoryNodeId, UiNodeKind.ScrollView)
        {
            Placement = new UiPlacement(WindowWidth - 2f * HistoryMargin, HistoryHeight, HistoryMargin, HistoryTop),
            Style = _styleHistory,
            Flow = UiFlow.Column,
            Padding = HistoryPadding,
            ScrollBar = true,
            ScrollStep = lineHeight * 3f,
            Layer = UiOverlayLayer.Popup,
        };

        for (int i = 0; i < visibleCount; i++)
        {
            (string tag, string text) = lines[skipped + i];
            history.Children.Add(new UiNode($"ai-dialogue-history-line-{i}", UiNodeKind.Label)
            {
                Placement = new UiPlacement(contentWidth, lineHeight, 0f, 0f),
                Style = _styleHistoryLine,
                Text = tag + text,
                Pickable = false,
                Pointer = UiPointerEvents.None,
                Layer = UiOverlayLayer.Popup,
            });
        }

        // При появлении новых строк прокручиваем вниз (ScrollView сам зажмёт offset в [0..max]).
        string lastText = snap.Lines.Count > 0 ? snap.Lines[^1].Text : string.Empty;
        if (visibleCount != _historyRenderedLines || !string.Equals(lastText, _historyLastText, StringComparison.Ordinal))
        {
            _historyRenderedLines = visibleCount;
            _historyLastText = lastText;
            try { _registration?.ScrollTo(HistoryNodeId, 1e9f); }
            catch (Exception ex) { _log($"[ui] scroll: {ex.Message}"); }
        }

        return history;
    }

    /// <summary>
    /// Текст поля ввода: если строка не помещается по ширине, показываем только её «хвост»
    /// (место ввода курсора), с многоточием в начале; при пустом поле — подсказку.
    /// </summary>
    private static (string Text, Vector4 Colour) BuildInputView(UiFrameContext frame, DialogueUiSnapshot snap, float maxWidth)
    {
        Vector4 normal = new(0.96f, 0.94f, 0.89f, 1f);
        Vector4 hint = new(0.52f, 0.50f, 0.45f, 1f);

        if (string.IsNullOrEmpty(snap.Input))
        {
            return snap.Busy ? (string.Empty, hint) : ("Напишите реплику…", hint);
        }

        const string caret = "|";
        string text = snap.Input;

        float Width(string s) => frame.Measure(s, Font, 1f).X;

        if (Width(text + caret) <= maxWidth || maxWidth <= 0f)
            return (EscapeMarkup(text) + caret, normal);

        const string ellipsis = "…";
        int lo = 0;
        int hi = text.Length;
        while (lo < hi)
        {
            int mid = (lo + hi + 1) / 2;
            string candidate = ellipsis + text[^mid..];
            if (Width(candidate + caret) <= maxWidth) lo = mid;
            else hi = mid - 1;
        }

        if (lo <= 0) return (caret, normal);
        // Не разрезаем суррогатную пару.
        if (lo < text.Length && char.IsLowSurrogate(text[^lo])) lo++;
        return (ellipsis + EscapeMarkup(text[^lo..]) + caret, normal);
    }

    /// <summary>Разбивает текст на строки по ширине (измеряя кандидатов через <paramref name="frame"/>).</summary>
    private static List<string> WrapText(UiFrameContext frame, string text, float maxWidth, int maxLines)
    {
        var result = new List<string>();
        if (maxLines <= 0 || string.IsNullOrEmpty(text)) return result;

        string normalized = text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
        foreach (string rawLine in normalized.Split('\n'))
        {
            if (result.Count >= maxLines) break;

            string line = rawLine.Trim();
            if (line.Length == 0)
            {
                result.Add(string.Empty);
                continue;
            }

            var current = new StringBuilder();
            foreach (string word in line.Split(' ', StringSplitOptions.RemoveEmptyEntries))
            {
                if (current.Length == 0)
                {
                    current.Append(word);
                    continue;
                }

                string candidate = current + " " + word;
                if (frame.Measure(candidate, Font, 1f).X > maxWidth && result.Count < maxLines)
                {
                    result.Add(current.ToString());
                    current.Clear();
                    current.Append(word);
                }
                else
                {
                    current.Clear();
                    current.Append(candidate);
                }
            }

            if (current.Length > 0 && result.Count < maxLines) result.Add(current.ToString());
        }

        return result;
    }

    /// <summary>Экранирует '#' (в тексте окна это тег цвета: «##» — буквальный #) и режет слишком длинные строки.</summary>
    private static string EscapeMarkup(string text)
    {
        if (string.IsNullOrEmpty(text)) return string.Empty;
        string escaped = text.Replace("#", "##", StringComparison.Ordinal);
        return escaped.Length <= 1200 ? escaped : escaped[..1200] + "…";
    }
}
