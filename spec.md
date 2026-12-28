Ты — Senior C# разработчик. Напиши чистый, модульный и компилируемый каркас мода на C# (.NET) для открытого движка Kenshi — MeitouClient (референсы API: Meitou.Modding, Meitou.Simulation, 0Harmony).

### Задача мода
Реализовать систему AI-диалогов для именных NPC, лидеров фракций и глав городов через локальный OpenAI-совместимый эндпойнт (`llama-server.exe`, `http://127.0.0.1:<port>/v1/chat/completions`) с поддержкой:
1. Ленивой подгрузки лора и характеров (Read-on-Demand) через оглавление `index.json`.
2. Долгосрочной памяти, привязанной к конкретному сейву игрока (как в папке сейва, так и с зеркалированием/индексом по имени сохранения).
3. Игровых действий (выдача предметов из инвентаря/казны, изменение отношений фракций, атака, арест).
4. Самостоятельной записи моделью новых глобальных событий в `world_events.json` и автоматической суммаризации диалога при его закрытии.

### Структура файлов и директорий (реализуй работу с ней в коде)
1. Статичный лор (в папке мода `Mods/AiDialogueMod/Lore/`):
   - `index.json`: список топиков `{ "id": "factions/holy_nation", "tags": "ключевые слова" }`.
   - Подпапки `factions/*.md`, `locations/*.md`, `npcs/*.md` (ограничение при чтении — не более 1500 символов на файл).
2. Динамическая память прохождения:
   - Привязана к активному сейву (определяется по имени/пути текущего сохранения в `Meitou.Simulation`, хранится в `Saves/<SaveName>/ai_memory/` + резервный кэш в `Mods/AiDialogueMod/Memory/<SaveName>/`).
   - `world_events.json`: массив глобальных событий `{ "day": int, "source_npc": string, "event_text": string }`.
   - `npcs/<npc_string_id>.json`: личная память NPC `{ "npc_id": string, "notes": [ { "day": int, "summary": string } ] }`.

### Строгий протокол общения с LLM (Structured JSON Output)
Используй `System.Net.Http.HttpClient` и `System.Text.Json`. В каждом запросе передавай `"response_format": { "type": "json_object" }`. Учитывай, что локальная модель может вернуть теги `<think>...</think>` до JSON — напиши надежный парсер, который вырезает `<think>`-блоки и извлекает валидный JSON.

Схема ответа модели:
```json
{
  "need_lore": ["string"],
  "speech": "string | null",
  "action": "none | give_item | modify_relations | attack | arrest",
  "action_params": {
    "item_id": "string | null",
    "count": 1,
    "relation_delta": 0
  },
  "new_world_event": "string | null"
}


Логика работы (конечный автомат диалога)

1. Старт диалога (StartSession):
	• Собирается контекст NPC (имя, StringId, фракция, должность, реальный список доступных для выдачи item_id из инвентаря/пула, текущая репутация игрока, наличие баунти, наличие протезов).
	• Подгружаются последние 5 заметок из npcs/<npc_string_id>.json и последние 5 событий из world_events.json.
	• В system-промпт (в самом начале, чтобы работал KV-кэш llama-server) кладется инструкция по JSON-схеме и содержимое Lore/index.json.
2. Обработка реплики игрока (SendPlayerMessageAsync):
	• Шаг 1: Отправляется запрос к LLM с отключенным/минимальным reasoning (reasoning_effort: "none" или эквивалент для llama.cpp).
	• Если need_lore не пуст (и еще не было догрузки на этом ходу): код читает запрошенные .md файлы (макс. 3 файла за ход), добавляет их как system-сообщение в текущую сессию и делает второй запрос к LLM для получения финального speech и action.
3. Валидация и исполнение (ActionExecutor):
	• give_item: строго проверяет, что item_id есть в белом списке доступных предметов этого NPC; ограничивает count через Math.Clamp(count, 1, 2).
	• modify_relations: ограничивает relation_delta через Math.Clamp(delta, -5, 5).
	• attack / arrest: вызывает соответствующие триггеры агрессии или конвоирования в тюрьму через Meitou.Simulation.
	• Если new_world_event не null и не пустой — дописывает событие в world_events.json (хранить не более 30 последних событий, старые ротировать).
4. Закрытие диалога (EndSessionAsync):
	• В фоновом потоке (Task.Run, без блокировки игры), если в диалоге было >= 2 реплик игрока, отправляет историю разговора на тот же эндпойнт с промптом сжатия в 1 краткое предложение и сохраняет результат в npcs/<npc_string_id>.json (макс. 10 заметок на NPC; при превышении старые сжимаются в одну).

Что нужно сгенерировать сейчас

Разбей код на отдельные, готовые к компиляции C#-файлы с полными using и XML-комментариями:
1. ModConfig.cs — загрузка настроек из config.json (URL http://127.0.0, имя модели, таймауты, лимиты токенов).
2. Models/LlmDtos.cs — DTO-классы для запросов OpenAI Chat Completions, ответа модели и структур памяти.
3. Services/LoreIndexService.cs — работа с Lore/index.json и безопасное чтение .md файлов с защитой от Path Traversal.
4. Services/MemoryStorageService.cs — чтение/запись world_events.json и npcs/<id>.json с привязкой к текущему сейву (и в папке сейва, и в кэше мода) и потокобезопасностью (SemaphoreSlim).
5. Services/LlmClientService.cs — HttpClient, очистка от <think>, десериализация JSON и фоновая суммаризация.
6. Core/DialogueSessionController.cs — управление двухшаговым циклом (need_lore -> ответ) и вызов валидатора действий IInGameActionExecutor (сделай интерфейс с заглушками и TODO-метками для привязки к конкретным классам Meitou.Simulation).
Пиши полный код без сокращений и заглушек вида // остальной код здесь.