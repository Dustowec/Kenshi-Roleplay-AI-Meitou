# AiDialogueMod

AI-диалоги для именных NPC Kenshi в движке **Meitou** (локальный OpenAI-совместимый эндпойнт
`llama-server.exe`, `/v1/chat/completions`, Structured JSON Output).

## Как пользоваться

1. Включить мод в лаунчере Meitou (папка мода — `Kenshi/mods/AiDialogueMod`, в `mods.cfg` — `AiDialogueMod.mod`).
2. Кликнуть по NPC в мире (он выделен), нажать **V** (та же клавиша — **«м»** в русской раскладке).
   Игра ставится на паузу, открывается окно диалога.
3. Писать реплики в поле ввода (Enter или «Отправить»). «Закончить разговор» — закрыть окно,
   снять паузу и сохранить краткую заметку в память NPC (в фоне).
4. Пока окно открыто и поле ввода держит клавиатуру, V не перехватывается.

## Архитектура (игровой слой)

| Файл | Назначение |
|---|---|
| `ModEntry.cs` | `IMod`: конфиг, сервисы, `AddSystem`, `AddUi`, `AddFrame`, `AddSaveWritten`, debug-команда F10 |
| `Meitou/DialogueCommands.cs` | Команды-`SimCommand`, реализующие `IPausedCommand` |
| `Meitou/DialogueGameSystem.cs` | `ITickSystem` + `IPausedCommandHandler`: `Inputs` в тике и в паузном шаге интерфейса; `SyncSaveFolder`, удержание срока |
| `Meitou/DialogueHost.cs` | Координатор: хоткей, кнопки, команды, фоновые задачи LLM, холд паузы (`HoldPause`) |
| `Meitou/MeitouContextBuilder.cs` | Сборка `NpcContext` из живого мира (имя, RecordId, фракция, роль, отношения, розыск, протезы, предметы) |
| `Meitou/MeitouActionExecutor.cs` | `IInGameActionExecutor`: ставит `DialogueApplyActionCommand`; `Apply(...)` исполняет действие на игровом потоке |
| `Meitou/DialogueWindowExtension.cs` | `IUiExtension`: overlay-окно (история, статус, ввод, кнопки) + перехват V через `AddKeyInput` |
| `Meitou/DialogueUiState.cs` | Потокобезопасное состояние окна |

### Как исполняются действия

Пока диалог открыт, игра стоит на паузе, поэтому тиков нет. Команды мода реализуют
`IPausedCommand`, а система — `IPausedCommandHandler`; тогда `World.ApplyPausedInterfaceCommands`
вызывает наш `Inputs` в паузном шаге. Фоновая задача LLM кладёт `DialogueApplyActionCommand`
в очередь команд мира (`ModContext.Enqueue`), игра вызывает `Inputs` → `MeitouActionExecutor.Apply`
→ результат возвращается в `TaskCompletionSource`.

| Действие | Что делает |
|---|---|
| `give_item` | Берёт предмет(ы) из инвентаря NPC (`Inventory.All`/`RemoveOne`) и кладёт игроку (`Items.Create`/`Inventory.Add`), с откатом при нехватке места; только из белого списка NPC, count 1..2 |
| `modify_relations` | `PlayerRelations.Add(...)` (уведомления о порогах, журнал), delta -5..5 |
| `attack` | `world.Defer(new AttackOrder([npc], player))` — NPC нападает после снятия паузы |
| `arrest` | `CrimeSystem.AssignBounty` / `ClearBounty` (розыск), `ArrestSystem.ArrestFromDialogue` (стражник в своём городе отдаёт приказ схватить; вне города — нападает) |
| `recruit` | NPC соглашается и вступает в отряд игрока: `DialogueSystem.RecruitRefusal` (проверка) + `PopulationSystem.JoinPlayerSquad` (штатный путь игры); раб перед вступлением освобождается (`FixtureRegistry.ClearSlave`), животные и заключённые не принимаются. Цена найма: `action_params.recruit_price` — проверка кошелька (`world.Player.Money`), списание только после успешного вступления; при нехватке денег наём не происходит, деньги не списываются. Неденежные условия (`recruit_conditions`) и цена, названные NPC заранее, запоминаются на сессию и напоминаются модели отдельным system-сообщением; успешный `recruit` сбрасывает условия |
| `fine_amount` | Списание котов с `world.Player.Money` (доступный остаток) |
| `bounty_delta` | ± изменение награды за голову у фракции NPC (снижение через Clear + Assign остатка) |
| `sentence_hours` | Срок заключения (`CharacterCold.SentenceStart/SentenceLength`); 0 — снять срок и освободить; после водворения в клетку игра пересчитывает срок из награды — `ApplySentenceOverride` удерживает заданный срок |

### Что модель знает о персонажах

