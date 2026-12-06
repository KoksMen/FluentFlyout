# 01: Изоляция обработки среднего клика и прокрутки от посторонних окон

**What to build:** Убрать перехват среднего клика (`WM_MBUTTONDOWN` / `WM_MBUTTONUP`) и прокрутки системного значка громкости из глобального хука `WH_MOUSE_LL`, переведя их полностью на нативную интеграцию в UI-потоках `explorer.exe` (`Shell_TrayWnd` и `Shell_SecondaryTrayWnd`), и добавить обязательную Win32-проверку принадлежности окна под курсором панели задач до любых вызовов UI Automation и аудиосессий.

**Blocked by:** None (can start immediately)

**Status:** done

## Acceptance Criteria

- [x] В `TaskbarAppVolumeService.HookCallback` (`WH_MOUSE_LL`) удалена обработка `WmMButtonDown`, `WmMButtonUp` и `OnQueryWheel`; глобальный хук обрабатывает только `WM_MOUSEWHEEL` при включённом `TaskbarAppVolumeScrollEnabled`, сразу возвращая `CallNextHookEx` для всех остальных сообщений.
- [x] `NativeTaskbarBridge` поддерживает подключение `WH_GETMESSAGE` к UI-потоку `Shell_TrayWnd` и (при отличии `ThreadId`) к UI-потокам `Shell_SecondaryTrayWnd` процесса `explorer.exe`, с сохранением строгого порядка выгрузки нативной DLL из `docs/coding-standards.md` (`FailOpen` -> `UnhookWindowsHookEx` -> `ActiveCallbacks == 0` -> shared memory -> `FreeLibrary`).
- [x] `OnQueryMiddleDown` (а также `OnQueryWheel` и `HandleTaskbarScroll`) перед обращением к кэшу или UI Automation проверяют, что `WindowFromPoint` под курсором принадлежит `explorer.exe` (класс `Shell_TrayWnd`, `Shell_SecondaryTrayWnd`, `TaskListThumbnailWnd` или `XamlExplorerHostIslandWindow` в зоне панели задач) и не является окном собственного процесса (`Environment.ProcessId`).
- [x] В `HandleTaskbarScroll` и проверках процесса кэшируется PID `explorer.exe` / используется `Environment.ProcessId` без аллокации `Process.GetCurrentProcess()` на каждый тик колеса.
- [x] При нажатии средней кнопки мыши или прокрутке колеса в полноэкранной/безрамочной игре, браузере, IDE или над собственным окном FluentFlyout (`TaskbarWindow`) ввод проходит мгновенно без вызовов `AutomationElement` и без перехвата клика (проверено в изолированном стенде над сторонним окном; требуется ручная проверка в живой игре и на панели задач Windows 11).
- [x] Сборка `FluentFlyout.NativeTaskbar` (`Release|x64`) и `FluentFlyoutWPF` (`Release|x64`) проходит без ошибок, нативная DLL скопирована в выходную папку.

## Comments

- Введён общий хелпер `ExplorerTaskbarHelper` для обнаружения видимых панелей задач `explorer.exe` без дублирования `EnumWindows`/`GetClassName`.
- В `NativeTaskbarBridge` и `dllmain.cpp` устранены дублирование коллекций хуков, межпоточная гонка `DOWN`/`UP` на разных потоках панели задач и приведён порядок освобождения shared memory / `FreeLibrary` в `Stop()` к порядку из `docs/coding-standards.md`.
- В `HandleTaskbarScroll` добавлена проверка через `TryGetTaskbarTargetAtPoint`, `IsSystemTrayScrollTarget` и `IsCachedVolumeIconPoint`, чтобы колёсико над системным треем (`TrayNotifyWnd` / кэшированным прямоугольником иконки громкости) не перехватывалось `WH_MOUSE_LL`, а доходило до `FFNT_GetMsgProc -> OnQueryWheel`.
- В `NativeMethods.cs` добавлен импорт `PostThreadMessage` (`PostThreadMessageW`), используемый в `NativeTaskbarBridge.Stop()`.
- Сборка C++ (`Release|x64`) и WPF (`Release|x64`) выполнена без ошибок и без новых предупреждений; `FluentFlyout.NativeTaskbar.dll` скопирована в `FluentFlyoutWPF\bin\x64\Release\net10.0-windows10.0.22000.0\`.
- Изолированным стендом поверх финальной сборки `FluentFlyout.dll` подтверждено: 50 нажатий/отпусканий средней кнопки в `HookCallback` прошли за 0.015 мс, 50 событий `WM_MOUSEWHEEL` над не-taskbar окном — за 0.237 мс, а `OnQueryMiddleDown` и `OnQueryWheel` возвращают `false` даже при совпадении кэшированных координат.
- Проведены два цикла двухосевого `code-review` (`Standards` + `Spec`); все замечания устранены до финальной сборки.
- Ручная проверка в полноэкранной/безрамочной игре и на панели задач Windows 11 остаётся за пользователем (приложение автоматически не запускалось согласно `AGENTS.md`).
