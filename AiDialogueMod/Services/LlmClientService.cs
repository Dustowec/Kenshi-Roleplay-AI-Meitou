// SPDX-License-Identifier: GPL-3.0-or-later
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using AiDialogueMod.Models;

namespace AiDialogueMod.Services;

/// <summary>Ошибка обращения к LLM (сеть, HTTP, таймаут, некорректный ответ сервера).</summary>
public class LlmException : Exception
{
    public LlmException(string message, Exception? innerException = null) : base(message, innerException) { }
}

/// <summary>Модель вернула ответ, из которого не удалось извлечь валидный JSON.</summary>
public sealed class LlmParseException : LlmException
{
    /// <summary>Сырой (очищенный от &lt;think&gt;) текст ответа — для диагностики.</summary>
    public string RawContent { get; }

    public LlmParseException(string message, string rawContent, Exception? innerException = null)
        : base(message, innerException)
    {
        RawContent = rawContent;
    }
}

/// <summary>
/// Клиент OpenAI-совместимого эндпойнта (<c>llama-server</c>): отправка чата с
/// <c>response_format: json_object</c>, очистка &lt;think&gt;-блоков, надёжный разбор JSON,
/// а также фоновая суммаризация диалога в одно предложение.
/// </summary>
public sealed class LlmClientService : IDisposable
{
    private static readonly Regex ThinkClosed = new(
        @"<think\b[^>]*>.*?</think\s*>",
        RegexOptions.Singleline | RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex ThinkOpenToEnd = new(
        @"<think\b[^>]*>.*\z",
        RegexOptions.Singleline | RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex ThinkCloseOnly = new(
        @"</think\s*>",
        RegexOptions.Singleline | RegexOptions.IgnoreCase | RegexOptions.Compiled);

    // Gemma 4 / reasoning-формат с каналами: <|channel>thought ... <channel|>
    private static readonly Regex ChannelClosed = new(
        @"<\|channel>.*?<channel\|>",
        RegexOptions.Singleline | RegexOptions.Compiled);

    private static readonly Regex ChannelOpenToEnd = new(
        @"<\|channel>.*\z",
        RegexOptions.Singleline | RegexOptions.Compiled);

    private static readonly Regex ThinkToken = new(
        @"<\|think\|>",
        RegexOptions.Compiled);

    private static readonly Regex SpeechField = new(
        "\"speech\"\\s*:\\s*\"((?:\\\\.|[^\"\\\\])*)",
        RegexOptions.Singleline | RegexOptions.Compiled);

    private readonly ModConfig _config;
    private readonly Action<string> _log;
    private readonly HttpClient _http;

    /// <summary>Создаёт клиент. <paramref name="handler"/> нужен только для тестов.</summary>
    public LlmClientService(ModConfig config, Action<string>? log = null, HttpMessageHandler? handler = null)
    {
        _config = config ?? throw new ArgumentNullException(nameof(config));
        _log = log ?? (_ => { });
        _http = handler is null ? new HttpClient() : new HttpClient(handler);
        _http.Timeout = Timeout.InfiniteTimeSpan; // таймаут задаём на каждый запрос отдельно
    }

    /// <summary>Освобождает <see cref="HttpClient"/>.</summary>
    public void Dispose() => _http.Dispose();

    // ------------------------------------------------------------------ public API

    /// <summary>
    /// Отправляет историю сообщений и возвращает разобранный ответ модели (<see cref="LlmReply"/>).
    /// Бросает <see cref="LlmException"/> / <see cref="LlmParseException"/> при ошибках.
    /// </summary>
    public async Task<LlmReply> ChatAsync(IReadOnlyList<ChatMessage> messages, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(messages);

        string content = await CompleteJsonAsync(
            messages,
            _config.MaxTokens,
            _config.RequestTimeoutSeconds,
            cancellationToken).ConfigureAwait(false);

        return ParseReply(content);
    }

    /// <summary>
    /// Сжимает историю диалога в одно краткое предложение. Возвращает пустую строку,
    /// если модель не дала пригодного текста.
    /// </summary>
    public async Task<string> SummarizeAsync(IReadOnlyList<ChatMessage> history, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(history);

        var transcript = new StringBuilder();
        foreach (ChatMessage message in history)
        {
            if (string.Equals(message.Role, "system", StringComparison.OrdinalIgnoreCase)) continue;
            string role = message.Role switch
            {
                "assistant" => "NPC",
                "user" => "Игрок",
                _ => message.Role,
            };
            transcript.Append(role).Append(": ").AppendLine(message.Content);
        }

        string text = transcript.ToString().Trim();
        if (text.Length == 0) return string.Empty;
        if (text.Length > 6000) text = text[^6000..];

        var messages = new List<ChatMessage>
        {
            ChatMessage.System(
                "Сожми диалог NPC с игроком в одно краткое предложение на том же языке, на котором идёт диалог. " +
                "Сохрани только важные факты: что произошло, что обещано, что дано или взято, как изменилось отношение. " +
                "Ответь строго JSON-объектом вида {\"summary\": \"...\"} без пояснений и без Markdown."),
            ChatMessage.User(text),
        };

        string raw = await CompleteJsonAsync(
            messages,
            _config.SummaryMaxTokens,
            _config.SummaryTimeoutSeconds,
            cancellationToken).ConfigureAwait(false);

        return TryExtractSummary(raw) ?? string.Empty;
    }

    // ------------------------------------------------------------------ request

    private async Task<string> CompleteJsonAsync(
        IReadOnlyList<ChatMessage> messages,
        int maxTokens,
        int timeoutSeconds,
        CancellationToken cancellationToken)
    {
        var request = new ChatCompletionRequest
        {
            Model = _config.Model,
            Messages = messages.ToList(),
            Temperature = _config.Temperature,
            MaxTokens = maxTokens,
            Stream = false,
            ResponseFormat = new ResponseFormat { Type = "json_object" },
            ReasoningEffort = string.IsNullOrWhiteSpace(_config.ReasoningEffort) ? null : _config.ReasoningEffort,
            EnableThinking = _config.DisableThinking ? false : null,
            ChatTemplateKwargs = _config.DisableThinking
                ? new Dictionary<string, object?> { ["enable_thinking"] = false }
                : null,
        };

        string payload = JsonSerializer.Serialize(request, LlmJsonOptions.Write);

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(Math.Max(1, timeoutSeconds)));

        string body;
        int statusCode;
        try
        {
            using var httpContent = new StringContent(payload, Encoding.UTF8, "application/json");
            using HttpResponseMessage response = await _http
                .PostAsync(_config.ChatCompletionsUrl, httpContent, timeoutCts.Token)
                .ConfigureAwait(false);

            statusCode = (int)response.StatusCode;
            body = await response.Content.ReadAsStringAsync(timeoutCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new LlmException($"LLM: таймаут запроса ({timeoutSeconds} с) к {_config.ChatCompletionsUrl}");
        }
        catch (HttpRequestException ex)
        {
            throw new LlmException($"LLM: сетевая ошибка ({_config.ChatCompletionsUrl}): {ex.Message}", ex);
        }

        if (statusCode is < 200 or >= 300)
            throw new LlmException($"LLM HTTP {statusCode}: {Truncate(body, 300)}");

        ChatCompletionResponse? parsed;
        try
        {
            parsed = JsonSerializer.Deserialize<ChatCompletionResponse>(body, LlmJsonOptions.Read);
        }
        catch (JsonException ex)
        {
            throw new LlmException($"LLM: некорректный JSON ответа сервера: {ex.Message}", ex);
        }

        if (parsed is null) throw new LlmException("LLM: пустой ответ сервера");

        if (parsed.Error is { } error && !string.IsNullOrWhiteSpace(error.Message))
            throw new LlmException($"LLM error: {error.Message}");

        ChatChoice? choice = parsed.Choices?.FirstOrDefault();
        string? replyText = choice?.Message?.Content;
        if (string.IsNullOrEmpty(replyText))
            throw new LlmException("LLM: пустой content в ответе модели");

        if (parsed.Usage is { } usage)
            _log($"[llm] tokens: prompt={usage.PromptTokens}, completion={usage.CompletionTokens}");

        return replyText;
    }

    // ------------------------------------------------------------------ parsing helpers

    /// <summary>
    /// Убирает &lt;think&gt;...&lt;/think&gt; (закрытые и незакрытые), случайные закрывающие теги
    /// и обёртку в Markdown-код-блок. Возвращает очищенный текст.
    /// </summary>
    public static string StripThink(string? raw)
    {
        if (string.IsNullOrEmpty(raw)) return string.Empty;

        string text = ThinkClosed.Replace(raw, string.Empty);
        text = ThinkOpenToEnd.Replace(text, string.Empty);
        text = ThinkCloseOnly.Replace(text, string.Empty);
        text = ChannelClosed.Replace(text, string.Empty);
        text = ChannelOpenToEnd.Replace(text, string.Empty);
        text = ThinkToken.Replace(text, string.Empty);
        text = StripCodeFence(text);
        return text.Trim();
    }

    private static string StripCodeFence(string text)
    {
        string trimmed = text.Trim();
        if (!trimmed.StartsWith("```", StringComparison.Ordinal)) return trimmed;

        int firstNewline = trimmed.IndexOf('\n');
        trimmed = firstNewline >= 0 ? trimmed[(firstNewline + 1)..] : trimmed[3..];

        int lastFence = trimmed.LastIndexOf("```", StringComparison.Ordinal);
        if (lastFence >= 0) trimmed = trimmed[..lastFence];

        return trimmed.Trim();
    }

    /// <summary>Перебирает сбалансированные JSON-объекты верхнего уровня в произвольном тексте.</summary>
    private static IEnumerable<string> EnumerateJsonObjects(string text)
    {
        for (int start = 0; start < text.Length; start++)
        {
            if (text[start] != '{') continue;

            int depth = 0;
            bool inString = false;
            bool escaped = false;

            for (int i = start; i < text.Length; i++)
            {
                char ch = text[i];

                if (inString)
                {
                    if (escaped)
                    {
                        escaped = false;
                    }
                    else if (ch == '\\')
                    {
                        escaped = true;
                    }
                    else if (ch == '"')
                    {
                        inString = false;
                    }
                    continue;
                }

                if (ch == '"')
                {
                    inString = true;
                }
                else if (ch == '{')
                {
                    depth++;
                }
                else if (ch == '}')
                {
                    depth--;
                    if (depth == 0)
                    {
                        yield return text.Substring(start, i - start + 1);
                        break;
                    }
                }
            }
        }
    }

    /// <summary>
    /// Разбирает ответ модели: чистит &lt;think&gt;, ищет валидный JSON-объект и
    /// десериализует его в <see cref="LlmReply"/>. Бросает <see cref="LlmParseException"/>,
    /// если пригодного JSON нет.
    /// </summary>
    public static LlmReply ParseReply(string rawContent)
    {
        string cleaned = StripThink(rawContent);
        if (string.IsNullOrWhiteSpace(cleaned))
            throw new LlmParseException("LLM: пустой ответ после очистки от <think>", rawContent);

        foreach (string json in EnumerateJsonObjects(cleaned))
        {
            try
            {
                LlmReply? reply = JsonSerializer.Deserialize<LlmReply>(json, LlmJsonOptions.Read);
                if (reply is not null) return reply;
            }
            catch (JsonException)
            {
                // пробуем следующий объект
            }
        }

        // Ответ мог оборваться по max_tokens посреди JSON — спасаем хотя бы speech.
        LlmReply? partial = TryParseTruncatedReply(cleaned);
        if (partial is not null) return partial;

        throw new LlmParseException($"LLM: не удалось извлечь валидный JSON из ответа: {Truncate(cleaned, 200)}", cleaned);
    }

    /// <summary>
    /// Достаёт speech и/или action из оборванного JSON (ответ упёрся в лимит токенов).
    /// Поля action/action_params идут в схеме раньше speech, поэтому при обрыве они обычно целы.
    /// </summary>
    private static LlmReply? TryParseTruncatedReply(string cleaned)
    {
        string? speech = null;
        Match speechMatch = SpeechField.Match(cleaned);
        if (speechMatch.Success)
        {
            string raw = speechMatch.Groups[1].Value;
            try
            {
                speech = JsonSerializer.Deserialize<string>("\"" + raw + "\"", LlmJsonOptions.Read) ?? raw;
            }
            catch (JsonException)
            {
                speech = raw;
            }
        }

        string? action = MatchStringField(cleaned, "action");
        var actionParams = new LlmActionParams
        {
            ItemId = MatchStringField(cleaned, "item_id"),
            Count = MatchIntField(cleaned, "count"),
            RelationDelta = MatchIntField(cleaned, "relation_delta"),
            FineAmount = MatchIntField(cleaned, "fine_amount"),
            BountyDelta = MatchIntField(cleaned, "bounty_delta"),
            SentenceHours = MatchIntField(cleaned, "sentence_hours"),
        };

        bool hasSpeech = !string.IsNullOrWhiteSpace(speech);
        bool hasAction = !string.IsNullOrWhiteSpace(action) && !string.Equals(action.Trim(), "none", StringComparison.OrdinalIgnoreCase);
        if (!hasSpeech && !hasAction) return null;

        return new LlmReply
        {
            Speech = hasSpeech ? speech!.Trim() : null,
            NeedLore = [],
            Action = string.IsNullOrWhiteSpace(action) ? "none" : action.Trim(),
            ActionParams = actionParams,
        };
    }

    private static string? MatchStringField(string text, string field)
    {
        Match match = Regex.Match(text, "\"" + Regex.Escape(field) + "\"\\s*:\\s*(?:\"([^\"]*)\"|null)", RegexOptions.Singleline);
        if (!match.Success) return null;
        return match.Groups[1].Success ? match.Groups[1].Value : null;
    }

    private static int? MatchIntField(string text, string field)
    {
        Match match = Regex.Match(text, "\"" + Regex.Escape(field) + "\"\\s*:\\s*(-?\\d+)", RegexOptions.Singleline);
        return match.Success && int.TryParse(match.Groups[1].Value, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out int value)
            ? value
            : null;
    }

    /// <summary>Достаёт поле <c>summary</c> из ответа суммаризации; при неудаче пробует взять первую строку текста.</summary>
    public static string? TryExtractSummary(string rawContent)
    {
        string cleaned = StripThink(rawContent);
        if (string.IsNullOrWhiteSpace(cleaned)) return null;

        foreach (string json in EnumerateJsonObjects(cleaned))
        {
            try
            {
                using JsonDocument doc = JsonDocument.Parse(json);
                if (doc.RootElement.ValueKind != JsonValueKind.Object) continue;

                foreach (JsonProperty property in doc.RootElement.EnumerateObject())
                {
                    if (!string.Equals(property.Name, "summary", StringComparison.OrdinalIgnoreCase)) continue;
                    if (property.Value.ValueKind != JsonValueKind.String) continue;

                    string? value = property.Value.GetString();
                    if (!string.IsNullOrWhiteSpace(value)) return value.Trim();
                }
            }
            catch (JsonException)
            {
                // пробуем следующий объект
            }
        }

        if (cleaned.StartsWith('{')) return null;

        string line = cleaned
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .FirstOrDefault() ?? string.Empty;

        return string.IsNullOrWhiteSpace(line) ? null : Truncate(line, 400);
    }

    private static string Truncate(string? text, int max)
    {
        if (string.IsNullOrEmpty(text)) return string.Empty;
        return text.Length <= max ? text : text[..max] + "…";
    }
}
