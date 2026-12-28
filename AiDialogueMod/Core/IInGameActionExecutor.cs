// SPDX-License-Identifier: GPL-3.0-or-later
namespace AiDialogueMod.Core;

/// <summary>
/// Мост между контроллером диалога и игровым движком (Meitou.Simulation).
/// Реализация получает уже проверенное и зажатое action — контроллер гарантирует,
/// что <c>item_id</c> в белом списке NPC, а <c>count</c> и <c>relation_delta</c>
/// в допустимых пределах.
/// </summary>
public interface IInGameActionExecutor
{
    /// <summary>Исполняет действие в игре. Реализация обязана быть потокобезопасной.</summary>
    Task<ActionExecutionResult> ExecuteAsync(
        NpcContext npc,
        ValidatedAction action,
        CancellationToken cancellationToken = default);
}
