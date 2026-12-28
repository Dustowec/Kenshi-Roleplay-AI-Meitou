// SPDX-License-Identifier: GPL-3.0-or-later
using AiDialogueMod.Core;
using AiDialogueMod.Services;
using Meitou.Game.Host.Input;
using Meitou.Game.Ui;
using Meitou.Modding;
using Meitou.Simulation;
using Meitou.Simulation.Population;

namespace AiDialogueMod.Meitou;

/// <summary>
/// Координатор игрового слоя: связывает UI-поток (хоткей, окно диалога), игровой поток
/// (команды в <see cref="DialogueGameSystem.Inputs"/>) и фоновые задачи LLM.
/// </summary>
public sealed class DialogueHost
{
    private readonly ModContext _mod;
    private readonly ModConfig _config;
    private readonly DialogueSessionController _controller;
    private readonly MemoryStorageService _memory;
    private readonly MeitouActionExecutor _executor;
    private readonly DialogueUiState _state = new();
    private readonly Action<string> _log;

    private ModPauseHold? _pauseHold;
    private CharacterId _npcId;
    private CharacterId _playerId;
    private NpcContext? _npcContext;
    private PopulationData? _population;

    private World? _lastWorld;
    private string? _lastSaveFolder;

    /// <summary>Срок заключения, который надо удержать после водворения в клетку (см. ApplySentenceOverride).</summary>
    private int? _sentenceOverride;

    public DialogueHost(
        ModContext mod,
        ModConfig config,
        DialogueSessionController controller,
        MemoryStorageService memory,
        MeitouActionExecutor executor,
        Action<string>? log = null)
    {
        _mod = mod ?? throw new ArgumentNullException(nameof(mod));
        _config = config ?? throw new ArgumentNullException(nameof(config));
        _controller = controller ?? throw new ArgumentNullException(nameof(controller));
        _memory = memory ?? throw new ArgumentNullException(nameof(memory));
        _executor = executor ?? throw new ArgumentNullException(nameof(executor));
        _log = log ?? (_ => { });
    }

    /// <summary>Состояние окна диалога (для отрисовки).</summary>
    public DialogueUiState State => _state;

    /// <summary>Текущий игрок (для переопределения срока в системе).</summary>
    internal CharacterId PlayerId => _playerId;

    /// <summary>Желаемый срок заключения (часы), если он был задан действием.</summary>
    internal int? SentenceOverride => _sentenceOverride;

    // ================================================================== UI-поток

    /// <summary>
    /// Обработка нажатия клавиши интерфейса: физическая клавиша V (в русской раскладке — «м»).
    /// Если выбран NPC — открывает окно диалога, ставит игру на паузу и шлёт команду старта.
    /// </summary>
    public bool TryStartFromKey(UiKeyInput input)
    {
        try
        {
            if (input.Kind != UiKeyInputKind.Down) return false;
            if (input.Key != Key.V) return false;
            if (input.Ctrl || input.Shift || input.Alt) return false;
            if (_state.IsOpen) return false;

            WorldSnapshot? snapshot = input.Snapshot;
            if (snapshot?.Characters is not { } characters) return false;

            // цель — NPC, по которому кликнули в мире (Inspected), либо выделенный NPC (не персонаж игрока).
            // Selected/FirstSelected — это выделение отряда игрока, а клик по чужому NPC ставит Inspected.
            CharacterSnapshot? target = null;
            foreach (CharacterSnapshot c in characters)
            {
                if (c is not null && c.Inspected && !c.IsPlayer) { target = c; break; }
            }
            if (target is null)
            {
                foreach (CharacterSnapshot c in characters)
                {
                    if (c is not null && c.FirstSelected && !c.IsPlayer) { target = c; break; }
                }
            }
            if (target is null)
            {
                foreach (CharacterSnapshot c in characters)
                {
                    if (c is not null && c.Selected && !c.IsPlayer) { target = c; break; }
                }
            }
            if (target is null)
            {
                _log("[ui] V: NPC не выбран (кликните по NPC в мире)");
                return false;
            }

            CharacterId player = PickPlayerCharacter(snapshot);
            if (_state.IsOpen) return false;

            _npcContext = null;
            _npcId = target.Id;
            _playerId = player;

            _pauseHold = _mod.Interface?.HoldPause();
            _state.Open(target.Name ?? "NPC", string.Empty);
            input.Enqueue(new DialogueStartCommand(target.Id, player) { Tick = input.Tick });
            _log($"[ui] V: старт диалога с {target.Name} ({target.Id})");
            return true;
        }
        catch (Exception ex)
        {
            _log($"[ui] hotkey: {ex.Message}");
            return false;
        }
    }

    /// <summary>Текст в поле ввода изменился.</summary>
    public void OnInputChanged(string text) => _state.SetInput(text);

