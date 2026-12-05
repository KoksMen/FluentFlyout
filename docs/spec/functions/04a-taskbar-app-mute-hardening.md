# F4-A. Стабилизация и доработка нативного middle-click mute

Дополнение к [F4. Mute приложения средним кликом](04-taskbar-app-mute.md) и [техническим решениям](../appendices/technical-decisions.md) по результатам code review.

## AM-H1. Ожидание завершения активных callback-ов при выгрузке (TD-9)

При выключении функции или закрытии FluentFlyout:
1. Счётчик активных callback-ов `activeCallbacks` хранится в общей памяти (`FfntSharedConfig`).
2. `NativeTaskbarBridge.Stop()` переводит интеграцию в `FailOpen = 1`, снимает hook (`UnhookWindowsHookEx`), ожидает обнуления `activeCallbacks` (с ограниченным таймаутом, например до 200 мс) и только после этого вызывает `FreeLibrary`.

## AM-H2. Гарантированная парность DOWN/UP при отключении посередине жеста (AM-10)

Если `WM_MBUTTONDOWN` (или `WM_POINTERDOWN`) был перехвачен и подавлен, последующий `WM_MBUTTONUP` (или `WM_POINTERUP`) должен быть подавлен и завершён корректно, даже если настройка `TaskbarAppMiddleClickMuteEnabled` была выключена между `DOWN` и `UP`. Проверка флага активного перехвата выполняется до проверки `enabled`.

## AM-H3. Логирование исключений и удаление мёртвого кода

- Все блоки `catch` в `NativeTaskbarBridge` логируют исключение через `Logger.Debug` / `Logger.Warn` (без пустых `catch`).
- Неиспользуемые экспорты (`FFNT_AttachHost`, `FFNT_DetachHost`, неиспользуемый локальный `g_activeCallbacks`) удаляются или заменяются рабочей логикой через shared memory.
