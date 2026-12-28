// SPDX-License-Identifier: GPL-3.0-or-later
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace AiDialogueMod.Models;

/// <summary>Общие опции сериализации JSON для DTO и файлов памяти.</summary>
public static class LlmJsonOptions
{
    /// <summary>Чтение: регистронезависимо, с комментариями и висячими запятыми.</summary>
    public static readonly JsonSerializerOptions Read = new()
    {
        PropertyNameCaseInsensitive = true,
        AllowTrailingCommas = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        NumberHandling = JsonNumberHandling.AllowReadingFromString,
    };

    /// <summary>Запись: с отступами, без null-полей, кириллица не экранируется.</summary>
    public static readonly JsonSerializerOptions Write = new()
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };
}

// ============================================================================================
// OpenAI Chat Completions
// ============================================================================================

/// <summary>Одно сообщение в формате Chat Completions.</summary>
public sealed class ChatMessage
{
    [JsonPropertyName("role")] public string Role { get; set; } = "user";
    [JsonPropertyName("content")] public string Content { get; set; } = string.Empty;

    public static ChatMessage System(string content) => new() { Role = "system", Content = content };
    public static ChatMessage User(string content) => new() { Role = "user", Content = content };
    public static ChatMessage Assistant(string content) => new() { Role = "assistant", Content = content };
}

/// <summary>Формат ответа (<c>response_format</c>).</summary>
public sealed class ResponseFormat
{
    [JsonPropertyName("type")] public string Type { get; set; } = "json_object";
}

/// <summary>Тело запроса к <c>/v1/chat/completions</c>.</summary>
public sealed class ChatCompletionRequest
{
    [JsonPropertyName("model")] public string Model { get; set; } = string.Empty;
    [JsonPropertyName("messages")] public List<ChatMessage> Messages { get; set; } = [];
    [JsonPropertyName("temperature")] public double Temperature { get; set; } = 0.7;
    [JsonPropertyName("max_tokens")] public int MaxTokens { get; set; } = 512;
    [JsonPropertyName("stream")] public bool Stream { get; set; }
    [JsonPropertyName("response_format")] public ResponseFormat? ResponseFormat { get; set; }
    [JsonPropertyName("reasoning_effort")] public string? ReasoningEffort { get; set; }

    /// <summary>Дублирующий флаг отключения размышлений для сборок llama-server, читающих его на верхнем уровне.</summary>
    [JsonPropertyName("enable_thinking")] public bool? EnableThinking { get; set; }

    [JsonPropertyName("chat_template_kwargs")] public Dictionary<string, object?>? ChatTemplateKwargs { get; set; }
}

/// <summary>Ответ <c>/v1/chat/completions</c>.</summary>
public sealed class ChatCompletionResponse
{
    [JsonPropertyName("id")] public string? Id { get; set; }
    [JsonPropertyName("choices")] public List<ChatChoice>? Choices { get; set; }
    [JsonPropertyName("usage")] public ChatUsage? Usage { get; set; }
    [JsonPropertyName("error")] public ApiError? Error { get; set; }
}

/// <summary>Вариант ответа модели.</summary>
public sealed class ChatChoice
{
    [JsonPropertyName("index")] public int Index { get; set; }
    [JsonPropertyName("message")] public ChatMessage? Message { get; set; }
    [JsonPropertyName("finish_reason")] public string? FinishReason { get; set; }
}

/// <summary>Статистика токенов.</summary>
public sealed class ChatUsage
{
    [JsonPropertyName("prompt_tokens")] public int PromptTokens { get; set; }
    [JsonPropertyName("completion_tokens")] public int CompletionTokens { get; set; }
    [JsonPropertyName("total_tokens")] public int TotalTokens { get; set; }
}

/// <summary>Ошибка, которую может вернуть сервер в теле ответа.</summary>
public sealed class ApiError
{
    [JsonPropertyName("message")] public string? Message { get; set; }
    [JsonPropertyName("type")] public string? Type { get; set; }
    [JsonPropertyName("code")] public string? Code { get; set; }
}

// ============================================================================================
// Протокол ответа модели (Structured JSON Output)
// ============================================================================================

