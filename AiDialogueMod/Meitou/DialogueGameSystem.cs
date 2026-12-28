// SPDX-License-Identifier: GPL-3.0-or-later
using Meitou.Simulation;
using Meitou.Simulation.Population;

namespace AiDialogueMod.Meitou;

/// <summary>
/// Система мира: единственная точка входа мода на игровом потоке.
/// Реализует <see cref="IPausedCommandHandler"/>, поэтому её <see cref="Inputs"/> вызывается
/// и в обычном тике, и в паузном шаге интерфейса — именно там применяются команды мода
/// (<see cref="IPausedCommand"/>) и действия над миром, пока диалог держит игру на паузе.
/// </summary>
public sealed class DialogueGameSystem : IPausedCommandHandler
{
    private readonly DialogueHost _host;
    private readonly Action<string> _log;

    /// <summary>Создаёт систему; <paramref name="population"/> — данные населения мира (<c>SystemBuildContext.Data</c>).</summary>
    public DialogueGameSystem(DialogueHost host, PopulationData? population, Action<string>? log = null)
    {
        _host = host ?? throw new ArgumentNullException(nameof(host));
        _log = log ?? (_ => { });
        _host.SetPopulation(population);
    }

    /// <summary>
    /// Serial-фаза (тик или паузный шаг): подхватить папку сейва, удержать срок заключения
    /// и передать команды мода координатору.
    /// </summary>
    public void Inputs(World world, IReadOnlyList<SimCommand> commands)
    {
        try
        {
            _host.SyncSaveFolder(world);
            _host.ApplySentenceOverride(world);

            if (commands.Count == 0) return;

            foreach (SimCommand command in commands)
            {
                switch (command)
                {
                    case DialogueStartCommand:
                    case DialoguePlayerMessageCommand:
                    case DialogueEndCommand:
                    case DialogueApplyActionCommand:
                        _host.OnGameThread(world, command);
                        break;
                }
            }
        }
        catch (Exception ex)
        {
            // исключение из Inputs отключило бы систему в этом мире — не даём этому случиться
            _log($"[system] inputs: {ex}");
        }
    }

    /// <summary>Serial-фаза каждого тика: подхватываем смену мира/сейва.</summary>
    public void SlowWorld(World world)
    {
        try
        {
            _host.SyncSaveFolder(world);
        }
        catch (Exception ex)
        {
            _log($"[system] slow world: {ex.Message}");
        }
    }
}
