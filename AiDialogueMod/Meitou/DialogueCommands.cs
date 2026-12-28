// SPDX-License-Identifier: GPL-3.0-or-later
using AiDialogueMod.Core;
using Meitou.Simulation;

namespace AiDialogueMod.Meitou;

/// <summary>
/// Команды мода, которые доставляются в <see cref="DialogueGameSystem.Inputs"/> на игровом потоке.
/// Все они реализуют <see cref="IPausedCommand"/>: во время диалога игра стоит на паузе,
/// и обычные команды ждали бы следующего тика, а эти применяются в шаге паузного интерфейса.
/// </summary>

/// <summary>Начать диалог с выбранным NPC (<see cref="Npc"/>) от имени персонажа игрока (<see cref="Player"/>).</summary>
public sealed record DialogueStartCommand(CharacterId Npc, CharacterId Player) : SimCommand, IPausedCommand;

/// <summary>Отправить реплику игрока в активную сессию.</summary>
public sealed record DialoguePlayerMessageCommand(string Text) : SimCommand, IPausedCommand;

/// <summary>Закончить диалог (с фоновой суммаризацией).</summary>
public sealed record DialogueEndCommand : SimCommand, IPausedCommand;

/// <summary>Применить проверенное действие (выдача предмета, отношения, штраф, розыск, срок, бой, арест).</summary>
public sealed record DialogueApplyActionCommand(ValidatedAction Action) : SimCommand, IPausedCommand;
