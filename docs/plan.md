# Архитектурный план FluentFlyout

## 1. Общая архитектура проекта

| Компонент | Ответственность и связи | Спецификация |
|---|---|---|
| Основное WPF-приложение | Объединяет `Плеер`, настройки, микшер, окна и фоновые сервисы. Принимает события Windows и управляет остальными компонентами. | [Аудит](spec/appendices/current-code-audit.md), [общие ограничения](spec.md) |
| Панель задач | `TaskbarWindow` связывает `Виджет`, дополнительные кнопки и `Визуализатор`. F1/F2 используют общий Fluent/Acrylic-стиль и системную тему. | [F1](spec/functions/01-widget-buttons.md), [F2](spec/functions/02-utility-buttons-theme.md) |
| Медиа и выбор плеера | Windows GSMTC и media manager предоставляют медиасессии. Общее состояние выбора синхронизирует `Плеер` и `Виджет`, включая pin и режимы прокрутки. | [F3](spec/functions/03-player-selection-pin.md) |
| Аудиосессии и устройства | Модели аудиосессий, микшер и аудиосервисы связывают приложения с WASAPI/NAudio и системными default endpoint. | [F4](spec/functions/04-taskbar-app-mute.md), [F5](spec/functions/05-audio-devices.md) |
| `Визуализатор` | WASAPI loopback поставляет системный микс визуальному контролю. Смена default endpoint влияет на захват; режим определяет точку снятия сигнала до или после master volume/mute. | [F7](spec/functions/07-visualizer.md) |
| Настройки, локализация и диагностика | Общие XML-настройки, RU/EN-ресурсы и локальные журналы используются всеми направлениями. Телеметрия не добавляется. | [Общие ограничения](spec.md), [TA-12–TA-13](spec/appendices/testing.md) |
| Native integration | Минимальная native x64 DLL без CLR/.NET загружается только в Explorer. Версионированный интерфейс событий связывает её с основным приложением, которое сохраняет аудиологику, настройки и UI. | [TD-1–TD-8](spec/appendices/technical-decisions.md) |
| Контроллер жизненного цикла DLL | Отвечает за совместимость, safe mode, watchdog, fail-open, очистку, обновление и откат согласованной пары приложения и DLL. | [TD-9–TD-16](spec/appendices/technical-decisions.md) |
| SourceGenerators | Остаётся compile-time компонентом индексации настроек; новые страницы и элементы настроек не должны нарушать эту связь. | [Аудит](spec/appendices/current-code-audit.md) |
| Legacy-варианты | MSIX, Windows 10 и ARM64 не входят в активную архитектуру новых функций и не получают обновления. | [Out of scope](spec.md) |

## 2. Зависимости между направлениями

Независимая приёмка не означает полностью независимый код. Общие настройки, локализация, тестовая среда и native lifecycle остаются сквозными зависимостями.

| Направление | Что должно быть готово | Пересечения и возможные конфликты | Спецификация |
|---|---|---|---|
| F1 — кнопки `Виджета` | Общие визуальные состояния и внешняя визуальная проверка. | Пересекается с F2 через стиль и тему; не зависит от native DLL. | [WB-1–WB-9](spec/functions/01-widget-buttons.md), [TA-4](spec/appendices/testing.md) |
| F2 — дополнительные кнопки | Те же визуальные правила, что и F1. | Должно использовать общий стиль без объединения приёмки с F1. | [UB-1–UB-6](spec/functions/02-utility-buttons-theme.md), [TA-4](spec/appendices/testing.md) |
| F3 — выбор и pin | Существующий media manager и единое состояние выбора. | Pin пересекается с auto-switch; wheel — с громкостью; средний клик по собственным окнам не должен смешиваться с F4. Native DLL не требуется. | [PS-7–PS-18](spec/functions/03-player-selection-pin.md) |
| F4 — mute приложения | Безопасная native-основа, группировка аудиосессий и парный жест. | Пересекается с F3 через средний клик, но имеет другую цель; с F6 — через ввод панели задач; с F7 — через влияние per-app mute на системный микс. | [AM-1–AM-11](spec/functions/04-taskbar-app-mute.md), [TD-1–TD-16](spec/appendices/technical-decisions.md) |
| F5 — устройства звука | Проверяемый compatibility-слой и чтение фактического default endpoint. | Не зависит от native DLL. До итоговой проверки F7 должна быть подтверждена смена устройства и перезапуск захвата. | [AD-1–AD-10](spec/functions/05-audio-devices.md), [TA-7](spec/appendices/testing.md) |
| F6 — оригинальный динамик | Native-основа, точная классификация цели и fail-open. | Пересекается с F4 через ввод панели задач и с F7 через master volume. Нельзя заменять точную цель всей системной областью. | [NV-1–NV-8](spec/functions/06-native-volume-scroll.md), [TD-1–TD-16](spec/appendices/technical-decisions.md) |
| F7 — `Визуализатор` | Два проверяемых режима захвата. | Не зависит от native DLL и не следует pin F3. На результат влияют F4, F5 и F6, но это не меняет выбранный источник — весь системный микс. | [VI-1–VI-8](spec/functions/07-visualizer.md), [TA-9](spec/appendices/testing.md) |