/// <summary>Параметры действия модели.</summary>
public sealed class LlmActionParams
{
    [JsonPropertyName("item_id")] public string? ItemId { get; set; }
    [JsonPropertyName("count")] public int? Count { get; set; }
    [JsonPropertyName("relation_delta")] public int? RelationDelta { get; set; }

    /// <summary>Штраф в котах, списываемый с отряда игрока.</summary>
    [JsonPropertyName("fine_amount")] public int? FineAmount { get; set; }

    /// <summary>Изменение награды за голову: плюс — увеличить, минус — снизить/снять.</summary>
    [JsonPropertyName("bounty_delta")] public int? BountyDelta { get; set; }

    /// <summary>Срок заключения в часах при аресте; 0 — снять срок.</summary>
    [JsonPropertyName("sentence_hours")] public int? SentenceHours { get; set; }

    /// <summary>
    /// Условия найма: цена в котах, которую NPC требует/называет или согласовывает.
    /// <c>0</c> — бесплатно; <c>null</c> — цена не называлась / не меняется.
    /// </summary>
    [JsonPropertyName("recruit_price")] public int? RecruitPrice { get; set; }

    /// <summary>
    /// Условия найма: неденежные условия вступления в отряд (например «обеспечить едой и защитой»).
    /// <c>null</c> — нет/не менять; пустая строка — снять условия.
    /// </summary>
    [JsonPropertyName("recruit_conditions")] public string? RecruitConditions { get; set; }

    /// <summary>
    /// Торговля: согласованная цена покупки предмета в котах (за всё количество <c>count</c>).
    /// <c>0</c> — бесплатно/бартер; <c>null</c> — цена не называлась / берётся ранее согласованная.
    /// </summary>
    [JsonPropertyName("buy_price")] public int? BuyPrice { get; set; }

    /// <summary>
    /// Торговля: неденежные условия сделки (бартер, услуга, обещание), например «обменять на мешок риса».
    /// <c>null</c> — нет/не менять; пустая строка — снять условия.
    /// </summary>
    [JsonPropertyName("buy_conditions")] public string? BuyConditions { get; set; }
}

/// <summary>
/// Строгий ответ модели. Все поля необязательны на уровне десериализации:
/// сырой ответ модели нормализуется и валидируется в <c>DialogueSessionController</c>.
/// </summary>
public sealed class LlmReply
{
    [JsonPropertyName("need_lore")] public List<string>? NeedLore { get; set; }
    [JsonPropertyName("speech")] public string? Speech { get; set; }
    [JsonPropertyName("action")] public string? Action { get; set; }
    [JsonPropertyName("action_params")] public LlmActionParams? ActionParams { get; set; }
    [JsonPropertyName("new_world_event")] public string? NewWorldEvent { get; set; }
}

/// <summary>Ответ на запрос фоновой суммаризации диалога.</summary>
public sealed class SummaryReply
{
    [JsonPropertyName("summary")] public string? Summary { get; set; }
}

// ============================================================================================
// Lore/index.json
// ============================================================================================

/// <summary>Запись оглавления лора: id топика и ключевые слова.</summary>
public sealed class LoreIndexEntry
{
    [JsonPropertyName("id")] public string Id { get; set; } = string.Empty;
    [JsonPropertyName("tags")] public string Tags { get; set; } = string.Empty;
}

// ============================================================================================
// Динамическая память прохождения
// ============================================================================================

/// <summary>Глобальное событие мира (<c>world_events.json</c>).</summary>
public sealed class WorldEvent
{
    [JsonPropertyName("day")] public int Day { get; set; }
    [JsonPropertyName("source_npc")] public string SourceNpc { get; set; } = string.Empty;
    [JsonPropertyName("event_text")] public string EventText { get; set; } = string.Empty;
}

/// <summary>Файл личной памяти NPC (<c>npcs/&lt;npc_string_id&gt;.json</c>).</summary>
public sealed class NpcMemoryFile
{
    [JsonPropertyName("npc_id")] public string NpcId { get; set; } = string.Empty;
    [JsonPropertyName("notes")] public List<NpcNote> Notes { get; set; } = [];
}

/// <summary>Одна заметка в личной памяти NPC.</summary>
public sealed class NpcNote
{
    [JsonPropertyName("day")] public int Day { get; set; }
    [JsonPropertyName("summary")] public string Summary { get; set; } = string.Empty;
}