    /// <summary>Кнопка «Отправить» или Enter: отправляет реплику игрока.</summary>
    public void OnSend()
    {
        try
        {
            if (!_state.IsOpen || _state.IsBusy) return;

            string text = _state.TakeInput();
            if (text.Length == 0) return;

            _state.Append(DialogueLineKind.Player, text);
            _state.SetBusy(true);
            _mod.Enqueue(new DialoguePlayerMessageCommand(text) { Tick = _mod.Tick });
        }
        catch (Exception ex)
        {
            _log($"[ui] send: {ex.Message}");
        }
    }

    /// <summary>Кнопка «Закончить разговор»: закрывает окно, снимает паузу и шлёт команду завершения.</summary>
    public void OnEnd()
    {
        try
        {
            if (!_state.IsOpen) return;

            _log("[ui] end dialogue");
            CloseUi();
            _mod.Enqueue(new DialogueEndCommand { Tick = _mod.Tick });
        }
        catch (Exception ex)
        {
            _log($"[ui] end: {ex.Message}");
        }
    }

    /// <summary>Каждый кадр на host-потоке: закрывает окно, если холд паузы снят (загружен другой мир/сейв).</summary>
    public void OnFrame(ModFrame frame)
    {
        try
        {
            if (!_state.IsOpen) return;
            if (_pauseHold is { } hold && !hold.Held)
            {
                _log("[ui] pause hold released (мир сменился) — закрываю окно");
                _pauseHold = null;
                _npcContext = null;
                _state.Close();
            }
        }
        catch (Exception ex)
        {
            _log($"[ui] frame: {ex.Message}");
        }
    }