## 3. Порядок работ

| Этап | Содержание этапа | Зависимости и условие перехода | Спецификация |
|---:|---|---|---|
| 0 | Восстановить воспроизводимую базу: .NET 10 SDK, NuGet, native toolchain и исходные результаты проверок. Проверить возможность автоматизации Windows 11 VM в VMware. | Неподтверждённые проверки не считаются пройденными. | [Аудит проверок](spec/appendices/current-code-audit.md), [TA-1](spec/appendices/testing.md) |
| 1 | Подготовить общие основы: совместимость настроек, RU/EN-ресурсы, локальную диагностику и внешнюю тестовую seam. | Native-функции остаются выключенными. | [Общие ограничения](spec.md), [TA-2–TA-3](spec/appendices/testing.md) |
| 2 | Выполнить F1 и F2 с общей визуальной матрицей. | Направления принимаются отдельно, несмотря на общий стиль. | [F1](spec/functions/01-widget-buttons.md), [F2](spec/functions/02-utility-buttons-theme.md), [TA-4](spec/appendices/testing.md) |
| 3 | Выполнить F3: единый выбор, pin и режимы прокрутки. | После общих основ; native DLL не требуется. | [F3](spec/functions/03-player-selection-pin.md), [TA-5](spec/appendices/testing.md) |
| 4 | Выполнить F5 с независимой проверкой фактического default endpoint. | Не зависит от native-этапов. | [F5](spec/functions/05-audio-devices.md), [TA-7](spec/appendices/testing.md) |
| 5 | Выполнить F7 и проверить оба режима и цифровую тишину. | Итоговая проверка проводится после стабилизации смены устройства F5. | [F7](spec/functions/07-visualizer.md), [TA-9](spec/appendices/testing.md) |
| 6 | Выполнить F4 вместе с минимально необходимой native-основой, отключением и fail-open. | Сначала подтверждается основной пользовательский сценарий mute; технические слои не выделяются в отдельные тикеты. | [F4](spec/functions/04-taskbar-app-mute.md), [TD-1–TD-8](spec/appendices/technical-decisions.md), [TA-6](spec/appendices/testing.md) |
| 7 | Добавить safe mode, watchdog, очистку и настройки восстановления после сбоев. | Зависит от работающей native-интеграции F4; аварийные сценарии выполняются только в согласованной изолированной среде. | [TD-9–TD-13, TD-16](spec/appendices/technical-decisions.md), [TA-10–TA-11](spec/appendices/testing.md) |
| 8 | Добавить согласованные обновление и откат приложения и DLL. | Зависит от безопасного жизненного цикла и очистки перед выгрузкой. | [TD-14–TD-15](spec/appendices/technical-decisions.md), [TA-10, TA-12](spec/appendices/testing.md) |
| 9 | Выполнить F6 как встроенную выключаемую функцию. | Зависит от готовой native-основы, восстановления и отката. При неуспешной точной классификации функция остаётся выключенной; остальные направления не блокируются. | [F6](spec/functions/06-native-volume-scroll.md), [TA-8](spec/appendices/testing.md) |
| 10 | Выполнить сквозную проверку пересечений, производительности, настроек, приватности, обновления и отката. | Проверяются совместные сценарии F3–F7 и сохранение независимой приёмки. | [TA-5–TA-13](spec/appendices/testing.md) |

## 4. Общие риски проекта

Прямых неразрешённых противоречий между семью спецификациями не выявлено. Ниже — пересечения и ограничения, которые нельзя разрешать самовольно вопреки ссылкам на требования.

