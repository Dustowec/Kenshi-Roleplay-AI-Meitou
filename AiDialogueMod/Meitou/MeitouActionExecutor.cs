// SPDX-License-Identifier: GPL-3.0-or-later
using AiDialogueMod.Core;
using Meitou.Data.Gameplay;
using Meitou.Simulation;
using Meitou.Simulation.Combat;
using Meitou.Simulation.Crime;
using Meitou.Simulation.Dialogue;
using Meitou.Simulation.Factions;
using Meitou.Simulation.Items;
using Meitou.Simulation.Locks;
using Meitou.Simulation.Population;

namespace AiDialogueMod.Meitou;

/// <summary>
/// Исполнитель игровых действий: контроллер диалога вызывает <see cref="ExecuteAsync"/> из фоновой
/// задачи, а сам метод лишь ставит команду <see cref="DialogueApplyActionCommand"/> в очередь команд
/// мира. Применяется действие на игровом потоке (serial-фаза <c>Inputs</c> системы
/// <see cref="DialogueGameSystem"/>), там же результат возвращается в <see cref="TaskCompletionSource{TResult}"/>.
/// </summary>
public sealed class MeitouActionExecutor : IInGameActionExecutor
{
    private readonly Action<ValidatedAction> _enqueue;
    private readonly Action<string> _log;
    private readonly object _gate = new();
    private TaskCompletionSource<ActionExecutionResult>? _pending;

    /// <summary>Ключи фракций, в которых уже выдана униформа (за текущий проход).</summary>
    private static readonly HashSet<string> IssuedUniformFactions = new(StringComparer.OrdinalIgnoreCase);
    internal static void ResetIssuedUniforms() => IssuedUniformFactions.Clear();

    /// <summary>Создаёт исполнитель; <paramref name="enqueue"/> ставит действие в очередь команд мира.</summary>
    public MeitouActionExecutor(Action<ValidatedAction> enqueue, Action<string>? log = null)
    {
        _enqueue = enqueue ?? throw new ArgumentNullException(nameof(enqueue));
        _log = log ?? (_ => { });
    }

    /// <inheritdoc/>
    public Task<ActionExecutionResult> ExecuteAsync(NpcContext npc, ValidatedAction action, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(npc);
        ArgumentNullException.ThrowIfNull(action);

        var tcs = new TaskCompletionSource<ActionExecutionResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_gate)
        {
            _pending?.TrySetResult(new ActionExecutionResult(false, "предыдущее действие не завершилось"));
            _pending = tcs;
        }

