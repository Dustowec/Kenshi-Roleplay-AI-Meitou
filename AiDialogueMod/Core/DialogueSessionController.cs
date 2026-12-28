// SPDX-License-Identifier: GPL-3.0-or-later
using System.Text;
using AiDialogueMod.Models;
using AiDialogueMod.Services;

namespace AiDialogueMod.Core;

/// <summary>
/// Конечный автомат AI-диалога с одним NPC:
/// <list type="number">
///   <item><see cref="StartSessionAsync"/> — собирает system-промпт (схема JSON + index.json + контекст NPC,
///   последние заметки и мировые события);</item>
///   <item><see cref="SendPlayerMessageAsync"/> — двухшаговый цикл <c>need_lore → ответ</c>,
///   валидация действия, запись нового мирового события;</item>
///   <item><see cref="EndSessionAsync"/> — при достаточном числе реплик запускает фоновую
///   суммаризацию диалога в одну заметку памяти NPC.</item>
/// </list>
/// Экземпляр рассчитан на один активный диалог за раз; ходы сериализуются внутренним семафором.
/// </summary>
public sealed class DialogueSessionController
{
    /// <summary>Сколько сообщений (без учёта двух стартовых system) держать в истории диалога.</summary>
    private const int MaxHistoryMessages = 40;

    /// <summary>Порог репутации, при котором считается, что игрок вступил во фракцию (выход на Ранг 1).</summary>
    private const float EntryThreshold = 10f;

    private readonly ModConfig _config;
    private readonly LlmClientService _llm;
    private readonly LoreIndexService _lore;
    private readonly MemoryStorageService _memory;
    private readonly IInGameActionExecutor _executor;
    private readonly Action<string> _log;
    private readonly SemaphoreSlim _gate = new(1, 1);

    private readonly List<ChatMessage> _messages = [];
    private NpcContext? _npc;
    private int _playerTurns;
    private bool _active;

    /// <summary>Цена найма в котах, названная/согласованная NPC в текущем диалоге (null — не называлась).</summary>
    private int? _recruitTermsPrice;

    /// <summary>Неденежные условия вступления в отряд, выдвинутые NPC в текущем диалоге (null — нет).</summary>
    private string? _recruitTermsConditions;

    /// <summary>Условия продажи предмета, обсуждаемые в текущем диалоге (item_id, количество, цена, бартер).</summary>
    private string? _buyTermsItemId;
    private int _buyTermsCount;
    private int? _buyTermsPrice;
    private string? _buyTermsConditions;

    public DialogueSessionController(
        ModConfig config,
        LlmClientService llm,
        LoreIndexService lore,
        MemoryStorageService memory,
        IInGameActionExecutor executor,
        Action<string>? log = null)
    {
        _config = config ?? throw new ArgumentNullException(nameof(config));
        _llm = llm ?? throw new ArgumentNullException(nameof(llm));
        _lore = lore ?? throw new ArgumentNullException(nameof(lore));
        _memory = memory ?? throw new ArgumentNullException(nameof(memory));
        _executor = executor ?? throw new ArgumentNullException(nameof(executor));
        _log = log ?? (_ => { });
    }

    /// <summary>Идёт ли сейчас сессия диалога.</summary>
    public bool IsActive => _active;

    /// <summary>NPC текущей сессии (или <c>null</c>).</summary>
    public NpcContext? CurrentNpc => _npc;

    /// <summary>Сколько реплик игрока было в текущей сессии.</summary>
    public int PlayerTurns => _playerTurns;

    // ------------------------------------------------------------------ StartSession

    /// <summary>
    /// Начинает новую сессию диалога с NPC. Если предыдущая сессия была открыта — она
    /// закрывается (с запуском суммаризации в фоне, если это положено).
    /// </summary>
    public async Task StartSessionAsync(NpcContext npc, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(npc);
        if (string.IsNullOrWhiteSpace(npc.NpcId))
            throw new ArgumentException("NpcId is required", nameof(npc));

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_active && _npc is not null)
            {
                // предыдущая сессия не была закрыта явно — сохраняем её память
                ScheduleSummary(_npc, _playerTurns, _messages.ToList());
            }

            IReadOnlyList<NpcNote> notes = await _memory
                .ReadNpcNotesAsync(npc.NpcId, _config.RecentNotesCount, cancellationToken)
                .ConfigureAwait(false);
            IReadOnlyList<WorldEvent> events = await _memory
                .ReadWorldEventsAsync(_config.RecentWorldEventsCount, cancellationToken)
                .ConfigureAwait(false);

            _messages.Clear();
            // Первый system-промпт максимально стабилен (схема + index.json) — ради KV-кэша llama-server.
            _messages.Add(ChatMessage.System(BuildStaticSystemPrompt()));
            _messages.Add(ChatMessage.System(BuildNpcSystemPrompt(npc, notes, events)));

            _npc = npc;
            _playerTurns = 0;
            _active = true;
            _recruitTermsPrice = null;
            _recruitTermsConditions = null;
            ResetBuyTerms();

