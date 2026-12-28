# Changelog

Все заметные изменения проекта. Формат — [Keep a Changelog](https://keepachangelog.com/ru/1.1.0/),
версии — [SemVer](https://semver.org/lang/ru/).

## [0.6.0] — 2026-12-28

Первый публичный релиз мода **Kenshi Roleplay AI (Meitou)**.

### Добавлено

- Окно AI-диалога с именными NPC по клавише **V** («м» в русской раскладке): пауза мира,
  ввод реплик, «Закончить разговор» с фоновой суммаризацией.
- Ленивая подгрузка лора (Read-on-Demand) через `Lore/index.json` — 77 статей: фракции,
  города и регионы, NPC, уставы фракций.
- Долгосрочная память, привязанная к сейву: заметки по NPC (`npcs/<id>.json`), глобальные
  события (`world_events.json`), зеркало в `Memory/<SaveName>/`.
- Игровые действия: `give_item`, `modify_relations`, `attack`, `arrest`, `recruit`
  (с ценой и условиями найма), `fine_amount`, `bounty_delta`, `sentence_hours`,
  `new_world_event`.
- Ролевая составляющая: карьера и звания (Ранги 0–6) в одной из трёх крупнейших фракций —
  Святая Нация, Шеки, Союзные Города; уставы фракций в `Lore/regulations/`.
- Учёт контекста игрока и NPC: раса, пол, фракция, деньги, броня, оружие, розыск, протезы,
  боевой статус.
- Поддержка локального OpenAI-совместимого эндпойнта (`llama-server.exe`), отключение
  «размышлений» (`reasoning_effort: none`), Structured JSON Output.
- Настройка через `config.json` (таймауты, лимиты токенов, лора, памяти и действий).

### Известные особенности

- Требуется движок **Meitou 0.55.x** (API 11, собрано против 0.55.1).
- Проверенный сетап: **RTX 3050 6 ГБ + 32 ГБ ОЗУ**, модель
  `Gemma4-26B-A4B-QAT-Q4_k_m.GGUF`, оболочка [Rust-LLM-Launcher](https://github.com/Dustowec/Rust-LLM-Launcher),
  пресет «Тяжелый люкс (MoE)».

[0.6.0]: https://github.com/Dustowec/Kenshi-Roleplay-AI-Meitou/releases/tag/v0.6.0
