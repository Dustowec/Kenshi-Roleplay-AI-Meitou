// SPDX-License-Identifier: GPL-3.0-or-later
using AiDialogueMod.Core;
using AiDialogueMod.Meitou;
using AiDialogueMod.Services;
using Meitou.Modding;
using Meitou.Simulation;

namespace AiDialogueMod;

/// <summary>
/// Точка входа кодового мода для Meitou (указана в <c>meitou.json</c> как
/// <c>"entry": "AiDialogueMod.ModEntry"</c>).
/// </summary>
public sealed class ModEntry : IMod
{
    /// <inheritdoc/>
    public void Initialize(ModContext context)
    {
        ArgumentNullException.ThrowIfNull(context);

        void Log(string line)
        {
            try { context.Log(line); }
            catch { /* логирование не должно ронять мод */ }
        }

        string folder = context.Folder;
        ModConfig config = ModConfig.Load(Path.Combine(folder, "config.json"), Log);
        string loreRoot = Path.Combine(folder, "Lore");

        var lore = new LoreIndexService(config, loreRoot, Log);
        var memory = new MemoryStorageService(config, folder, Log);
        var llm = new LlmClientService(config, Log);

        // Действия ставятся командой в очередь мира (Tick — текущий); применяются на игровом потоке.
        var executor = new MeitouActionExecutor(
            action => context.Enqueue(new DialogueApplyActionCommand(action) { Tick = context.Tick }),
            Log);

        var controller = new DialogueSessionController(config, llm, lore, memory, executor, Log);
        var host = new DialogueHost(context, config, controller, memory, executor, Log);

        // Система мира: serial-фаза, включая паузный шаг интерфейса (IPausedCommandHandler).
        context.AddSystem("ai-dialogue", ctx => new DialogueGameSystem(host, ctx.Data, Log), SystemAnchor.End);

        // Окно диалога + перехват клавиши V («м» в русской раскладке).
        context.AddUi(new DialogueWindowExtension(host, Log));

        // Кадровый хук: закрыть окно, если мир/сейв сменился и пауза снята игрой.
        context.AddFrame(host.OnFrame);

        // После записи сейва: для новой игры переносим память из «unsaved» в папку сейва.
        context.AddSaveWritten(host.OnSaveWritten);

        // Отладочная строка в меню F10.
        context.AddDebugCommand("AiDialogueMod: status", _ => host.DebugStatus(), hasField: false);

        Log($"initialized: model={config.Model}, endpoint={config.ChatCompletionsUrl}, " +
            $"lore={(Directory.Exists(loreRoot) ? "ok" : "missing")}, key=V/м");
    }
}
