// SPDX-License-Identifier: GPL-3.0-or-later
using System.Text.Json;
using System.Text.Json.Serialization;

namespace AiDialogueMod;

/// <summary>
/// Настройки мода. Загружаются из <c>config.json</c> рядом с DLL мода; отсутствующие поля
/// берутся из значений по умолчанию, невалидные значения зажимаются в разумные пределы.
/// </summary>
public sealed class ModConfig
{
    private static readonly JsonSerializerOptions ReadOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    // ---------------------------------------------------------------- LLM

    /// <summary>Базовый адрес OpenAI-совместимого эндпойнта, например <c>http://127.0.0.1:8080</c>.</summary>
    public string BaseUrl { get; set; } = "http://127.0.0.1:8080";

    /// <summary>Имя модели в запросе (<c>model</c>). llama-server обычно принимает любое имя.</summary>
    public string Model { get; set; } = "local-model";

    /// <summary>Температура сэмплирования (0..2).</summary>
    public double Temperature { get; set; } = 0.7;

    /// <summary>Максимум токенов на ответ модели (JSON + короткая реплика).</summary>
    public int MaxTokens { get; set; } = 512;

    /// <summary>Максимальная длина реплики NPC (в символах); длиннее — обрезается по границе предложения/слова.</summary>
    public int MaxSpeechChars { get; set; } = 280;

    /// <summary>Максимум токенов на фоновую суммаризацию.</summary>
    public int SummaryMaxTokens { get; set; } = 128;

    /// <summary>Таймаут обычного запроса к LLM, секунды.</summary>
    public int RequestTimeoutSeconds { get; set; } = 180;

    /// <summary>Таймаут фоновой суммаризации, секунды.</summary>
    public int SummaryTimeoutSeconds { get; set; } = 120;

    /// <summary>
    /// Просить llama.cpp отключить reasoning (передаётся как
    /// <c>chat_template_kwargs: { "enable_thinking": false }</c>).
    /// </summary>
    public bool DisableThinking { get; set; } = true;

    /// <summary>
    /// Значение <c>reasoning_effort</c> ("none" — выключить, пустая строка — не передавать).
    /// Некоторые сборки llama-server его не понимают, поэтому это отдельный флаг.
    /// </summary>
    public string ReasoningEffort { get; set; } = "none";

    // ---------------------------------------------------------------- Лор

    /// <summary>Сколько символов максимум читать из одного <c>.md</c>-файла лора.</summary>
    public int LoreMaxCharsPerFile { get; set; } = 1500;

    /// <summary>Сколько файлов лора максимум догружать за один ход диалога.</summary>
    public int LoreMaxFilesPerTurn { get; set; } = 3;

    // ---------------------------------------------------------------- Память

    /// <summary>Сколько последних заметок NPC подмешивать в контекст диалога.</summary>
    public int RecentNotesCount { get; set; } = 5;

    /// <summary>Сколько последних мировых событий подмешивать в контекст диалога.</summary>
    public int RecentWorldEventsCount { get; set; } = 5;

    /// <summary>Сколько мировых событий хранить в <c>world_events.json</c> (старые ротируются).</summary>
    public int MaxWorldEvents { get; set; } = 30;

    /// <summary>Сколько заметок хранить на одного NPC (при превышении старые сжимаются в одну).</summary>
    public int MaxNotesPerNpc { get; set; } = 10;

    /// <summary>Минимум реплик игрока в диалоге, чтобы запустить фоновую суммаризацию.</summary>
    public int SummarizeMinPlayerTurns { get; set; } = 2;

    // ---------------------------------------------------------------- Действия

    /// <summary>Верхняя граница количества предметов в <c>give_item</c>.</summary>
    public int MaxGiveItemCount { get; set; } = 2;

    /// <summary>Предел абсолютного изменения отношений в <c>modify_relations</c>.</summary>
    public int MaxRelationDelta { get; set; } = 5;

    /// <summary>Предел штрафа в котах (<c>fine_amount</c>), списываемого с отряда игрока.</summary>
    public int MaxFineAmount { get; set; } = 100000;

    /// <summary>Предел абсолютного изменения награды за голову (<c>bounty_delta</c>).</summary>
    public int MaxBountyDelta { get; set; } = 10000;

    /// <summary>Предел срока заключения в часах (<c>sentence_hours</c>).</summary>
    public int MaxSentenceHours { get; set; } = 240;

    /// <summary>Предел цены найма в котах (<c>recruit_price</c>).</summary>
    public int MaxRecruitPrice { get; set; } = 100000;

