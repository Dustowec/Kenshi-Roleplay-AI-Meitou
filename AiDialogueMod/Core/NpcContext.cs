// SPDX-License-Identifier: GPL-3.0-or-later
namespace AiDialogueMod.Core;

/// <summary>Предмет, доступный NPC для выдачи через <c>give_item</c> (белый список).</summary>
public sealed record NpcItem(string ItemId, string DisplayName, int Count);

/// <summary>
/// Снимок данных NPC и мира на момент старта диалога. Не содержит типов Meitou —
/// его собирает адаптер, а контроллер диалога работает только с этим DTO.
/// </summary>
public sealed class NpcContext
{
    /// <summary>Строковый id NPC (стабильный id персонажа в мире).</summary>
    public string NpcId { get; init; } = string.Empty;

    /// <summary>Отображаемое имя NPC.</summary>
    public string Name { get; init; } = string.Empty;

    /// <summary>Раса NPC (название из данных игры).</summary>
    public string Race { get; init; } = string.Empty;

    /// <summary>Пол NPC: «мужчина», «женщина» или «неизвестно».</summary>
    public string Gender { get; init; } = string.Empty;

    /// <summary>Название фракции NPC.</summary>
    public string Faction { get; init; } = string.Empty;

    /// <summary>Должность/роль NPC (лидер, глава города, именной NPC и т.п.).</summary>
    public string Role { get; init; } = string.Empty;

    /// <summary>Текущий день игры (для записей памяти).</summary>
    public int Day { get; init; }

    /// <summary>Отношение фракции NPC к игроку (как в игре, например -100..100).</summary>
    public float PlayerRelation { get; init; }

    /// <summary>Есть ли на NPC награда за голову (баунти/розыск).</summary>
    public bool HasBounty { get; init; }

    /// <summary>Сумма награды за голову, если есть.</summary>
    public int BountyAmount { get; init; }

    /// <summary>Есть ли у NPC протезы (робо-конечности).</summary>
    public bool HasProsthetics { get; init; }

    /// <summary>Находится ли NPC в бою прямо сейчас.</summary>
    public bool IsInCombat { get; init; }

    // ---------------------------------------------------------------- персонаж игрока

    /// <summary>Имя персонажа игрока, ведущего диалог.</summary>
    public string PlayerName { get; init; } = string.Empty;

    /// <summary>Раса персонажа игрока.</summary>
    public string PlayerRace { get; init; } = string.Empty;

    /// <summary>Пол персонажа игрока.</summary>
    public string PlayerGender { get; init; } = string.Empty;

    /// <summary>Название фракции, к которой относится игрок.</summary>
    public string PlayerFaction { get; init; } = string.Empty;

    /// <summary>Сколько котов у игрока на момент старта диалога (ориентир для цены найма).</summary>
    public long PlayerMoney { get; init; }

    /// <summary>Надетые на игрока вещи (слот — название), например «голова: Шлем…».</summary>
    public IReadOnlyList<string> PlayerEquipment { get; init; } = [];

    /// <summary>Оружие игрока (что в руках/за спиной), если есть.</summary>
    public IReadOnlyList<string> PlayerWeapons { get; init; } = [];

    /// <summary>Белый список предметов, которые NPC реально может выдать (из его инвентаря/пула).</summary>
    public IReadOnlyList<NpcItem> AvailableItems { get; init; } = [];

    // ---------------------------------------------------------------- ранги и субординация

    /// <summary>Ранг игрока у фракции данного NPC (0–6): <c>0</c> — чужак, <c>1</c> — новичок, ..., <c>6</c> — лидер.</summary>
    public int PlayerRank { get; init; }

    /// <summary>Звание игрока, соответствующее текущему рангу (например «Послушник Святого Братства»).</summary>
    public string PlayerTitle { get; init; } = string.Empty;

    /// <summary>Ранг NPC (1–6): <c>1</c> — новичок/патрульный, ..., <c>6</c> — лидер (Феникс/Эсата/Тэнггу).</summary>
    public int NpcRank { get; init; }

    /// <summary>Если <c>true</c>, игрок нарушил субординацию (прыжок через голову) — NPC должен отчитать.</summary>
    public bool IsChainOfCommandBroken { get; init; }

