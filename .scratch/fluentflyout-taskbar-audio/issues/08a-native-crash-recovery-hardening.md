# 08A: Исправление замечаний Safe mode, восстановления и очистки native-интеграции

**What to build:** Устранить ошибки логики восстановления после сбоев и перезапуска Explorer, исправить поведение `--safe-mode` и привести порядок очистки/выгрузки DLL в соответствие с TD-9 и TD-10.

**Blocked by:** 08: Safe mode и восстановление native-интеграции после сбоев.

**Status:** done

- [x] `HandleExplorerRestart()` учитывает `NativeRecoveryBehavior == 0` («Спросить») и увеличивает `NativeConsecutiveFailures` при сбое/перезапуске Explorer.
- [x] `StartNativeMiddleClickMute()` сбрасывает `NativeConsecutiveFailures` при успешном запуске после ручного повторного включения.
- [x] В `--safe-mode` переключение `TaskbarAppMiddleClickMuteEnabled` сохраняет выбор пользователя для следующего обычного запуска и не сбрасывается в `false`.
- [x] Дублирующая логика восстановления вынесена из `MainWindow.xaml.cs` в `TaskbarAppVolumeService`.
- [x] Порядок остановки в `NativeTaskbarBridge.Stop()` и `dllmain.cpp` строго соблюдает TD-9 / TD-10 (ожидание `ActiveCallbacks`, корректное завершение `WatchdogThreadProc` перед освобождением ресурсов, очистка при разрыве связи).
- [ ] `NativeConsecutiveFailures` и `NativeSessionInProgress` исключены из экспорта пользовательских настроек. (В коде отсутствует функционал экспорта настроек.)