    /// <summary>Верхняя граница количества предметов в одной сделке <c>buy_item</c>.</summary>
    public int MaxBuyItemCount { get; set; } = 5;

    /// <summary>Предел цены покупки предмета в котах (<c>buy_price</c>).</summary>
    public int MaxBuyPrice { get; set; } = 100000;

    /// <summary>Полный URL <c>/v1/chat/completions</c>, вычисленный из <see cref="BaseUrl"/>.</summary>
    [JsonIgnore]
    public string ChatCompletionsUrl
    {
        get
        {
            string @base = (BaseUrl ?? string.Empty).Trim().TrimEnd('/');
            if (@base.EndsWith("/chat/completions", StringComparison.OrdinalIgnoreCase)) return @base;
            if (@base.EndsWith("/v1", StringComparison.OrdinalIgnoreCase)) return @base + "/chat/completions";
            return @base + "/v1/chat/completions";
        }
    }

    /// <summary>
    /// Загружает конфиг из <paramref name="path"/>. Никогда не бросает: при любой проблеме
    /// возвращает значения по умолчанию и пишет причину в лог.
    /// </summary>
    public static ModConfig Load(string path, Action<string>? log = null)
    {
        try
        {
            if (!File.Exists(path))
            {
                log?.Invoke($"[config] {path} не найден — используются настройки по умолчанию");
                return new ModConfig().Normalize();
            }

            string json = File.ReadAllText(path);
            ModConfig? config = JsonSerializer.Deserialize<ModConfig>(json, ReadOptions);
            if (config is null)
            {
                log?.Invoke($"[config] {path} пуст — используются настройки по умолчанию");
                return new ModConfig().Normalize();
            }

            return config.Normalize();
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            log?.Invoke($"[config] не удалось прочитать {path}: {ex.Message} — используются настройки по умолчанию");
            return new ModConfig().Normalize();
        }
    }

    /// <summary>Зажимает все числовые поля в допустимые пределы и подставляет значения для пустых строк.</summary>
    public ModConfig Normalize()
    {
        BaseUrl = string.IsNullOrWhiteSpace(BaseUrl) ? "http://127.0.0.1:8080" : BaseUrl.Trim();
        Model = string.IsNullOrWhiteSpace(Model) ? "local-model" : Model.Trim();
        Temperature = Math.Clamp(Temperature, 0.0, 2.0);
        MaxTokens = Math.Clamp(MaxTokens, 32, 8192);
        MaxSpeechChars = Math.Clamp(MaxSpeechChars, 40, 2000);
        SummaryMaxTokens = Math.Clamp(SummaryMaxTokens, 16, 2048);
        RequestTimeoutSeconds = Math.Clamp(RequestTimeoutSeconds, 5, 600);
        SummaryTimeoutSeconds = Math.Clamp(SummaryTimeoutSeconds, 5, 600);
        LoreMaxCharsPerFile = Math.Clamp(LoreMaxCharsPerFile, 200, 10000);
        LoreMaxFilesPerTurn = Math.Clamp(LoreMaxFilesPerTurn, 1, 10);
        RecentNotesCount = Math.Clamp(RecentNotesCount, 0, 50);
        RecentWorldEventsCount = Math.Clamp(RecentWorldEventsCount, 0, 50);
        MaxWorldEvents = Math.Clamp(MaxWorldEvents, 1, 200);
        MaxNotesPerNpc = Math.Clamp(MaxNotesPerNpc, 1, 100);
        SummarizeMinPlayerTurns = Math.Clamp(SummarizeMinPlayerTurns, 1, 20);
        MaxGiveItemCount = Math.Clamp(MaxGiveItemCount, 1, 10);
        MaxRelationDelta = Math.Clamp(MaxRelationDelta, 1, 100);
        MaxFineAmount = Math.Clamp(MaxFineAmount, 1, 10_000_000);
        MaxBountyDelta = Math.Clamp(MaxBountyDelta, 1, 1_000_000);
        MaxSentenceHours = Math.Clamp(MaxSentenceHours, 1, 8760);
        MaxRecruitPrice = Math.Clamp(MaxRecruitPrice, 0, 10_000_000);
        MaxBuyItemCount = Math.Clamp(MaxBuyItemCount, 1, 50);
        MaxBuyPrice = Math.Clamp(MaxBuyPrice, 0, 10_000_000);
        ReasoningEffort ??= string.Empty;
        return this;
    }
}
