# 02: Устранение синхронных блокировок WASAPI/UIA на пути ввода и покрытие тестами

**What to build:** Удалить синхронный вызов `RefreshSessions()` и тяжёлый синхронный обход дерева UI Automation (`TreeScope.Descendants`) из синхронного пути запроса перехвата ввода (`OnQueryMiddleDown` / `ResolveSession` / `ResolveTaskbarElement`), выделить минимальную тестируемую границу (`seam`) в `TaskbarAppVolumeService` и добавить автоматизированный x64 тестовый проект, проверяющий внешнее поведение без запуска `FluentFlyout.exe` и инъекции в `explorer.exe`.

**Blocked by:** 01-isolate-middle-click-and-remove-blocking-hook-work

**Status:** ready-for-agent

## Acceptance Criteria

- [ ] В синхронном пути `OnQueryMiddleDown` -> `ResolveSession` больше не вызывается `VolumeMixerViewModel.RefreshSessions()`; сопоставление выполняется по текущему снимку сессий, а при необходимости обновления запускается неблокирующее фоновое обновление после немедленного ответа `pass-through`.
- [ ] В синхронном `OnQueryMiddleDown` исключён блокирующий fallback-перебор `AutomationElement.FromHandle(taskbarHwnd).FindAll(TreeScope.Descendants, ...)` внутри критического пути хука/IPC; при неподтверждённой цели сразу возвращается fail-open (`false`).
- [ ] Доступ к коллекции `VolumeMixerViewModel.Sessions` и кэшу элементов панели задач безопасен при фоновом обновлении и не создаёт зависаний UI-потока / `WH_KEYBOARD_LL` / `WH_MOUSE_LL`.
- [ ] В `TaskbarAppVolumeService` выделена минимальная граница тестирования (проверка окна под курсором, резолвинг элемента панели задач, доступ к сессиям), и создан x64 тестовый проект в решении (`FluentFlyout.Tests`), проверяющий:
  - немедленный `pass-through` без UIA и без `RefreshSessions()` на `WM_MBUTTONDOWN` и `WM_MOUSEWHEEL` над сторонним/игровым/собственным окном;
  - корректный mute/unmute и парность `DOWN`/`UP` при клике по кнопке панели задач с активной аудиосессией;
  - немедленный `pass-through` без блокировок при отсутствии совпадающей аудиосессии;
  - корректное завершение жеста при отключении настройки между `DOWN` и `UP`.
- [ ] Решение собирается (`x64 Release`), все тесты нового тестового проекта проходят через `dotnet test`, а при ручной проверке на Windows 11 в игре (например, PUBG) при включённых функциях отсутствуют фризы при нажатии колёсика и записи `Could not match audio session` для окон игр.
