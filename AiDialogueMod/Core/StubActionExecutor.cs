// SPDX-License-Identifier: GPL-3.0-or-later
namespace AiDialogueMod.Core;

/// <summary>
/// Заглушка исполнителя действий: только пишет в лог, ничего не меняет в мире.
/// Используется, пока нет привязки к Meitou.Simulation, и в unit-тестах.
/// </summary>
public sealed class StubActionExecutor : IInGameActionExecutor
{
    private readonly Action<string> _log;

    public StubActionExecutor(Action<string>? log = null) => _log = log ?? (_ => { });

    public Task<ActionExecutionResult> ExecuteAsync(
        NpcContext npc,
        ValidatedAction action,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(npc);
        ArgumentNullException.ThrowIfNull(action);

        _log($"[stub-action] npc={npc.NpcId}: {action.Kind} item={action.ItemId} count={action.Count} delta={action.RelationDelta}");
        return Task.FromResult(new ActionExecutionResult(false, "исполнитель действий ещё не подключён"));
    }
}
