// SPDX-License-Identifier: GPL-3.0-or-later
namespace AiDialogueMod.Core;

/// <summary>Игровое действие, которое NPC может совершить в ответ на реплику игрока.</summary>
public enum ActionKind
{
    None,
    GiveItem,
    ModifyRelations,
    Attack,
    Arrest,

    /// <summary>NPC соглашается и вступает в отряд игрока (становится бойцом отряда).</summary>
    Recruit,

    /// <summary>Выдача стартовой униформы при вступлении во фракцию.</summary>
    IssueUniform,

    /// <summary>NPC продаёт предмет из своего инвентаря игроку за согласованную цену (сделка купли-продажи).</summary>
    BuyItem,
}

/// <summary>
/// Проверенное и зажатое клампами действие, готовое к исполнению.
/// <para>
/// Дополнительные параметры (могут идти вместе с любым действием, в т.ч. с <see cref="ActionKind.None"/>):
/// <see cref="FineAmount"/> — штраф в котах с отряда игрока (null — не трогать);
/// <see cref="BountyDelta"/> — изменение награды за голову у фракции NPC (null — не менять);
/// <see cref="SentenceHours"/> — срок заключения в часах (null — не менять, 0 — снять срок);
/// <see cref="RecruitPrice"/> — согласованная цена найма в котах (только для <see cref="ActionKind.Recruit"/>; null или 0 — бесплатно);
/// <see cref="BuyPrice"/> — согласованная цена покупки в котах за всё количество предметов (только для <see cref="ActionKind.BuyItem"/>; null или 0 — бесплатно/бартер).
/// </para>
/// </summary>
public sealed record ValidatedAction(
    ActionKind Kind,
    string? ItemId = null,
    int Count = 0,
    int RelationDelta = 0,
    string? RawAction = null,
    int? FineAmount = null,
    int? BountyDelta = null,
    int? SentenceHours = null,
    int? RecruitPrice = null,
    int? BuyPrice = null)
{
    public static readonly ValidatedAction None = new(ActionKind.None);

    /// <summary>Есть ли у действия хоть какой-то эффект (основное действие или дополнительные параметры).</summary>
    public bool HasEffect =>
        Kind != ActionKind.None || FineAmount is not null || BountyDelta is not null || SentenceHours is not null;
}

/// <summary>Результат исполнения действия в игре.</summary>
public sealed record ActionExecutionResult(bool Executed, string? Message = null);

/// <summary>Итог одного хода диалога: что сказал NPC и что было сделано.</summary>
public sealed record DialogueTurnResult(
    string Speech,
    ActionKind Action,
    bool ActionExecuted,
    string? ActionMessage,
    string? NewWorldEvent,
    int PlayerTurns);
