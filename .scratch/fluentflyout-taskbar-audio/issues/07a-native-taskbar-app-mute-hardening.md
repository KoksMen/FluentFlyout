# 07a: Стабилизация и исправление замечаний code-review для middle-click mute

**What to build:** Исправить критичные замечания code-review по безопасности выгрузки native DLL, парности DOWN/UP при отключении посередине жеста и логированию ошибок.

**Blocked by:** 07-native-taskbar-app-mute.

**Status:** done

- [x] Счётчик `activeCallbacks` перенесён в `FfntSharedConfig` (shared memory), а `NativeTaskbarBridge.Stop()` ожидает обнуления `activeCallbacks` (до 200 мс) перед вызовом `FreeLibrary`.
- [x] В `dllmain.cpp` и `TaskbarAppVolumeService.cs` проверка `g_interceptedMiddleDown` / `_interceptedMiddleDown` для `UP` выполняется до проверки `enabled`, чтобы начатый жест всегда завершался парой.
- [x] Все пустые `catch` в `NativeTaskbarBridge.cs` заменены на логирование через `Logger.Debug`.
- [x] Удалён мёртвый код (`FFNT_AttachHost`, неработающий вызов `FFNT_DetachHost` из процесса хоста).
- [x] `FluentFlyout.NativeTaskbar.dll` (Release x64) и `FluentFlyoutWPF` (Release) пересобраны без ошибок и скопированы в выходную папку.