            _log($"[session] start npc={npc.NpcId} ({npc.Name}), notes={notes.Count}, events={events.Count}");
        }
        finally
        {
            _gate.Release();
        }
    }

    // ------------------------------------------------------------------ SendPlayerMessage

    /// <summary>
    /// Обрабатывает реплику игрока: запрос к LLM, при <c>need_lore</c> — догрузка до 3 файлов лора
    /// и второй запрос, затем валидация/исполнение действия и запись мирового события.
    /// </summary>
    public async Task<DialogueTurnResult> SendPlayerMessageAsync(string playerText, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(playerText))
            throw new ArgumentException("Реплика игрока не может быть пустой", nameof(playerText));

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!_active || _npc is null)
                throw new InvalidOperationException("Сессия диалога не начата — вызовите StartSessionAsync.");

            NpcContext npc = _npc;
            _playerTurns++;
            _messages.Add(ChatMessage.User(playerText.Trim()));

            // Шаг 1: первый запрос (reasoning отключён настройками клиента).
            LlmReply reply = await _llm.ChatAsync(BuildRequestMessages(), cancellationToken).ConfigureAwait(false);

            // Шаг 2: если модель просит лор — читаем (макс. 3 файла) и делаем один повторный запрос.
            List<string> needLore = NormalizeNeedLore(reply.NeedLore);
            if (needLore.Count > 0)
            {
                IReadOnlyList<LoreDocument> documents = _lore.ReadTopics(needLore, _config.LoreMaxFilesPerTurn);
                if (documents.Count > 0)
                {
                    _messages.Add(ChatMessage.System(BuildLoreMessage(documents)));
                    _log($"[session] lore loaded for npc={npc.NpcId}: {string.Join(", ", documents.Select(d => d.Id))}");
                    reply = await _llm.ChatAsync(BuildRequestMessages(), cancellationToken).ConfigureAwait(false);
                }
                else
                {
                    _log($"[session] need_lore запрошен, но ни один топик не найден: {string.Join(", ", needLore)}");
                }
            }

            string speech = (reply.Speech ?? string.Empty).Trim();
            string clampedSpeech = ClampSpeech(speech, _config.MaxSpeechChars);
            if (clampedSpeech.Length != speech.Length)
            {
                _log($"[session] реплика NPC обрезана: {speech.Length} -> {clampedSpeech.Length} симв.");
                speech = clampedSpeech;
            }
            string? newWorldEvent = string.IsNullOrWhiteSpace(reply.NewWorldEvent)
                ? null
                : reply.NewWorldEvent.Trim();

            // Валидация и исполнение действия.
            ValidatedAction action = ValidateAction(reply, npc);
            bool actionExecuted = false;
            string? actionMessage = null;

            if (action.HasEffect)
            {
                try
                {
                    ActionExecutionResult result = await _executor
                        .ExecuteAsync(npc, action, cancellationToken)
                        .ConfigureAwait(false);
                    actionExecuted = result.Executed;
                    actionMessage = result.Message;
                    _log($"[session] action {action.Kind} by npc={npc.NpcId}: executed={result.Executed} {result.Message}");
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    actionMessage = ex.Message;
                    _log($"[session] action {action.Kind} failed for npc={npc.NpcId}: {ex.Message}");
                }
            }

            // Условия найма и торговли: запоминаем выдвинутые/изменённые условия и сбрасываем после успешной сделки.
            UpdateRecruitTermsAfterTurn(reply, action, actionExecuted);
            UpdateBuyTermsAfterTurn(reply, action, actionExecuted);

            // Новое глобальное событие пишется в world_events.json.
            if (newWorldEvent is not null)
            {
                try
                {
                    await _memory.AppendWorldEventAsync(new WorldEvent
                    {
                        Day = npc.Day,
                        SourceNpc = npc.NpcId,
                        EventText = newWorldEvent,
                    }, cancellationToken).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _log($"[session] не удалось записать мировое событие: {ex.Message}");
                }
            }

            _messages.Add(ChatMessage.Assistant(string.IsNullOrWhiteSpace(speech) ? "(действие)" : speech));

            // Если действие не выполнилось (например, не хватило денег) — сообщаем модели, чтобы она могла отреагировать.
            if (action.HasEffect && !actionExecuted && !string.IsNullOrWhiteSpace(actionMessage))
            {
                _messages.Add(ChatMessage.System(
                    $"РЕЗУЛЬТАТ ТВОЕГО ДЕЙСТВИЯ ({action.Kind}): не выполнено — {actionMessage}. Учти это в следующем ответе."));
            }

            TrimHistory();

            return new DialogueTurnResult(
                Speech: speech,
                Action: action.Kind,
                ActionExecuted: actionExecuted,
                ActionMessage: actionMessage,
                NewWorldEvent: newWorldEvent,
                PlayerTurns: _playerTurns);
        }
        finally
        {
            _gate.Release();
        }
    }

    // ------------------------------------------------------------------ EndSession

    /// <summary>
    /// Закрывает сессию. Если игрок сказал не меньше <see cref="ModConfig.SummarizeMinPlayerTurns"/>
    /// реплик, в фоне (<see cref="Task.Run(Action)"/>, без блокировки игры) запускается сжатие
    /// диалога в одно предложение и сохранение заметки в память NPC.
    /// </summary>
    public async Task EndSessionAsync()
    {
        NpcContext? npc;
        int turns;
        List<ChatMessage> snapshot;

        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (!_active) return;

            npc = _npc;
            turns = _playerTurns;
            snapshot = _messages.ToList();

            _active = false;
            _npc = null;
            _playerTurns = 0;
            _messages.Clear();
            _recruitTermsPrice = null;
            _recruitTermsConditions = null;
            ResetBuyTerms();
        }
        finally
        {
            _gate.Release();
        }

        ScheduleSummary(npc, turns, snapshot);
    }

    // ---------------------------------------------------------------- relation clamping

    /// <summary>Максимальное положительное изменение для обычных фракций (СН, Шеки, СГ).</summary>
    private const int MaxPositiveDeltaMainFaction = 2;

    /// <summary>Фиксированный штраф за нарушение субординации.</summary>



    /// <summary>
    /// Проверяет действие модели и зажимает все числовые параметры:
    /// <list type="bullet">
    ///   <item><c>give_item</c> — только из белого списка NPC, <c>count</c> в [1, MaxGiveItemCount];</item>
    ///   <item><c>modify_relations</c> — <c>relation_delta</c> в [-MaxRelationDelta, MaxRelationDelta];</item>
    ///   <item><c>fine_amount</c> — штраф в котах в [0, MaxFineAmount];</item>
    ///   <item><c>bounty_delta</c> — изменение награды за голову в [-MaxBountyDelta, MaxBountyDelta];</item>
    ///   <item><c>sentence_hours</c> — срок в часах в [0, MaxSentenceHours] (0 — снять срок).</item>
    /// </list>
    /// Дополнительные параметры (штраф/розыск/срок) могут идти и без основного действия.
    /// </summary>
    private ValidatedAction ValidateAction(LlmReply reply, NpcContext npc)
    {
        string actionText = (reply.Action ?? string.Empty).Trim().ToLowerInvariant();
        LlmActionParams? p = reply.ActionParams;

        ActionKind kind = ActionKind.None;
        string? itemId = null;
        int count = 0;
        int relationDelta = 0;

        switch (actionText)
        {
            case "give_item":
            {
                string? requestedId = p?.ItemId?.Trim();
                if (string.IsNullOrEmpty(requestedId) || !npc.HasItem(requestedId))
                {
                    _log($"[action] give_item отклонён: '{requestedId}' не в белом списке NPC {npc.NpcId}");
                }
                else
                {
                    int maxCount = Math.Max(1, _config.MaxGiveItemCount);
                    int requested = p?.Count ?? 1;
                    int clamped = Math.Clamp(requested, 1, maxCount);
                    if (clamped != requested) _log($"[action] give_item count {requested} зажат до {clamped}");
                    kind = ActionKind.GiveItem;
                    itemId = requestedId;
                    count = clamped;
                }
                break;
            }

            case "modify_relations":
            {
                int limit = Math.Max(1, _config.MaxRelationDelta);
                int requested = p?.RelationDelta ?? 0;

                // Жёсткий кламп 5 к 1 для основных фракций (СН, Шеки, СГ).
                if (!string.IsNullOrEmpty(npc.RegulationFile))
                {
                    if (npc.PlayerRank == 0 && npc.NpcRank >= 3)
                    {
                        // Игрок только вступает — допускаем бонус до +10.
                        int maxEntry = Math.Max(MaxPositiveDeltaMainFaction, 10);
                        int clampedPos = requested > 0 ? Math.Clamp(requested, 1, maxEntry) : requested;
                        if (clampedPos != requested)
                            _log($"[action] modify_relations entry bonus {requested} зажат до {clampedPos}");
                        relationDelta = clampedPos;
                    }
                    else if (npc.IsChainOfCommandBroken)
                    {
                        // Нарушение субординации — фиксированный штраф -5.
                        relationDelta = requested > 0 ? Math.Clamp(requested, 1, MaxPositiveDeltaMainFaction) : -5;
                        _log($"[action] modify_relations chain broken: delta {requested} зажат до {relationDelta}");
                    }
                    else if (requested > 0)
                    {
                        // Обычный бонус — [1, 2].
                        int clampedPos = Math.Clamp(requested, 1, MaxPositiveDeltaMainFaction);
                        if (clampedPos != requested) _log($"[action] modify_relations positive {requested} зажат до {clampedPos}");
                        relationDelta = clampedPos;
                    }
                    else
                    {
                        // Обычный штраф.
                        int clampedNeg = Math.Clamp(requested, -limit, -1);
                        if (clampedNeg != requested) _log($"[action] modify_relations negative {requested} зажат до {clampedNeg}");
                        relationDelta = clampedNeg;
                    }
                }
                else
                {
                    // Нестандартная фракция — стандартный кламп.
                    int clamped = Math.Clamp(requested, -limit, limit);
                    if (clamped != requested) _log($"[action] modify_relations delta {requested} зажат до {clamped}");
                    relationDelta = clamped;
                }

                kind = ActionKind.ModifyRelations;
                break;
            }

            case "attack":
                kind = ActionKind.Attack;
                break;

            case "arrest":
                kind = ActionKind.Arrest;
                break;

            case "recruit":
                kind = ActionKind.Recruit;
                break;

            case "buy_item":
            {
                // Предмет: из ответа модели, иначе — ранее согласованный в этом диалоге.
                string? requestedId = p?.ItemId?.Trim();
                if (string.IsNullOrEmpty(requestedId) && !string.IsNullOrEmpty(_buyTermsItemId))
                    requestedId = _buyTermsItemId;

                if (string.IsNullOrEmpty(requestedId) || !npc.HasItem(requestedId))
                {
                    _log($"[action] buy_item отклонён: '{requestedId}' не в белом списке NPC {npc.NpcId}");
                }
                else
                {
                    int maxCount = Math.Max(1, _config.MaxBuyItemCount);
                    bool sameItem = IsSameBuyItem(requestedId);
                    int requested = p?.Count ?? (sameItem && _buyTermsCount > 0 ? _buyTermsCount : 1);
                    int clamped = Math.Clamp(requested, 1, maxCount);
                    if (clamped != requested) _log($"[action] buy_item count {requested} зажат до {clamped}");
                    kind = ActionKind.BuyItem;
                    itemId = requestedId;
                    count = clamped;
                }
                break;
            }

            case "issue_uniform":
                // Проверяем, может ли NPC выдать униформу.
                if (npc.NpcRank >= 3 && npc.NpcRank <= 5 && npc.IsUniformIssuer)
                    kind = ActionKind.IssueUniform;
                else
                    _log($"[action] issue_uniform отклонён: NPC {npc.Name} ранг {npc.NpcRank}, uniform_issuer={npc.IsUniformIssuer}");
                break;

            case "":
            case "none":
                break;

            default:
                _log($"[action] неизвестное действие '{actionText}' — проигнорировано");
                break;
        }

        // Дополнительные параметры: штраф, награда за голову, срок заключения.
        int? fine = null;
        if (p?.FineAmount is { } requestedFine)
        {
            int clamped = Math.Clamp(requestedFine, 0, Math.Max(1, _config.MaxFineAmount));
            if (clamped > 0) fine = clamped;
            if (clamped != requestedFine) _log($"[action] fine_amount {requestedFine} зажат до {clamped}");
        }

        int? bounty = null;
        if (p?.BountyDelta is { } requestedBounty)
        {
            int limit = Math.Max(1, _config.MaxBountyDelta);
            int clamped = Math.Clamp(requestedBounty, -limit, limit);
            if (clamped != 0) bounty = clamped;
            if (clamped != requestedBounty) _log($"[action] bounty_delta {requestedBounty} зажат до {clamped}");
        }

        int? sentence = null;
        if (p?.SentenceHours is { } requestedSentence)
        {
            int clamped = Math.Clamp(requestedSentence, 0, Math.Max(1, _config.MaxSentenceHours));
            if (clamped != requestedSentence) _log($"[action] sentence_hours {requestedSentence} зажат до {clamped}");

            // 0 = снять срок. Модель часто оставляет sentence_hours=0 по умолчанию даже при action=none,
            // поэтому снятие срока принимаем только как осознанную часть действия (уговор/арест),
            // если поле вообще не было задано в явном виде. Положительный срок принимаем всегда.
            if (clamped > 0)
            {
                sentence = clamped;
            }
            else if (kind is ActionKind.ModifyRelations or ActionKind.Arrest)
            {
                sentence = 0;
            }
            else if (p.SentenceHours is not null)
            {
                _log($"[action] sentence_hours=0 при action='{actionText}' проигнорирован (не снятие срока)");
            }
        }

        // Цена найма: явная из ответа модели, иначе — ранее названная в этом диалоге.
        int? recruitPrice = null;
        if (kind == ActionKind.Recruit)
        {
            int limit = Math.Max(0, _config.MaxRecruitPrice);
            if (p?.RecruitPrice is { } requestedPrice)
            {
                int clampedPrice = Math.Clamp(requestedPrice, 0, limit);
                if (clampedPrice != requestedPrice) _log($"[action] recruit_price {requestedPrice} зажат до {clampedPrice}");
                recruitPrice = clampedPrice;
            }
            else if (_recruitTermsPrice is { } pendingPrice)
            {
                recruitPrice = Math.Clamp(pendingPrice, 0, limit);
            }
        }

        // Цена покупки: явная из ответа модели, иначе — ранее согласованная цена того же предмета, иначе 0 (бесплатно/бартер).
        int? buyPrice = null;
        if (kind == ActionKind.BuyItem)
        {
            int limit = Math.Max(0, _config.MaxBuyPrice);
            if (p?.BuyPrice is { } requestedPrice)
            {
                int clampedPrice = Math.Clamp(requestedPrice, 0, limit);
                if (clampedPrice != requestedPrice) _log($"[action] buy_price {requestedPrice} зажат до {clampedPrice}");
                buyPrice = clampedPrice;
            }
            else if (IsSameBuyItem(itemId) && _buyTermsPrice is { } pendingPrice)
            {
                buyPrice = Math.Clamp(pendingPrice, 0, limit);
            }
            else
            {
                buyPrice = 0;
            }
        }

        var action = new ValidatedAction(kind, itemId, count, relationDelta, actionText, fine, bounty, sentence, recruitPrice, buyPrice);
        return action.HasEffect ? action : ValidatedAction.None;
    }

    /// <summary>
    /// Обновляет запомненные условия найма по ответу модели:
    /// <list type="bullet">
    ///   <item>если <c>recruit</c> выполнен — условия сбрасываются;</item>
    ///   <item>если <c>recruit</c> не выполнен (например, не хватило денег) — условия остаются в силе;</item>
    ///   <item>при любом другом действии положительный <c>recruit_price</c> и непустые <c>recruit_conditions</c>
    ///   запоминаются/обновляются; null, 0 или пустая строка — «не называлось / не менять».</item>
    /// </list>
    /// </summary>
    private void UpdateRecruitTermsAfterTurn(LlmReply reply, ValidatedAction action, bool actionExecuted)
    {
        LlmActionParams? p = reply.ActionParams;
        int limit = Math.Max(0, _config.MaxRecruitPrice);

        if (action.Kind == ActionKind.Recruit && actionExecuted)
        {
            if (_recruitTermsPrice is not null || _recruitTermsConditions is not null)
                _log($"[recruit] условия найма выполнены и сброшены (цена={(action.RecruitPrice is { } paid ? paid.ToString() : "бесплатно")})");
            _recruitTermsPrice = null;
            _recruitTermsConditions = null;
            return;
        }

        if (action.Kind == ActionKind.Recruit)
        {
            // Попытка не удалась (например, не хватает денег): согласованные условия остаются в силе.
            if (action.RecruitPrice is { } price) _recruitTermsPrice = price;
        }
        else if (p?.RecruitPrice is { } requestedPrice && requestedPrice > 0 && limit > 0)
        {
            int clamped = Math.Clamp(requestedPrice, 1, Math.Max(1, limit));
            if (clamped != requestedPrice) _log($"[recruit] recruit_price {requestedPrice} зажат до {clamped}");
            _recruitTermsPrice = clamped;
        }

        // Пустая строка/пробелы от модели обычно значат «условий нет», а не «снять ранее названные».
        if (!string.IsNullOrWhiteSpace(p?.RecruitConditions))
        {
            _recruitTermsConditions = Truncate(p.RecruitConditions.Trim(), 300);
        }

        if (_recruitTermsPrice is not null || _recruitTermsConditions is not null)
        {
            _log($"[recruit] условия найма: цена={(_recruitTermsPrice is { } cp ? cp.ToString() : "нет")}, условия={_recruitTermsConditions ?? "нет"}");
        }
    }

    /// <summary>Напоминание модели о выдвинутых, но ещё не выполненных условиях найма (или null, если условий нет).</summary>
    private ChatMessage? BuildRecruitTermsReminder()
    {
        if (_recruitTermsPrice is null && string.IsNullOrWhiteSpace(_recruitTermsConditions)) return null;

        var sb = new StringBuilder();
        sb.AppendLine("=== УСЛОВИЯ НАЙМА (выдвинуты тобой ранее; сделка ещё не завершена) ===");
        if (_recruitTermsPrice is { } price)
            sb.AppendLine(price > 0
                ? $"Согласованная цена: {price} cats (спишутся один раз при вступлении)"
                : "Цена: бесплатно (0 cats)");
        if (!string.IsNullOrWhiteSpace(_recruitTermsConditions))
            sb.AppendLine($"Условия: {_recruitTermsConditions}");
        sb.AppendLine("Пока игрок не согласился/не выполнил эти условия или ты не принял его предложение — action:\"none\". Если в последней реплике игрок согласился/выполнил условия и ты принимаешь предложение — action:\"recruit\" (повтори цену в action_params.recruit_price). При новой цене/условиях укажи их в recruit_price / recruit_conditions.");
        sb.AppendLine("- action:\"issue_uniform\" - NPC issues starter equipment to player.");
        return ChatMessage.System(sb.ToString());
    }

    // ------------------------------------------------------------------ торговля (buy_item)

    private bool IsSameBuyItem(string? itemId) =>
        !string.IsNullOrEmpty(_buyTermsItemId) && !string.IsNullOrEmpty(itemId) &&
        string.Equals(_buyTermsItemId, itemId, StringComparison.OrdinalIgnoreCase);

    private void ResetBuyTerms()
    {
        _buyTermsItemId = null;
        _buyTermsCount = 0;
        _buyTermsPrice = null;
        _buyTermsConditions = null;
    }

    /// <summary>
    /// Обновляет запомненные условия продажи предмета по ответу модели:
    /// <list type="bullet">
    ///   <item>если <c>buy_item</c> выполнен — условия сбрасываются;</item>
    ///   <item>если <c>buy_item</c> не выполнен (например, не хватило денег или места) — условия остаются в силе;</item>
    ///   <item>при любом другом действии предмет + <c>buy_price</c>/<c>buy_conditions</c> запоминаются как обсуждаемая сделка.</item>
    /// </list>
    /// </summary>
    private void UpdateBuyTermsAfterTurn(LlmReply reply, ValidatedAction action, bool actionExecuted)
    {
        LlmActionParams? p = reply.ActionParams;
        int limit = Math.Max(0, _config.MaxBuyPrice);

        if (action.Kind == ActionKind.BuyItem && actionExecuted)
        {
            if (_buyTermsItemId is not null || _buyTermsPrice is not null || _buyTermsConditions is not null)
                _log($"[trade] сделка завершена, условия покупки сброшены (item={action.ItemId} ×{action.Count}, цена={(action.BuyPrice is { } paid ? paid.ToString() : "0")})");
            ResetBuyTerms();
            return;
        }

        if (action.Kind == ActionKind.BuyItem)
        {
            // Попытка не удалась (не хватает денег/места): согласованные условия остаются в силе.
            if (!string.IsNullOrEmpty(action.ItemId))
            {
                _buyTermsItemId = action.ItemId;
                _buyTermsCount = Math.Max(1, action.Count);
            }
            if (action.BuyPrice is { } price) _buyTermsPrice = Math.Clamp(price, 0, Math.Max(0, limit));
        }
        else
        {
            string? itemId = p?.ItemId?.Trim();
            bool hasPrice = p?.BuyPrice is not null;
            bool hasConditions = !string.IsNullOrWhiteSpace(p?.BuyConditions);
            if (!string.IsNullOrWhiteSpace(itemId) && (hasPrice || hasConditions))
            {
                _buyTermsItemId = itemId;
                int count = Math.Clamp(p?.Count ?? 1, 1, Math.Max(1, _config.MaxBuyItemCount));
                _buyTermsCount = count;
                if (p?.BuyPrice is { } requestedPrice)
                {
                    int clamped = Math.Clamp(requestedPrice, 0, Math.Max(0, limit));
                    if (clamped != requestedPrice) _log($"[trade] buy_price {requestedPrice} зажат до {clamped}");
                    _buyTermsPrice = clamped;
                }
            }
        }

        // Пустая строка/пробелы от модели обычно значат «условий нет», а не «снять ранее названные».
        if (!string.IsNullOrWhiteSpace(p?.BuyConditions))
        {
            _buyTermsConditions = Truncate(p.BuyConditions.Trim(), 300);
        }

        if (_buyTermsItemId is not null || _buyTermsPrice is not null || _buyTermsConditions is not null)
        {
            _log($"[trade] условия покупки: item={_buyTermsItemId ?? "нет"} ×{_buyTermsCount}, цена={(_buyTermsPrice is { } bp ? bp.ToString() : "нет")}, условия={_buyTermsConditions ?? "нет"}");
        }
    }

    /// <summary>Напоминание модели о названных, но ещё не закрытых условиях продажи предмета (или null).</summary>
    private ChatMessage? BuildBuyTermsReminder()
    {
        if (string.IsNullOrEmpty(_buyTermsItemId) && _buyTermsPrice is null && string.IsNullOrWhiteSpace(_buyTermsConditions)) return null;

        var sb = new StringBuilder();
        sb.AppendLine("=== УСЛОВИЯ ПОКУПКИ ПРЕДМЕТА (названы тобой ранее; сделка ещё не завершена) ===");
        if (!string.IsNullOrEmpty(_buyTermsItemId))
            sb.AppendLine($"Предмет: {_buyTermsItemId}" + (_buyTermsCount > 0 ? $" ×{_buyTermsCount}" : string.Empty));
        if (_buyTermsPrice is { } price)
            sb.AppendLine(price > 0
                ? $"Согласованная цена: {price} cats за всё количество (спишутся один раз при покупке)"
                : "Цена: 0 cats (бесплатно или бартер)");
        if (!string.IsNullOrWhiteSpace(_buyTermsConditions))
            sb.AppendLine($"Условия/бартер: {_buyTermsConditions}");
        sb.AppendLine("Пока игрок не согласился/не выполнил эти условия или ты не принял его предложение — action:\"none\". Когда игрок согласился и ты СЕЙЧАС передаёшь предмет — action:\"buy_item\" с item_id, count и buy_price (повтори согласованную цену; при новой цене/условиях укажи их в buy_price / buy_conditions).");
        return ChatMessage.System(sb.ToString());
    }

    /// <summary>Сообщения для запроса к LLM: история сессии + напоминания об условиях найма и торговли.</summary>
    private List<ChatMessage> BuildRequestMessages()
    {
        ChatMessage? recruitReminder = BuildRecruitTermsReminder();
        ChatMessage? buyReminder = BuildBuyTermsReminder();
        if (recruitReminder is null && buyReminder is null) return [.. _messages];

        var request = new List<ChatMessage>(_messages.Count + 2);
        request.AddRange(_messages);
        if (recruitReminder is not null) request.Add(recruitReminder);
        if (buyReminder is not null) request.Add(buyReminder);
        return request;
    }

    private static List<string> NormalizeNeedLore(List<string>? needLore)
    {
        if (needLore is null || needLore.Count == 0) return [];
        var result = new List<string>();
        foreach (string? item in needLore)
        {
            if (string.IsNullOrWhiteSpace(item)) continue;
            result.Add(item.Trim());
        }
        return result;
    }

    // ------------------------------------------------------------------ summarization

    private void ScheduleSummary(NpcContext? npc, int turns, List<ChatMessage> snapshot)
    {
        if (npc is null) return;
        if (turns < Math.Max(1, _config.SummarizeMinPlayerTurns)) return;

        var history = new List<ChatMessage>();
        foreach (ChatMessage message in snapshot)
        {
            if (string.Equals(message.Role, "system", StringComparison.OrdinalIgnoreCase)) continue;
            history.Add(new ChatMessage { Role = message.Role, Content = message.Content });
        }
        if (history.Count == 0) return;

        _ = Task.Run(async () =>
        {
            try
            {
                string summary = await _llm.SummarizeAsync(history, CancellationToken.None).ConfigureAwait(false);
                if (string.IsNullOrWhiteSpace(summary)) return;

                await _memory.AddNpcNoteAsync(npc.NpcId, npc.Day, summary.Trim(), CancellationToken.None).ConfigureAwait(false);
                _log($"[summary] npc={npc.NpcId}: {Truncate(summary.Trim(), 160)}");
            }
            catch (Exception ex)
            {
                _log($"[summary] npc={npc.NpcId} не удалось сохранить заметку: {ex.Message}");
            }
        });
    }

    // ------------------------------------------------------------------ prompts

    private string BuildStaticSystemPrompt()
    {
        var sb = new StringBuilder();
        sb.AppendLine("Ты — речевой движок именного NPC в игре Kenshi (движок Meitou). Отвечай ТОЛЬКО одним валидным JSON-объектом, без Markdown и без пояснений.");
        sb.AppendLine();
        sb.AppendLine("Схема ответа:");
        sb.AppendLine("{");
        sb.AppendLine("  \"action\": \"none | give_item | buy_item | modify_relations | attack | arrest | recruit | issue_uniform\",");
        sb.AppendLine("  \"action_params\": { \"item_id\": \"string | null\", \"count\": 1, \"relation_delta\": 0, \"fine_amount\": null, \"bounty_delta\": null, \"sentence_hours\": null, \"recruit_price\": null, \"recruit_conditions\": null, \"buy_price\": null, \"buy_conditions\": null },");
        sb.AppendLine("  \"need_lore\": [\"string\"],");
        sb.AppendLine("  \"new_world_event\": \"string | null\",");
        sb.AppendLine("  \"speech\": \"string | null\"");
        sb.AppendLine("}");
        sb.AppendLine("Порядок полей важен: сначала action и action_params, speech — последним.");
        sb.AppendLine();
        sb.AppendLine("Правила:");
        sb.AppendLine("- Говори от лица NPC, коротко и по-кеншийски: сухо, грубо или вежливо — по характеру фракции и должности.");
        sb.AppendLine("- speech — только прямая речь NPC: 1–2 коротких предложения, не больше 25–30 слов (около 200 символов). Никаких описаний действий, мыслей, сцен, *звёздочек* и пересказа реплики игрока; не превращай ответ в рассказ или монолог.");
        sb.AppendLine("- Если для достоверного ответа не хватает знаний о мире, верни непустой need_lore со списком id из LORE INDEX ниже, speech=null, action=\"none\"; тебе пришлют тексты, и ты ответишь ещё раз.");
        sb.AppendLine("- Если знаний достаточно — need_lore=[] и заполни speech.");
        sb.AppendLine("- action:\"give_item\" — NPC отдаёт предмет БЕСПЛАТНО (подарок/дар), только из списка доступных предметов NPC (поле item_id строго как в списке), count от 1 до 2. Для продажи за деньги give_item не используй — есть buy_item.");
        sb.AppendLine("- action:\"buy_item\" — NPC продаёт игроку предмет из списка доступных предметов NPC и СЕЙЧАС передаёт его (сделка купли-продажи закрыта). Выбирай, только если игрок и NPC уже договорились о цене/условиях и игрок согласился (или условия нет). В action_params: item_id (строго из списка), count (сколько штук, от 1 до 5 и не больше, чем есть у NPC), buy_price (согласованная цена в котах ЗА ВСЁ количество: целое число; 0 или null — бесплатно или бартер). Деньги проверяет и списывает игра, предмет берётся из инвентаря NPC; если у игрока не хватит денег или места в инвентаре — сделка не состоится, деньги не спишутся. Если NPC согласился словами — обязательно action:\"buy_item\", не обещай продажу в speech без этого action.");
        sb.AppendLine("- Если NPC назначает цену или условия продажи, но сделка ещё НЕ закрыта (игрок ещё не согласился, торгуется, не заплатил) — action:\"none\", а параметры передай в action_params: item_id (какой предмет), count (сколько штук), buy_price (целое число больше 0 — цена в котах за всё количество; 0 или null — не называть/не менять) и/или buy_conditions (короткая строка: неденежные условия/бартер, например \"обменять на 10 мешков риса\"; null или пустая строка — не менять). Цену и наличие предметов не выдумывай: бери предмет только из списка доступных предметов NPC, цену назначай разумную для этого мира и предмета.");
        sb.AppendLine("- Примеры покупки: NPC: «Клинок стоит 800 кошек» → action:\"none\", item_id:<id>, count:1, buy_price:800. Игрок: «Беру» → action:\"buy_item\", item_id:<id>, count:1, buy_price:800. Игрок: «Даю 500» → action:\"none\", item_id:<id>, count:1, buy_price:500 (новая цена); если NPC согласился на 500 → action:\"buy_item\", buy_price:500. NPC: «Обменяю на 10 мешков риса» → action:\"none\", item_id:<id>, count:1, buy_price:0, buy_conditions:\"обменять на 10 мешков риса\". Игрок: «Согласен» → action:\"buy_item\", item_id:<id>, count:1, buy_price:0.");
        sb.AppendLine("- action:\"modify_relations\" — изменить отношение фракции NPC к игроку на relation_delta от -5 до 5.");
        sb.AppendLine("- action:\"attack\" — NPC нападает на игрока (сработает после закрытия диалога). Если игрок прямо и серьёзно оскорбляет, угрожает, провоцирует на драку и это в характере NPC/фракции — выбери action:\"attack\"; speech при этом — короткая угроза или боевой выпад, но не длинный монолог.");
        sb.AppendLine("- action:\"arrest\" — NPC приказывает схватить игрока (в своём городе) или нападает, чтобы арестовать; вместе с ним задай fine_amount (штраф в котах) и/или sentence_hours (срок заключения в часах), например штраф 500 и 8 часов.");
        sb.AppendLine("- action:\"recruit\" — NPC соглашается и СЕЙЧАС вступает в отряд игрока (наём завершён). Выбирай, только если NPC действительно принял предложение игрока и все выдвинутые им условия найма выполнены/приняты (или условий нет). В action_params.recruit_price укажи согласованную цену в котах (целое число; 0 или null — бесплатно; если цена называлась раньше — повтори её). Деньги проверяет и списывает игра: если у игрока не хватит денег, NPC не вступит, деньги не спишутся. Если NPC согласился словами — обязательно action:\"recruit\", не обещай в speech вступление в отряд без этого action.");
        sb.AppendLine("- Если NPC выдвигает цену или условия вступления, но ещё НЕ согласился (или игрок ещё не согласился/не выполнил их) — action:\"none\", а условия передай в action_params: recruit_price (целое число больше 0 — цена в котах; 0 или null — не называть/не менять) и/или recruit_conditions (короткая строка: что именно должен сделать игрок, например \"обеспечить едой и защитой\"; null или пустая строка — не менять). Если игрок не согласился или просто продолжает разговор — action:\"none\".");
        sb.AppendLine("- recruit_price — только деньги, которые игрок передаёт NPC в момент вступления (игра спишет их сразу). Если оплата только обещана на будущее или платы нет — recruit_price: 0, а обещание опиши в recruit_conditions. Плата не требуется, если NPC согласен вступить за идею, дружбу или уже выполненные условия.");
        sb.AppendLine("- Примеры: NPC: «Моя верность стоит 500 кошек» → action:\"none\", recruit_price:500. Игрок: «Договорились» → action:\"recruit\", recruit_price:500. Игрок: «Только 100» → action:\"none\", recruit_price:100 (новая цена); если NPC согласился на 100 — action:\"recruit\", recruit_price:100. NPC: «Присоединюсь, если будет еда и защита» → action:\"none\", recruit_conditions:\"обеспечить едой и защитой\". Игрок: «Обеспечу» → action:\"recruit\". Игрок передумал и просто продолжает разговор → action:\"none\".");
        sb.AppendLine("- action_params.fine_amount — штраф в котах: списывается с денег отряда игрока; null или 0 — не штрафовать.");
        sb.AppendLine("- action_params.bounty_delta — изменение награды за голову у фракции NPC: плюс — назначить/увеличить розыск, минус — снизить или снять; null или 0 — не менять.");
        sb.AppendLine("- action_params.sentence_hours — срок заключения в часах: положительный — назначить/изменить; null или 0 — не менять (по умолчанию всегда null); 0 разрешён только вместе с action:\"modify_relations\" или action:\"arrest\" для явного снятия срока.");
        sb.AppendLine("- Если игрок уговаривает охрану отпустить или снизить срок: при успехе — action:\"modify_relations\" с relation_delta, bounty_delta (отрицательный) и sentence_hours=0 (только если реально снят срок); при провале — action:\"arrest\" с штрафом/сроком (можно больше прежнего).");
        sb.AppendLine("- action:\"none\" — просто ответ; вместе с ним можно передать fine_amount, bounty_delta и/или условия найма recruit_price / recruit_conditions, условия продажи item_id / count / buy_price / buy_conditions (sentence_hours=0 не указывай).");
        sb.AppendLine("- new_world_event — короткое описание важного события для всего мира, только если оно реально произошло; иначе null.");
        sb.AppendLine("- Никогда не выдумывай предметы, факты и события, которых нет в контексте.");
        sb.AppendLine();
        sb.AppendLine("=== LORE INDEX (id | ключевые слова) ===");
        sb.AppendLine(_lore.BuildIndexForPrompt());
        sb.AppendLine("=== END LORE INDEX ===");
        return sb.ToString();
    }

    private static string BuildNpcSystemPrompt(NpcContext npc, IReadOnlyList<NpcNote> notes, IReadOnlyList<WorldEvent> events)
    {
        var sb = new StringBuilder();
        sb.AppendLine("=== ТЕКУЩИЙ NPC (ты говоришь от его лица) ===");
        sb.AppendLine($"Имя: {Fallback(npc.Name, "(неизвестно)")}");
        sb.AppendLine($"Раса: {Fallback(npc.Race, "неизвестно")}");
        sb.AppendLine($"Пол: {Fallback(npc.Gender, "неизвестно")}");
        sb.AppendLine($"ID: {npc.NpcId}");
        sb.AppendLine($"Фракция: {Fallback(npc.Faction, "(неизвестно)")}");
        sb.AppendLine($"Должность: {Fallback(npc.Role, "(нет)")}");
        sb.AppendLine($"День игры: {npc.Day}");
        sb.AppendLine($"Отношение фракции к игроку: {npc.PlayerRelation:0.#}");
        sb.AppendLine($"Награда за голову игрока у этой фракции: {(npc.HasBounty ? $"{npc.BountyAmount} cats" : "нет")}");
        sb.AppendLine($"Протезы: {(npc.HasProsthetics ? "есть" : "нет")}");
        sb.AppendLine($"В бою сейчас: {(npc.IsInCombat ? "да" : "нет")}");

        // Ранги и субординация.
        sb.AppendLine();
        sb.AppendLine("=== РАНГИ И ПОДЧИНЕНИЕ ===");
        sb.AppendLine($"Ранг игрока: {npc.PlayerRank} ({npc.PlayerTitle})");
        sb.AppendLine($"Ранг NPC: {npc.NpcRank}");
        sb.AppendLine($"Нарушение субординации (прыжок через голову): {(npc.IsChainOfCommandBroken ? "ДА — отчитай!" : "нет")}");
        if (!string.IsNullOrEmpty(npc.RegulationFile))
            sb.AppendLine($"Регламент: {npc.RegulationName} [{npc.RegulationFile}]");
        sb.AppendLine($"NPC может выдать униформу при вступлении: {(npc.IsUniformIssuer ? "ДА" : "нет")}");

        sb.AppendLine();
        sb.AppendLine("=== СОБЕСЕДНИК (ИГРОК) ===");
        sb.AppendLine($"Имя: {Fallback(npc.PlayerName, "Игрок")}");
        sb.AppendLine($"Раса: {Fallback(npc.PlayerRace, "неизвестно")}");
        sb.AppendLine($"Пол: {Fallback(npc.PlayerGender, "неизвестно")}");
        sb.AppendLine($"Фракция: {Fallback(npc.PlayerFaction, "неизвестно")}");
        sb.AppendLine($"Деньги игрока (на начало разговора): {npc.PlayerMoney} cats");
        sb.AppendLine("Во что одет (слот: вещь):");
        if (npc.PlayerEquipment.Count == 0)
        {
            sb.AppendLine("- (ничего не надето / нет данных)");
        }
        else
        {
            foreach (string piece in npc.PlayerEquipment) sb.AppendLine("- " + piece);
        }
        sb.AppendLine(npc.PlayerWeapons.Count == 0
            ? "Оружие: нет (или без оружия)"
            : "Оружие: " + string.Join(", ", npc.PlayerWeapons));
        sb.AppendLine("Оценивай игрока по расе, полу, фракции и экипировке (броня, одежда, оружие) — от этого зависит тон, отношение и выбор действий.");

        sb.AppendLine();
        sb.AppendLine("Доступные предметы NPC (можно выдать в подарок или продать; item_id — имя, количество):");
        if (npc.AvailableItems.Count == 0)
        {
            sb.AppendLine("- (нет)");
        }
        else
        {
            foreach (NpcItem item in npc.AvailableItems)
                sb.AppendLine($"- {item.ItemId} — {Fallback(item.DisplayName, item.ItemId)}, {item.Count} шт.");
        }

        sb.AppendLine();
        sb.AppendLine("=== ЛИЧНАЯ ПАМЯТЬ NPC (последние заметки) ===");
        if (notes.Count == 0)
        {
            sb.AppendLine("- (пусто)");
        }
        else
        {
            foreach (NpcNote note in notes)
                sb.AppendLine($"- день {note.Day}: {note.Summary}");
        }

        sb.AppendLine();
        sb.AppendLine("=== ПОСЛЕДНИЕ МИРОВЫЕ СОБЫТИЯ ===");
        if (events.Count == 0)
        {
            sb.AppendLine("- (пусто)");
        }
        else
        {
            foreach (WorldEvent evt in events)
                sb.AppendLine($"- день {evt.Day}, {evt.SourceNpc}: {evt.EventText}");
        }

        return sb.ToString();
    }

    private static string BuildLoreMessage(IReadOnlyList<LoreDocument> documents)
    {
        var sb = new StringBuilder();
        sb.AppendLine("=== ДОГРУЖЕННЫЙ ЛОР ===");
        foreach (LoreDocument doc in documents)
        {
            sb.AppendLine($"[{doc.Id}]");
            sb.AppendLine(doc.Text);
            sb.AppendLine();
        }
        sb.AppendLine("=== КОНЕЦ ЛОРА ===");
        sb.AppendLine("Теперь ответь на последнюю реплику игрока по схеме (need_lore=[]).");
        return sb.ToString();
    }

    // ------------------------------------------------------------------ history

    private void TrimHistory()
    {
        if (_messages.Count <= MaxHistoryMessages) return;

        int keepHead = Math.Min(2, _messages.Count);
        var tail = new List<ChatMessage>();
        for (int i = keepHead; i < _messages.Count; i++)
        {
            if (!string.Equals(_messages[i].Role, "system", StringComparison.OrdinalIgnoreCase))
                tail.Add(_messages[i]);
        }

        int keepTail = Math.Max(0, MaxHistoryMessages - keepHead);
        if (tail.Count > keepTail) tail = tail.GetRange(tail.Count - keepTail, keepTail);

        var rebuilt = new List<ChatMessage>(keepHead + tail.Count);
        for (int i = 0; i < keepHead; i++) rebuilt.Add(_messages[i]);
        rebuilt.AddRange(tail);

        _messages.Clear();
        _messages.AddRange(rebuilt);
    }

    private static string Fallback(string? value, string fallback) =>
        string.IsNullOrWhiteSpace(value) ? fallback : value.Trim();

    /// <summary>
    /// Жёстко ограничивает длину реплики NPC: сжимает пробелы/переносы, при превышении режет
    /// по концу последнего предложения в пределах лимита, иначе по границе слова, и ставит «…».
    /// </summary>
    private static string ClampSpeech(string speech, int maxChars)
    {
        if (string.IsNullOrEmpty(speech) || maxChars <= 0) return speech;

        string flat = speech.Replace("\r\n", " ", StringComparison.Ordinal).Replace('\r', ' ').Replace('\n', ' ').Trim();
        if (flat.Length <= maxChars) return flat;

        string cut = flat[..maxChars];
        int sentenceEnd = cut.LastIndexOfAny(['.', '!', '?', '…']);
        if (sentenceEnd >= maxChars * 2 / 5)
            return flat[..(sentenceEnd + 1)].TrimEnd();

        int space = cut.LastIndexOf(' ');
        if (space > maxChars / 2) cut = cut[..space];
        return cut.TrimEnd().TrimEnd(',', ';', ':', ' ', '—', '-') + "…";
    }

    private static string Truncate(string? text, int max)
    {
        if (string.IsNullOrEmpty(text)) return string.Empty;
        return text.Length <= max ? text : text[..max] + "…";
    }
}
