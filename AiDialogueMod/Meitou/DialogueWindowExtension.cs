// SPDX-License-Identifier: GPL-3.0-or-later
using System.Numerics;
using System.Text;
using Meitou.Data.Ui;
using Meitou.Game.Host.Input;
using Meitou.Game.Ui;

namespace AiDialogueMod.Meitou;

/// <summary>
/// Окно диалога в интерфейсе Meitou: overlay-вклад в слот <see cref="UiSlots.Overlay"/>
/// (история реплик, статус «Собеседник думает...», поле ввода, кнопки «Отправить» / «Закончить разговор»)
/// плюс перехват клавиши V («м» в русской раскладке) для начала разговора с выбранным NPC.
/// </summary>
public sealed class DialogueWindowExtension : IUiExtension
{
    /// <summary>Id расширения (префикс ключей стилей/действий).</summary>
    public const string ExtensionId = "AiDialogueMod";

    private const string Font = "Kenshi_StandardFont_Medium";

    private const float WindowWidth = 780f;
    private const float WindowHeight = 540f;
    private const int MaxHistoryLines = 15;

    private readonly DialogueHost _host;
    private readonly Action<string> _log;

    private string _stylePanel = string.Empty;
    private string _styleTitle = string.Empty;
    private string _styleHistory = string.Empty;
    private string _styleStatus = string.Empty;
    private string _styleInput = string.Empty;
    private string _styleButton = string.Empty;

    private string _actionSend = string.Empty;
    private string _actionEnd = string.Empty;
    private string _actionInput = string.Empty;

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
            TextPadding = new UiInsets(10, 8, 10, 8),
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
        if (!snap.IsOpen) return new UiNode("ai-dialogue-hidden") { Visible = false };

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

        // История реплик
        root.Children.Add(new UiNode("ai-dialogue-history", UiNodeKind.Label)
        {
            Placement = new UiPlacement(WindowWidth - 32f, 372f, 16f, 54f),
            Style = _styleHistory,
            Text = BuildHistoryText(frame, snap, WindowWidth - 32f - 22f),
        });

        // Статус/ошибка
        root.Children.Add(new UiNode("ai-dialogue-status", UiNodeKind.Label)
        {
            Placement = new UiPlacement(WindowWidth - 32f, 26f, 16f, 432f),
            Style = _styleStatus,
            Text = BuildStatusText(snap),
        });

        // Поле ввода
        root.Children.Add(new UiNode("ai-dialogue-input", UiNodeKind.TextBox)
        {
            Placement = new UiPlacement(WindowWidth - 32f - 170f, 40f, 16f, 468f),
            Style = _styleInput,
            Text = snap.Input,
            MaxLength = 400,
            Action = _actionInput,
            Focus = !snap.Busy,
            Enabled = !snap.Busy,
        });

        // Кнопка «Отправить»
        root.Children.Add(new UiNode("ai-dialogue-send", UiNodeKind.Button)
        {
            Placement = new UiPlacement(150f, 40f, WindowWidth - 16f - 150f, 468f),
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

    private static string BuildHistoryText(UiFrameContext frame, DialogueUiSnapshot snap, float maxWidth)
    {
        var collected = new List<string>(); // строки от новых к старым, затем развернём

        for (int i = snap.Lines.Count - 1; i >= 0 && collected.Count < MaxHistoryLines; i--)
        {
            DialogueLine line = snap.Lines[i];
            (string tag, string prefix) = line.Kind switch
            {
                DialogueLineKind.Player => ("#9FD3FF", "Вы: "),
                DialogueLineKind.Npc => ("#F2E6C9", snap.NpcName + ": "),
                DialogueLineKind.Error => ("#FF6B5B", "! "),
                _ => ("#B9B09A", "• "),
            };

            int remaining = MaxHistoryLines - collected.Count;
            string body = EscapeMarkup(line.Text);

            float prefixWidth = frame.Measure(prefix, Font, 1f).X;
            var wrapped = WrapText(frame, body, Math.Max(120f, maxWidth - prefixWidth - 8f), remaining);

            for (int k = 0; k < wrapped.Count; k++)
            {
                string text = k == 0 ? prefix + wrapped[k] : "    " + wrapped[k];
                collected.Add(tag + text);
            }
        }

        collected.Reverse();
        return string.Join("\n", collected);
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