        _log($"[action] queued {action.Kind} fine={action.FineAmount} bounty={action.BountyDelta} sentence={action.SentenceHours}");
        _enqueue(action);
        return tcs.Task.WaitAsync(cancellationToken);
    }

    /// <summary>Завершает ожидающий вызов <see cref="ExecuteAsync"/> результатом (игровой поток).</summary>
    internal void Complete(ActionExecutionResult result)
    {
        TaskCompletionSource<ActionExecutionResult>? tcs;
        lock (_gate)
        {
            tcs = _pending;
            _pending = null;
        }
        tcs?.TrySetResult(result);
    }

    // ------------------------------------------------------------------ применение в мире

    /// <summary>
    /// Применяет действие в мире. Вызывать только из serial-фазы (игровой поток).
    /// Сначала применяются дополнительные параметры (штраф, награда за голову, срок), затем основное действие.
    /// </summary>
    internal static ActionExecutionResult Apply(
        World world,
        PopulationData? population,
        CharacterId npcId,
        CharacterId playerId,
        ValidatedAction action)
    {
        CharacterTable table = world.Characters;
        if (!table.TryResolveNext(npcId, out int npcSlot) || table.Cold(npcSlot) is not { } npc)
            return new ActionExecutionResult(false, "NPC больше не в мире");
        if (!table.TryResolveNext(playerId, out int playerSlot) || table.Cold(playerSlot) is not { } player)
            return new ActionExecutionResult(false, "персонаж игрока не найден в мире");

        CrimeSystem? crime = world.SystemOf<CrimeSystem>();
        FactionRelations? relations = population?.Relations ?? crime?.Relations;
        var notes = new List<string>();
        bool ok = true;

        // 1) Штраф в котах: списание с денег игрока.
        if (action.FineAmount is { } fine && fine > 0)
        {
            long money = world.Player.Money;
            long pay = Math.Min(money, fine);
            if (pay > 0) world.Player.Money = money - pay;
            notes.Add(pay == fine
                ? $"штраф {pay} cats списан"
                : $"штраф {fine} cats: списано {pay} (денег не хватило)");
        }

        // 2) Награда за голову у фракции NPC.
        if (action.BountyDelta is { } bountyDelta && bountyDelta != 0)
        {
            if (crime is null)
            {
                ok = false;
                notes.Add("система розыска недоступна");
            }
            else if (bountyDelta > 0)
            {
                int total = crime.AssignBounty(world, playerId, npc.Faction, bountyDelta);
                if (total >= 0) notes.Add($"награда за голову +{bountyDelta} (итого {total} cats)");
                else { ok = false; notes.Add("фракция не выдаёт награды за голову"); }
            }
            else
            {
                int current = player.Bounties?.BookedAmount(crime.Relations, npc.Faction) ?? 0;
                int target = Math.Max(0, current + bountyDelta);
                if (current > 0) crime.ClearBounty(world, playerId, npc.Faction);
                if (target > 0) crime.AssignBounty(world, playerId, npc.Faction, target);
                notes.Add($"награда за голову {current} → {target} cats");
            }
        }

        // 3) Срок заключения: положительный — назначить, 0 — снять.
        if (action.SentenceHours is { } sentenceHours)
        {
            if (sentenceHours > 0)
            {
                player.SentenceStart = world.GameHours;
                player.SentenceLength = sentenceHours;
                notes.Add($"срок заключения: {sentenceHours} ч");
            }
            else
            {
                player.SentenceLength = 0f;
                if (player.IsImprisoned && crime is not null)
                {
                    world.Fixtures.Release(world, playerId, npc.Faction, crime, jailer: false);
                    notes.Add("игрок освобождён, срок снят");
                }
                else
                {
                    notes.Add("срок заключения снят");
                }
            }
        }

        // 4) Основное действие.
        switch (action.Kind)
        {
            case ActionKind.GiveItem:
                if (!GiveItem(population, npc, player, action, notes)) ok = false;
                break;

            case ActionKind.ModifyRelations:
                if (!ModifyRelations(world, relations, npcId, playerId, npc.Faction, action, notes)) ok = false;
                break;

            case ActionKind.Attack:
                world.Defer(new AttackOrder([npcId], playerId)
                {
                    Tick = world.Tick + 1,
                    Cause = "AI-диалог: NPC нападает на игрока",
                });
                notes.Add($"{(string.IsNullOrWhiteSpace(npc.Name) ? "NPC" : npc.Name)} нападает");
                break;

            case ActionKind.Arrest:
                if (!Arrest(world, npcId, playerId, player, notes)) ok = false;
                break;

            case ActionKind.Recruit:
                if (!Recruit(world, population, npcId, player, npc, action, notes)) ok = false;
                break;

            case ActionKind.BuyItem:
                if (!BuyItem(world, population, npc, player, action, notes)) ok = false;
                break;

            case ActionKind.IssueUniform:
                if (!IssueUniform(population, npc, player, action, notes)) ok = false;
                break;

            case ActionKind.None:
                break;
        }

        string message = notes.Count == 0 ? "без изменений" : string.Join("; ", notes);
        return new ActionExecutionResult(ok, message);
    }

    /// <summary>Передаёт предметы из инвентаря NPC в инвентарь игрока без оплаты (с откатом, если места нет).</summary>
    private static bool GiveItem(PopulationData? population, CharacterCold npc, CharacterCold player, ValidatedAction action, List<string> notes)
    {
        if (string.IsNullOrWhiteSpace(action.ItemId) || npc.Inventory is not { } npcInv || player.Inventory is not { } playerInv)
        {
            notes.Add("предмет или инвентарь недоступен");
            return false;
        }

        ItemInstance? sample = FindStack(npcInv, action.ItemId);
        if (sample is null)
        {
            notes.Add($"у NPC нет предмета {action.ItemId}");
            return false;
        }
        string displayName = string.IsNullOrWhiteSpace(sample.Name) ? action.ItemId : sample.Name;

        int want = Math.Max(1, action.Count);
        int moved = TransferItems(population, npcInv, playerInv, action.ItemId, want, out displayName);
        if (moved == 0)
        {
            notes.Add("у игрока нет места для предмета");
            return false;
        }

        notes.Add($"выдано: {displayName} ×{moved}");
        return true;
    }

    /// <summary>
    /// Покупка предмета у NPC: проверяет наличие нужного количества в инвентаре NPC и достаточность
    /// денег у игрока, переносит предметы (с откатом при нехватке места) и только после успешной
    /// передачи списывает согласованную цену (<see cref="ValidatedAction.BuyPrice"/> за всё количество).
    /// При любой неудаче деньги не списываются, предметы остаются у NPC.
    /// </summary>
    private static bool BuyItem(World world, PopulationData? population, CharacterCold npc, CharacterCold player, ValidatedAction action, List<string> notes)
    {
        if (string.IsNullOrWhiteSpace(action.ItemId) || npc.Inventory is not { } npcInv || player.Inventory is not { } playerInv)
        {
            notes.Add("предмет или инвентарь недоступен");
            return false;
        }

        string itemId = action.ItemId;
        ItemInstance? sample = FindStack(npcInv, itemId);
        if (sample is null)
        {
            notes.Add($"у NPC нет предмета {itemId}");
            return false;
        }
        string displayName = string.IsNullOrWhiteSpace(sample.Name) ? itemId : sample.Name;

        int want = Math.Max(1, action.Count);
        int stock = CountItem(npcInv, itemId);
        if (stock < want)
        {
            notes.Add($"у NPC только {stock} шт. ({displayName}), а нужно {want} — сделка не состоялась, деньги не списаны");
            return false;
        }

        int price = Math.Max(0, action.BuyPrice ?? 0);
        long money = world.Player.Money;
        if (price > 0 && money < price)
        {
            notes.Add($"не хватает денег: нужно {price} cats, у игрока {money} cats — сделка не состоялась, деньги не списаны");
            return false;
        }

        int moved = TransferItems(population, npcInv, playerInv, itemId, want, out displayName);
        if (moved == 0)
        {
            notes.Add("у игрока нет места для предмета — сделка не состоялась, деньги не списаны");
            return false;
        }

        // Списание только после успешной передачи предмета (игровой поток один — сумма не изменилась).
        if (price > 0) world.Player.Money = money - price;
        notes.Add(price > 0
            ? $"куплено: {displayName} ×{moved} за {price} cats"
            : $"получено: {displayName} ×{moved} (бесплатно/бартер)");
        return true;
    }

    /// <summary>
    /// Переносит до <paramref name="want"/> штук предмета из инвентаря NPC игроку.
    /// Возвращает число реально перенесённых штук (0 — не удалось; при нехватке места всё возвращается NPC).
    /// </summary>
    private static int TransferItems(PopulationData? population, Inventory npcInv, Inventory playerInv, string itemId, int want, out string displayName)
    {
        displayName = itemId;
        ItemInstance? sample = FindStack(npcInv, itemId);
        if (sample is null) return 0;

        float quality = sample.Quality;
        if (!string.IsNullOrWhiteSpace(sample.Name)) displayName = sample.Name;

        int removed = 0;
        while (removed < want)
        {
            ItemInstance? found = FindStack(npcInv, itemId);
            if (found is null || !npcInv.RemoveOne(found)) break;
            removed++;
        }
        if (removed == 0) return 0;

        ItemInstance? gift = population?.Items.Create(itemId, removed, quality) ?? sample.WithQuantity(removed);
        if (gift is null || !playerInv.Add(gift))
        {
            // откат: возвращаем предметы NPC
            for (int i = 0; i < removed; i++)
            {
                ItemInstance? back = population?.Items.Create(itemId, 1, quality);
                if (back is null || !npcInv.Add(back)) break;
            }
            return 0;
        }
        return removed;
    }

    private static ItemInstance? FindStack(Inventory inventory, string record)
    {
        foreach (ItemInstance item in inventory.All())
        {
            if (string.Equals(item.Record, record, StringComparison.OrdinalIgnoreCase) && item.Quantity > 0)
                return item;
        }
        return null;
    }

    /// <summary>Суммарное количество предмета <paramref name="record"/> во всех стопках инвентаря.</summary>
    private static int CountItem(Inventory inventory, string record)
    {
        int total = 0;
        foreach (ItemInstance item in inventory.All())
        {
            if (string.Equals(item.Record, record, StringComparison.OrdinalIgnoreCase) && item.Quantity > 0)
                total += item.Quantity;
        }
        return total;
    }

    /// <summary>Меняет отношение фракции NPC к игроку (через штатный путь игры, с уведомлениями о порогах).</summary>
    private static bool ModifyRelations(
        World world,
        FactionRelations? relations,
        CharacterId npcId,
        CharacterId playerId,
        int npcFaction,
        ValidatedAction action,
        List<string> notes)
    {
        if (relations is null)
        {
            notes.Add("таблица отношений недоступна");
            return false;
        }
        if (action.RelationDelta == 0) return true;

        int playerFaction = world.Player.Faction;
        if (playerFaction < 0 || playerFaction == npcFaction)
        {
            notes.Add("фракция игрока не определена");
            return false;
        }

        float before = relations.Get(playerFaction, npcFaction);
        PlayerRelations.Add(
            world,
            relations,
            playerFaction,
            npcFaction,
            action.RelationDelta,
            new RelationCause(RelationCauseType.Dialogue, default, npcId, playerId),
            "AI-диалог");
        float after = relations.Get(playerFaction, npcFaction);
        notes.Add($"отношение фракции к игроку {before:0.#} → {after:0.#}");
        return true;
    }

    /// <summary>Арест: стражник в своём городе получает приказ схватить игрока; вне города — нападает.</summary>
    private static bool Arrest(World world, CharacterId npcId, CharacterId playerId, CharacterCold player, List<string> notes)
    {
        ArrestSystem? arrest = world.SystemOf<ArrestSystem>();
        if (arrest is null)
        {
            notes.Add("система ареста недоступна");
            return false;
        }

        bool capture = arrest.CapturesInTown(world, npcId, player);
        if (arrest.ArrestFromDialogue(world, npcId, playerId, capture))
        {
            notes.Add(capture ? "приказ схватить игрока отдан" : "NPC идёт арестовывать игрока");
            return true;
        }

        notes.Add("не удалось отдать приказ об аресте");
        return false;
    }

    /// <summary>
    /// Приём NPC в отряд игрока через штатный путь игры (<see cref="PopulationSystem.JoinPlayerSquad"/>).
    /// Раб перед этим освобождается (<see cref="FixtureRegistry.ClearSlave"/>); животные и заключённые не принимаются.
    /// Если согласована цена (<see cref="ValidatedAction.RecruitPrice"/> &gt; 0), сначала проверяется кошелёк игрока,
    /// а списание происходит только после успешного вступления; при нехватке денег ничего не меняется.
    /// </summary>
    private static bool Recruit(
        World world,
        PopulationData? population,
        CharacterId npcId,
        CharacterCold player,
        CharacterCold npc,
        ValidatedAction action,
        List<string> notes)
    {
        if (population is null)
        {
            notes.Add("данные населения недоступны");
            return false;
        }
        if (npc.IsPlayer)
        {
            notes.Add("NPC уже в отряде игрока");
            return false;
        }
        if (SquadRegistry.IsAnimal(npc))
        {
            notes.Add("животное нельзя принять в отряд через диалог");
            return false;
        }
        if (npc.IsImprisoned)
        {
            notes.Add("NPC в заключении — не может вступить в отряд");
            return false;
        }

        PopulationSystem? populationSystem = world.SystemOf<PopulationSystem>();
        if (populationSystem is null)
        {
            notes.Add("система населения недоступна");
            return false;
        }

        string? refusal = DialogueSystem.RecruitRefusal(world, population, npcId);
        if (refusal is not null)
        {
            notes.Add(TranslateRecruitRefusal(refusal));
            return false;
        }

        // Активный отряд игрока; если он не задан/не найден — отряд персонажа игрока.
        int squadId = world.Player.Squad;
        if (world.Squads.Find(squadId) is null) squadId = player.SquadId;
        if (squadId < 0 || world.Squads.Find(squadId) is null)
        {
            notes.Add("у игрока нет отряда");
            return false;
        }

        // Цена найма: при нехватке денег отказываем до любых изменений в мире.
        int price = Math.Max(0, action.RecruitPrice ?? 0);
        long money = world.Player.Money;
        if (price > 0 && money < price)
        {
            notes.Add($"не хватает денег: нужно {price} cats, у игрока {money} cats — наём не состоялся, деньги не списаны");
            return false;
        }

        bool freedSlave = false;
        if (npc.SlaveState != 0)
        {
            FixtureRegistry.ClearSlave(world, npc);
            freedSlave = true;
        }

        if (!populationSystem.JoinPlayerSquad(world, npcId, squadId))
        {
            notes.Add(freedSlave
                ? "раб освобождён, но не смог вступить в отряд (отряд недоступен или заполнен)"
                : "не удалось принять NPC в отряд (отряд недоступен или заполнен)");
            return false;
        }

        string name = string.IsNullOrWhiteSpace(npc.Name) ? "NPC" : npc.Name;
        if (price > 0)
        {
            // Списание только после успешного вступления (игровой поток один — сумма не изменилась).
            world.Player.Money = money - price;
            notes.Add(freedSlave
                ? $"{name} освобождён из рабства и вступил в отряд игрока (оплачено {price} cats)"
                : $"{name} вступил в отряд игрока (оплачено {price} cats)");
        }
        else
        {
            notes.Add(freedSlave
                ? $"{name} освобождён из рабства и вступил в отряд игрока"
                : $"{name} вступил в отряд игрока");
        }
        return true;
    }

    /// <summary>Переводит стандартные отказы <see cref="DialogueSystem.RecruitRefusal"/> на русский.</summary>
    private static string TranslateRecruitRefusal(string refusal) => refusal switch
    {
        "you have no squad" => "у игрока нет отряда",
        "your squad is full" => "отряд игрока заполнен",
        "that character cannot be recruited" => "этого персонажа нельзя принять в отряд",
        _ when refusal.EndsWith(" is dead", StringComparison.Ordinal) => "NPC мёртв",
        _ when refusal.EndsWith(" is already in your squad", StringComparison.Ordinal) => "NPC уже в отряде игрока",
        _ => "отказ: " + refusal,
    };

    /// <summary>Выдача стартовой униформы при вступлении во фракцию.</summary>
    private static bool IssueUniform(PopulationData? population, CharacterCold npc, CharacterCold player, ValidatedAction action, List<string> notes)
    {
        if (population is null) return false;

        // Получаем имя фракции NPC.
        string factionName = "";
        try
        {
            factionName = population.FactionRecord(npc.Faction)?.Name ?? string.Empty;
        }
        catch
        {
            factionName = string.Empty;
        }
        if (string.IsNullOrEmpty(factionName)) return false;

        // Ищем уже выданную униформу.
        string uniformKey = factionName.ToLowerInvariant().Replace(" ", "_");
        bool alreadyIssued = IssuedUniformFactions.Contains(uniformKey);

        if (alreadyIssued)
        {
            notes.Add($"Униформа {factionName} уже выдана");
            return true;
        }

        // Выдаём стартовый комплект через инвентарь игрока.
        string[] starterItems = StarterEquipmentFor(factionName);
        foreach (string itemId in starterItems)
        {
            if (player.Inventory is not null)
            {
                ItemInstance? item = population.Items.Create(itemId, 1, 0.8f);
                if (item is not null && player.Inventory.Add(item))
                    notes.Add($"выдано: {itemId}");
                else
                    notes.Add($"не удалось выдать {itemId}");
            }
            else
            {
                notes.Add($"инвентарь игрока недоступен");
            }
        }

        IssuedUniformFactions.Add(uniformKey);

        notes.Add($"выдана стартовая униформа {factionName}: {starterItems.Length} предметов");
        return true;
    }

    private static string[] StarterEquipmentFor(string faction)
    {
        if (string.IsNullOrWhiteSpace(faction)) return new[] { "armour_01", "legs_01", "boots_01", "weapon_spear_01" };

        string lower = faction.ToLowerInvariant();
        if (lower.Contains("свято") && (lower.Contains("нац") || lower.Contains("брат")))
            return new[] { "armour_01", "legs_01", "boots_01", "weapon_spear_01", "book_holy_flame" };
        if (lower.Contains("шек"))
            return new[] { "armour_02", "legs_02", "boots_01", "weapon_spear_02" };
        if (lower.Contains("союз") || lower.Contains("город") || lower.Contains("uc"))
            return new[] { "armour_03", "legs_03", "boots_02", "weapon_sword_01" };

        return new[] { "armour_01", "legs_01", "boots_01", "weapon_spear_01" };
    }
}
