# Telegram

Вход в Lampac через Telegram и уведомления о сериях: QR-вход по UID устройства, экран входа `plugins/override/deny.js`, один бот и подписки клиента Lampa.

Настройка, поля конфигурации, миграция с `TelegramAuth`, `TelegramAuthBot`, `QRAuth` и `SeriesNotify`, ограничения: [docs.lampac.dev/modules/telegram](https://docs.lampac.dev/modules/telegram). HTTP API: [docs.lampac.dev/api/telegram](https://docs.lampac.dev/api/telegram).

## Включение

`Telegram` стоит в `BaseModule.SkipModules` в `config/base.conf`; стартовый шаблон `config/example.init.conf` тоже содержит это имя. Поэтому по умолчанию модуль не компилируется. Уберите имя из своего `SkipModules` (список в `init.conf` заменяет базовый) и задайте секцию `Telegram` с `"enable": true`. `manifest.json` уже содержит `"enable": true`. Пример полей: [`init.merge.example.json`](init.merge.example.json).

Переход со старых модулей и удаление копий из `mods/` описаны в разделе «Миграция» на [docs.lampac.dev/modules/telegram](https://docs.lampac.dev/modules/telegram).
