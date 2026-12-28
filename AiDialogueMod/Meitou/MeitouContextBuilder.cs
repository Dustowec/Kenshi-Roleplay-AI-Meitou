// SPDX-License-Identifier: GPL-3.0-or-later
using AiDialogueMod.Core;
using Meitou.Data.Gameplay;
using Meitou.Simulation;
using Meitou.Simulation.Crime;
using Meitou.Simulation.Factions;
using Meitou.Simulation.Items;
using Meitou.Simulation.Population;

namespace AiDialogueMod.Meitou;

/// <summary>
/// Собирает <see cref="NpcContext"/> из живого мира Meitou (только serial-фаза / игровой поток:
/// читает <see cref="World"/> и таблицу персонажей).
/// </summary>
public static class MeitouContextBuilder
{
    /// <summary>
    /// Строит контекст NPC <paramref name="npcId"/> с точки зрения персонажа игрока <paramref name="playerId"/>.
    /// Возвращает <c>null</c> и текст ошибки в <paramref name="error"/>, если NPC недоступен.
    /// </summary>
    public static NpcContext? Build(
        World world,
        CharacterId npcId,
        CharacterId playerId,
        PopulationData? population,
        out string? error)
    {
        error = null;

        CharacterTable table = world.Characters;
        if (!table.TryResolveNext(npcId, out int npcSlot) || table.Cold(npcSlot) is not { } npc)
        {
            error = "NPC не найден в мире (возможно, ушёл или погиб)";
            return null;
        }
        if (npc.IsPlayer)
        {
            error = "Выбран персонаж игрока — кликните по NPC и нажмите V";
            return null;
        }

        // Устойчивый строковый id для файла памяти: RecordId записи персонажа,
        // а для безымянных/сгенерированных — LastingId.
        string npcKey = !string.IsNullOrWhiteSpace(npc.RecordId)
            ? npc.RecordId.Trim()
            : "lasting_" + npc.LastingId.Value.ToString(System.Globalization.CultureInfo.InvariantCulture);

        CharacterCold? playerCold = table.TryResolveNext(playerId, out int playerSlot) ? table.Cold(playerSlot) : null;
        FactionRelations? relations = population?.Relations ?? world.SystemOf<CrimeSystem>()?.Relations;

        // Имя фракции NPC.
        string factionName = string.Empty;
        try
        {
            factionName = population?.FactionRecord(npc.Faction)?.Name ?? string.Empty;
        }
        catch (Exception)
        {
            factionName = string.Empty;
        }

        int playerFaction = world.Player is { } player && player.Faction >= 0
            ? player.Faction
            : relations?.PlayerFaction ?? -1;

        float relation = relations is not null && playerFaction >= 0 ? relations.Get(playerFaction, npc.Faction) : 0f;

        // Награда за голову игрока со стороны фракции NPC (розыск/штраф).
        int bountyAmount = 0;
        if (relations is not null && playerCold?.Bounties is { } ledger)
            bountyAmount = ledger.BookedAmount(relations, npc.Faction);
        if (bountyAmount < 0) bountyAmount = 0;

        // Предметы из инвентаря NPC (белый список для give_item), агрегируем по Record.
        var items = new List<NpcItem>();
        if (npc.Inventory is { } inventory)
        {
            var counts = new Dictionary<string, (string Name, int Count)>(StringComparer.OrdinalIgnoreCase);
            foreach (ItemInstance item in inventory.All())
            {
                if (item is null || string.IsNullOrWhiteSpace(item.Record) || item.Quantity <= 0) continue;

                string name = string.IsNullOrWhiteSpace(item.Name) ? item.Record : item.Name;
                if (counts.TryGetValue(item.Record, out var prev))
                    counts[item.Record] = (prev.Name, prev.Count + item.Quantity);
                else
                    counts[item.Record] = (name, item.Quantity);
            }

            foreach (var pair in counts)
                items.Add(new NpcItem(pair.Key, pair.Value.Name, pair.Value.Count));
        }

        string role = (SquadRole)npc.Role switch
        {
            SquadRole.Leader => "лидер отряда",
            SquadRole.Slave => "раб",
            _ => string.Empty,
        };

        int day = (int)(world.GameHours / 24.0) + 1;

        var playerEquipment = new List<string>();
        var playerWeapons = new List<string>();
        if (playerCold is not null)
        {
            if (playerCold.Inventory is { } playerInventory)
            {
                foreach (ItemInstance item in playerInventory.Items)
                {
                    if (item is null || item.Quantity <= 0 || !InventoryCommands.IsEquipmentSection(item.Section)) continue;
                    string itemName = string.IsNullOrWhiteSpace(item.Name) ? item.Record : item.Name.Trim();
                    playerEquipment.Add($"{SectionLabel(item.Section)}: {itemName}");
                }
            }

            if (playerCold.Fighter?.Weapon?.Data is { } weapon && !string.IsNullOrWhiteSpace(weapon.Name))
                playerWeapons.Add(weapon.Name.Trim());
            if (playerCold.Fighter?.BackWeapon?.Data is { } backWeapon && !string.IsNullOrWhiteSpace(backWeapon.Name))
                playerWeapons.Add(backWeapon.Name.Trim());
        }

        string playerFactionName = string.Empty;
        try
        {
            playerFactionName = playerFaction >= 0 ? population?.FactionRecord(playerFaction)?.Name ?? string.Empty : string.Empty;
        }
        catch (Exception)
        {
            playerFactionName = string.Empty;
        }

        // Вычисляем ранги.
        int playerRank = NpcContext.ComputePlayerRank(relation);
        string playerTitle = PlayerTitleOf(playerRank);
        int npcRank = NpcContext.ComputeNpcRank(role, npc.Name ?? string.Empty);

        // Определяем регламент по фракции.
        (string regFile, string regName) = RegulationOf(factionName);

        // Определяем, выдаёт ли NPC униформу при вступлении.
        bool isUniformIssuer = npcRank >= 3 && npcRank <= 5;

        // Проверяем, нарушена ли субординация (прыжок через голову).
        bool chainBroken = false;
        if (playerCold is not null)
        {
            // Если игрок обращается напрямую к лидеру (ранг 6), а его ранг < 4 — это нарушение.
            if (npcRank == 6 && playerRank < 4)
                chainBroken = true;
            else if (npcRank - playerRank > 1)
                chainBroken = true;
        }

        return new NpcContext
        {
            NpcId = npcKey,
            Name = string.IsNullOrWhiteSpace(npc.Name) ? npcKey : npc.Name.Trim(),
            Race = RaceNameOf(npc),
            Gender = GenderOf(npc),
            Faction = factionName,
            Role = role,
            Day = day,
            PlayerRelation = relation,
            HasBounty = bountyAmount > 0,
            BountyAmount = bountyAmount,
            HasProsthetics = npc.Medical?.HasProsthetics == true,
            IsInCombat = npc.InCombat,
            // Ранги и субординация.
            PlayerRank = playerRank,
            PlayerTitle = playerTitle,
            NpcRank = npcRank,
            IsChainOfCommandBroken = chainBroken,
            RegulationFile = regFile,
            RegulationName = regName,
            IsUniformIssuer = isUniformIssuer,
            PlayerName = string.IsNullOrWhiteSpace(playerCold?.Name) ? (world.Player is { } pl ? $"Игрок #{pl.Faction}" : "Игрок") : playerCold.Name.Trim(),
            PlayerRace = playerCold is null ? string.Empty : RaceNameOf(playerCold),
            PlayerGender = playerCold is null ? string.Empty : GenderOf(playerCold),
            PlayerFaction = playerFactionName,
            PlayerMoney = world.Player is { } wallet ? wallet.Money : 0,
            PlayerEquipment = playerEquipment,
            PlayerWeapons = playerWeapons,
            AvailableItems = items,
        };
    }