В system-промпт попадают: имя, раса, пол, фракция, должность, отношение фракции к игроку, награда за голову, протезы и боевой статус NPC; имя, раса, пол, фракция, деньги (на начало разговора), надетые вещи (броня/одежда/рюкзак) и оружие персонажа игрока; доступные для выдачи предметы NPC, последние заметки памяти и мировые события. Поля `action`/`action_params` в JSON идут раньше `speech`, чтобы при обрыве по `max_tokens` действие не терялось.

## Сборка и установка

Нужен **.NET 11 SDK** (проект собран против `net11.0`, DLL Meitou 0.55.1).

```powershell
dotnet build -c Release
# по умолчанию MeitouDir = C:\Users\Alex\AppData\Local\Meitou\versions\0.55.1
```

Установка — содержимое `bin/Release` (DLL), плюс `meitou.json`, `AiDialogueMod.mod`, `config.json`, `Lore/`
в `D:\SteamLibrary\steamapps\common\Kenshi\mods\AiDialogueMod\`, строка `AiDialogueMod.mod` в `Kenshi\data\mods.cfg`.

## Память на диске

- основная: `<папка сейва>/ai_memory/` — `C:\Users\Alex\AppData\Local\Meitou\save\<SaveName>\ai_memory\`
  (`world_events.json`, `npcs/<npc_id>.json`);
- зеркало: `<папка мода>/Memory/<SaveName>/`.

Имя сейва берётся из последнего сегмента `world.Start.SaveFolder`; для новой игры — `unsaved`,
при первом сохранении зеркало переносится в `Memory/<SaveName>/`.

## Конфигурация (`config.json`)

Ключевые поля: `baseUrl`, `model`, `temperature`, `maxTokens`, `requestTimeoutSeconds`,
`disableThinking` (`chat_template_kwargs.enable_thinking=false`), `reasoningEffort` (`"none"`),
`loreMaxCharsPerFile` (1500), `loreMaxFilesPerTurn` (3), `recentNotesCount` (5), `recentWorldEventsCount` (5),
`maxWorldEvents` (30), `maxNotesPerNpc` (10), `summarizeMinPlayerTurns` (2), `maxGiveItemCount` (2),
`maxRelationDelta` (5), `maxFineAmount`, `maxBountyDelta`, `maxSentenceHours`, `maxRecruitPrice` (предел цены найма),
`maxBuyItemCount` (5, количество предметов в одной сделке `buy_item`), `maxBuyPrice` (предел цены покупки предмета).

### Торговля (buy_item / buy_price / buy_conditions)

NPC может продать игроку предмет из своего белого списка (`AvailableItems`):

- NPC называет цену или условия продажи, но сделка ещё не закрыта — `action:"none"` + `action_params.item_id` (какой предмет), `count`, `buy_price` (целое, цена в котах **за всё количество**; 0 — бесплатно/бартер) и/или `buy_conditions` (строка, например «обменять на 10 мешков риса»); мод запоминает их на сессию и подмешивает в каждый запрос system-напоминание «УСЛОВИЯ ПОКУПКИ ПРЕДМЕТА».
- Игрок согласился и NPC передаёт предмет — `action:"buy_item"` + `item_id`, `count`, `buy_price` (повтор согласованной цены; если поле не заполнено, берётся запомненная ранее цена того же предмета; если не заполнен `item_id` — запомненный предмет).
- Исполнение (`MeitouActionExecutor.BuyItem`): проверка наличия нужного количества в инвентаре NPC (`CountItem`) и достаточности денег (`world.Player.Money`), перенос предметов с откатом при нехватке места; списание цены — только после успешной передачи. При любой неудаче деньги не списываются, предметы остаются у NPC, а модели добавляется system-сообщение с результатом; условия сохраняются. Успешный `buy_item` сбрасывает условия.

### Условия найма (recruit_price / recruit_conditions)

Модель сама оценивает семантику разговора и выставляет условия вступления NPC в отряд:

- NPC называет цену или условия, но ещё не согласился — `action:"none"` + `action_params.recruit_price` (целое, 0 — бесплатно) и/или `recruit_conditions` (строка, например «обеспечить едой и защитой»); мод запоминает их на сессию и подмешивает в каждый запрос system-напоминание «УСЛОВИЯ НАЙМА».
- Игрок согласился/выполнил условия и NPC принимает предложение — `action:"recruit"` + `recruit_price` (повтор согласованной цены; если поле не заполнено, берётся запомненная ранее цена).
- Деньги проверяет и списывает игра (при нехватке — отказ без списания); неденежные условия проверяет модель по смыслу реплик.
- После неудачной попытки (например, не хватило денег) условия сохраняются, а модели добавляется system-сообщение с результатом действия; после успешного вступления условия сбрасываются.