    /// <summary>Игра записала сейв в папку <paramref name="folder"/>: для новой игры переносим память из «unsaved».</summary>
    public void OnSaveWritten(string folder)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(folder)) return;
            if (_memory.SaveName != MemoryStorageService.UnsavedSaveName) return;
            string name = Path.GetFileName(folder.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
            if (name.StartsWith("autosave", StringComparison.OrdinalIgnoreCase)) return;
            _memory.SetSaveFolder(folder);
        }
        catch (Exception ex)
        {
            _log($"[save] {ex.Message}");
        }
    }

    /// <summary>Строка статуса для отладочной команды F10.</summary>
    public string DebugStatus()
    {
        DialogueUiSnapshot snap = _state.Snapshot();
        return $"AiDialogueMod: open={snap.IsOpen}, busy={snap.Busy}, npc={snap.NpcName}, save={_memory.SaveName}, lines={snap.Lines.Count}";
    }

    // ================================================================== игровой поток (serial)

    /// <summary>Вызывается системой при построении мира: сохраняет <see cref="PopulationData"/>.</summary>
    public void SetPopulation(PopulationData? population) => _population = population;

    /// <summary>Подхватывает папку текущего сейва из <see cref="World.Start"/> при смене мира.</summary>
    public void SyncSaveFolder(World world)
    {
        string? folder = world.Start.SaveFolder;
        if (ReferenceEquals(world, _lastWorld) && string.Equals(folder, _lastSaveFolder, StringComparison.Ordinal)) return;

        _lastWorld = world;
        _lastSaveFolder = folder;
        _memory.SetSaveFolder(folder);
    }

    /// <summary>
    /// Удерживает заданный срок заключения: при водворении в клетку игра пересчитывает срок из суммы
    /// награды (SentenceHours), поэтому один раз (и при повторной посадке) возвращаем наш срок.
    /// </summary>
    public void ApplySentenceOverride(World world)
    {
        if (_sentenceOverride is not { } want) return;

        CharacterTable table = world.Characters;
        if (!table.TryResolveNext(_playerId, out int slot)) return;
        CharacterCold? player = table.Cold(slot);
        if (player is null || !player.IsImprisoned) return;

        if (Math.Abs(player.SentenceLength - want) > 0.01f)
        {
            player.SentenceStart = world.GameHours;
            player.SentenceLength = want;
            _log($"[arrest] срок удержан: {want} ч (игра пересчитала на {player.SentenceLength:0.##})");
        }
    }

    /// <summary>Обрабатывает команды, доставленные в <see cref="DialogueGameSystem.Inputs"/>.</summary>
    public void OnGameThread(World world, SimCommand command)
    {
        switch (command)
        {
            case DialogueStartCommand start:
                HandleStart(world, start);
                break;

            case DialoguePlayerMessageCommand message:
                HandlePlayerMessage(message);
                break;

            case DialogueEndCommand:
                HandleEndCommand();
                break;

            case DialogueApplyActionCommand apply:
                HandleApplyAction(world, apply);
                break;
        }
    }

    private void HandleStart(World world, DialogueStartCommand start)
    {
        if (!_state.IsOpen)
        {
            _log("[game] команда старта, но окно уже закрыто — пропуск");
            return;
        }

        NpcContext? context = MeitouContextBuilder.Build(world, start.Npc, start.Player, _population, out string? error);
        if (context is null)
        {
            _log($"[game] контекст NPC не собран: {error}");
            _state.SetBusy(false);
            _state.SetError(error ?? "Не удалось прочитать данные NPC");
            return;
        }

        _npcContext = context;
        _npcId = start.Npc;
        _playerId = start.Player;
        _sentenceOverride = null;

        _state.SetNpc(context.Name, BuildMeta(context));
        _state.SetBusy(true);

        _log($"[game] старт сессии: npc={context.NpcId} ({context.Name}), faction={context.Faction}, items={context.AvailableItems.Count}");

        _ = Task.Run(async () =>
        {
            try
            {
                await _controller.StartSessionAsync(context).ConfigureAwait(false);
                _state.Append(DialogueLineKind.System, "Диалог начат. Напишите реплику и нажмите Enter или «Отправить».");
                _state.SetReady();
            }
            catch (Exception ex)
            {
                _log($"[session] start failed: {ex.Message}");
                _state.SetBusy(false);
                _state.SetError("Не удалось начать диалог: " + ex.Message);
            }
        });
    }

    private void HandlePlayerMessage(DialoguePlayerMessageCommand message)
    {
        if (_npcContext is null || !_state.IsOpen)
        {
            _log("[game] реплика без активной сессии — пропуск");
            return;
        }

        string text = message.Text;
        _ = Task.Run(async () =>
        {
            try
            {
                DialogueTurnResult result = await _controller.SendPlayerMessageAsync(text).ConfigureAwait(false);

                if (!string.IsNullOrWhiteSpace(result.Speech))
                    _state.Append(DialogueLineKind.Npc, result.Speech);
                else
                    _state.Append(DialogueLineKind.System, "(собеседник промолчал)");

                if (result.Action != ActionKind.None || !string.IsNullOrWhiteSpace(result.ActionMessage))
                    _state.Append(DialogueLineKind.System, "⚙ " + (result.ActionMessage ?? result.Action.ToString()));

                _state.SetBusy(false);
            }
            catch (Exception ex)
            {
                _log($"[session] turn failed: {ex.Message}");
                _state.Append(DialogueLineKind.Error, "Ошибка: " + ex.Message);
                _state.SetBusy(false);
            }
        });
    }

    private void HandleEndCommand()
    {
        _npcContext = null;
        _ = Task.Run(async () =>
        {
            try
            {
                await _controller.EndSessionAsync().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _log($"[session] end failed: {ex.Message}");
            }
        });
    }

    private void HandleApplyAction(World world, DialogueApplyActionCommand command)
    {
        ActionExecutionResult result;
        try
        {
            result = MeitouActionExecutor.Apply(world, _population, _npcId, _playerId, command.Action);
        }
        catch (Exception ex)
        {
            _log($"[action] apply failed: {ex}");
            result = new ActionExecutionResult(false, "ошибка применения действия: " + ex.Message);
        }

        // Если действие явно задало срок — запоминаем его, чтобы удержать после водворения в клетку.
        if (command.Action.SentenceHours is { } hours)
        {
            _sentenceOverride = hours > 0 ? hours : null;
        }

        _log($"[action] applied {command.Action.Kind}: ok={result.Executed} {result.Message}");
        _executor.Complete(result);
    }

    // ================================================================== helpers

    private void CloseUi()
    {
        try { _pauseHold?.Release(); } catch (Exception ex) { _log($"[ui] release pause: {ex.Message}"); }
        _pauseHold = null;
        _npcContext = null;
        _state.Close();
    }

    /// <summary>Персонаж игрока: лидер активного отряда, иначе первый живой персонаж игрока из снимка.</summary>
    private static CharacterId PickPlayerCharacter(WorldSnapshot snapshot)
    {
        if (snapshot.PlayerSquads is { Count: > 0 } squads)
        {
            SquadView? active = null;
            foreach (SquadView squad in squads)
            {
                if (squad.Id == snapshot.ActiveSquad) { active = squad; break; }
            }
            active ??= squads[0];

            if (active is not null)
            {
                if (!active.Leader.IsNone && ContainsCharacter(snapshot, active.Leader)) return active.Leader;
                foreach (CharacterId member in active.Members)
                {
                    if (ContainsCharacter(snapshot, member)) return member;
                }
            }
        }

        foreach (CharacterSnapshot c in snapshot.Characters)
        {
            if (c is not null && c.IsPlayer) return c.Id;
        }
        return CharacterId.None;
    }

    private static bool ContainsCharacter(WorldSnapshot snapshot, CharacterId id)
    {
        foreach (CharacterSnapshot c in snapshot.Characters)
        {
            if (c is not null && c.Id == id) return true;
        }
        return false;
    }

    private static string BuildMeta(NpcContext context)
    {
        var parts = new List<string>(2);
        if (!string.IsNullOrWhiteSpace(context.Faction)) parts.Add(context.Faction);
        if (!string.IsNullOrWhiteSpace(context.Role)) parts.Add(context.Role);
        return string.Join(" · ", parts);
    }
}