    private static string RaceNameOf(CharacterCold cold)
    {
        string? name = cold.Race?.Name;
        if (string.IsNullOrWhiteSpace(name)) name = cold.Race?.StringId;
        return string.IsNullOrWhiteSpace(name) ? "неизвестно" : name.Trim();
    }

    private static string GenderOf(CharacterCold cold)
    {
        bool? female = cold.Appearance?.Female ?? cold.OwnAppearance?.Female;
        return female switch
        {
            true => "женщина",
            false => "мужчина",
            _ => "неизвестно",
        };
    }

    private static string SectionLabel(string section) => section switch
    {
        "head" => "голова",
        "armour" => "броня",
        "shirt" => "рубаха",
        "legs" => "штаны",
        "boots" => "обувь",
        "belt" => "пояс",
        "back" => "спина",
        "hip" => "бедро",
        "backpack_attach" => "рюкзак",
        _ => section,
    };

    // ---------------------------------------------------------------- ранги и регламенты

    private static string PlayerTitleOf(int rank)
    {
        return rank switch
        {
            0 => "Чужак",
            1 => "Послушник Святого Братства",
            2 => "Паладин",
            3 => "Старший паладин",
            4 => "Начальник тюрьмы",
            5 => "Инквизитор",
            _ => "Десница Феникса",
        };
    }

    private static (string file, string name) RegulationOf(string factionName)
    {
        if (string.IsNullOrWhiteSpace(factionName))
            return (string.Empty, string.Empty);

        string lower = factionName.ToLowerInvariant();
        // Святое Братство / Святой Нации
        if (lower.Contains("свято") && (lower.Contains("брат") || lower.Contains("нац")))
            return ("regulations/holy_nation_hierarchy.md", "Святая нация");
        // Шеки
        if (lower.Contains("шек"))
            return ("regulations/shek_hierarchy.md", "Шеки");
        // Союзные Города
        if (lower.Contains("союз") || lower.Contains("город") || lower.Contains("uc"))
            return ("regulations/uc_hierarchy.md", "Союзные Города");

        return (string.Empty, string.Empty);
    }
}