| Риск | Затронутые направления | Граница или ожидаемое поведение | Спецификация |
|---|---|---|---|
| Общая DLL создаёт общую точку отказа | F4, F6 | Отказ native-основы не должен блокировать F1, F2, F3, F5 и F7. | [spec.md](spec.md), [TD-3](spec/appendices/technical-decisions.md) |
| DLL может повредить Explorer | F4, F6 | Полное восстановление после сбоя самой DLL не гарантируется; safe mode и откат обязательны. | [TD-12–TD-16](spec/appendices/technical-decisions.md) |
| Точное распознавание динамика не доказано | F6 | DLL не является доказательством; нельзя расширять перехват на всю системную область. | [NV-2, NV-5–NV-8](spec/functions/06-native-volume-scroll.md) |
| Существующий hook может подавлять ввод до распознавания | F4, F6 | Неподтверждённая цель должна передаваться Windows. | [Аудит](spec/appendices/current-code-audit.md), [AM-9](spec/functions/04-taskbar-app-mute.md), [NV-4](spec/functions/06-native-volume-scroll.md) |
| Pin конфликтует с auto-switch и wheel | F3 | Приоритет и блокировки определяются только согласованными правилами. | [PS-12–PS-18](spec/functions/03-player-selection-pin.md) |
| Middle click конфликтует со штатным действием Windows | F4 | Перехват допускается по выбранной настройке и подтверждённой аудиосессии; остальные случаи передаются Windows. | [AM-1, AM-8–AM-11](spec/functions/04-taskbar-app-mute.md) |
| Неверная группировка может затронуть лишние процессы | F4 | Группируются только сессии одного приложения на общей кнопке панели задач. | [AM-4](spec/functions/04-taskbar-app-mute.md) |
| `IPolicyConfig` недокументирован | F5 | Compatibility-слой изолирован, фактический результат проверяется; риск обновления Windows сохраняется. | [AD-6–AD-10](spec/functions/05-audio-devices.md) |
| Смена устройства и громкости влияет на захват | F4–F7 | F5 влияет на endpoint, F4 — на per-app микс, F6 — на master volume; режимы F7 не должны быть подменены. | [F7](spec/functions/07-visualizer.md), [TA-7–TA-9](spec/appendices/testing.md) |
| Новые настройки могут нарушить старые значения XML | Все направления | Существующие значения сохраняются, предыдущая версия должна читать обновлённый XML. | [spec.md](spec.md), [TA-12](spec/appendices/testing.md) |
| Загруженная DLL может помешать обновлению или оставить смешанные версии | F4, F6 | Сначала очистка и выгрузка, затем обновление или откат согласованной пары. | [TD-9, TD-14](spec/appendices/technical-decisions.md) |
| Автоматизация VMware не доказана | F4, F6 и общая стабильность | Проверки не считаются выполненными; опасное ручное тестирование не перекладывается пользователю. | [TA-1, TA-10](spec/appendices/testing.md) |
| Существующих тестов нет | Все направления | Внешняя VM-seam и независимая приёмка обязательны; существующий CI не является доказательством. | [TA-2–TA-3](spec/appendices/testing.md) |
| Политика конфиденциальности противоречит запрету телеметрии | Весь проект | Нужен общий сетевой аудит и синхронизация политики с фактическим поведением. | [Аудит](spec/appendices/current-code-audit.md), [TA-13](spec/appendices/testing.md) |
| Изменения XAML могут нарушить поиск настроек | F1–F7 с новыми элементами настроек | Связь с SourceGenerators учитывается в сквозной проверке, без переработки не связанных окон. | [Аудит](spec/appendices/current-code-audit.md), [Out of scope](spec.md) |

## 5. Разделы спецификации

- [Краткая спецификация, ограничения, defaults и out of scope](spec.md).
- [F1 — кнопки `Виджета`](spec/functions/01-widget-buttons.md).
- [F2 — темы дополнительных кнопок](spec/functions/02-utility-buttons-theme.md).
- [F3 — выбор и pin плеера](spec/functions/03-player-selection-pin.md).
- [F4 — mute приложения](spec/functions/04-taskbar-app-mute.md).
- [F5 — устройства звука](spec/functions/05-audio-devices.md).
- [F6 — оригинальный значок громкости](spec/functions/06-native-volume-scroll.md).
- [F7 — режимы `Визуализатора`](spec/functions/07-visualizer.md).
- [Аудит текущего кода](spec/appendices/current-code-audit.md).
- [Технические решения](spec/appendices/technical-decisions.md).
- [Тестирование](spec/appendices/testing.md).
- [Источники](spec/appendices/sources.md).
- [F4-A — стабилизация и доработка нативного middle-click mute](spec/functions/04a-taskbar-app-mute-hardening.md).
- [F4-B — доработка Safe mode, восстановления и очистки native-интеграции](spec/functions/04b-native-crash-recovery-hardening.md).