    /// <summary>Путь к файлу регламента, соответствующему фракции (например <c>regulations/holy_nation_hierarchy.md</c>).</summary>
    public string RegulationFile { get; init; } = string.Empty;

    /// <summary>Является ли NPC выдающим униформу при вступлении (Начальник тюрьмы, Капитан, Баян и т.п., Ранг 3–5).</summary>
    public bool IsUniformIssuer { get; init; }

    /// <summary>Имя регламента для отображения (например «Святая нация», «Шеки», «Союзные Города»).</summary>
    public string RegulationName { get; init; } = string.Empty;

    /// <summary>Проверяет, входит ли <paramref name="itemId"/> в белый список доступных предметов.</summary>
    public bool HasItem(string? itemId)
    {
        if (string.IsNullOrWhiteSpace(itemId)) return false;

        foreach (NpcItem item in AvailableItems)
        {
            if (string.Equals(item.ItemId, itemId, StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }

    /// <summary>Вычисляет ранг игрока по текущей репутации у фракции NPC.</summary>
    public static int ComputePlayerRank(float relation) =>
        relation switch
        {
            < 10f => 0,
            <= 24f => 1,
            <= 39f => 2,
            <= 54f => 3,
            <= 74f => 4,
            <= 89f => 5,
            _ => 6,
        };

    /// <summary>Вычисляет ранг NPC по его должности/имени.</summary>
    public static int ComputeNpcRank(string role, string name)
    {
        // Лидеры и ключевые персонажи
        if (name.Contains("Феникс", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("Phoenix", StringComparison.OrdinalIgnoreCase)) return 6;
        if (name.Contains("Эсата", StringComparison.OrdinalIgnoreCase) || name.Contains("Esata", StringComparison.OrdinalIgnoreCase)) return 6;
        if (name.Contains("Тэнггу", StringComparison.OrdinalIgnoreCase) || name.Contains("Tenggu", StringComparison.OrdinalIgnoreCase)) return 6;

        // Инквизиторы, лорды — ранг 5
        if (name.Contains("Инквизитор", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("Inquisitor", StringComparison.OrdinalIgnoreCase)) return 5;
        if (name.Contains("Лорд", StringComparison.OrdinalIgnoreCase) || name.Contains("Lord", StringComparison.OrdinalIgnoreCase)) return 5;
        if (name.Contains("Начальник тюрьмы", StringComparison.OrdinalIgnoreCase)) return 5;

        // Советники, командующие — ранг 4
        if (name.Contains("Баян", StringComparison.OrdinalIgnoreCase) || name.Contains("Bayan", StringComparison.OrdinalIgnoreCase)) return 4;
        if (name.Contains("Советник", StringComparison.OrdinalIgnoreCase) || name.Contains("Commander", StringComparison.OrdinalIgnoreCase)) return 4;
        if (name.Contains("Начальник тюрьмы", StringComparison.OrdinalIgnoreCase)) return 5;

        // Старшие паладины, капитаны — ранг 3
        if (role.Contains("Старший", StringComparison.OrdinalIgnoreCase) || role.Contains("Капитан", StringComparison.OrdinalIgnoreCase)) return 3;
        if (name.Contains("Старший", StringComparison.OrdinalIgnoreCase) || name.Contains("Капитан", StringComparison.OrdinalIgnoreCase)) return 3;

        // Паладины, стражники — ранг 2
        if (role.Contains("Паладин", StringComparison.OrdinalIgnoreCase) || role.Contains("Стражник", StringComparison.OrdinalIgnoreCase)) return 2;
        if (name.Contains("Паладин", StringComparison.OrdinalIgnoreCase)) return 2;

        // Новички, патрульные, стража — ранг 1
        return 1;
    }

    /// <summary>Проверяет, нарушена ли субординация при обращении к NPC.</summary>
    public bool IsSubordinationBroken(bool isHolyBrotherhoodEntry = false)
    {
        if (IsChainOfCommandBroken) return true;
        // Если это вступление в Святое Братство у Феникса — не считаем нарушением
        if (isHolyBrotherhoodEntry) return false;
        return NpcRank - PlayerRank > 1;
    }
}
