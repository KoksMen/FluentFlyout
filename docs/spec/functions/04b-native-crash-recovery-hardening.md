# F4-B — Доработка Safe mode, восстановления и очистки native-интеграции

Уточняет реализацию [TD-9–TD-13](../appendices/technical-decisions.md) по результатам проверки тикета 08:

1. **Перезапуск Explorer (`TaskbarCreated`):**
   - `HandleExplorerRestart()` обязан учитывать все три режима `NativeRecoveryBehavior` (включая `0` — «Спросить» и `1` — «Всегда оставлять выключенной») и увеличивать `NativeConsecutiveFailures` при нештатном перезапуске.
2. **Сброс счётчика сбоев:**
   - При ручном повторном включении `TaskbarAppMiddleClickMuteEnabled` и успешном запуске `NativeConsecutiveFailures` сбрасывается в `0`.
3. **Safe mode (`--safe-mode`):**
   - Изменение `TaskbarAppMiddleClickMuteEnabled` в режиме `--safe-mode` сохраняется для следующего обычного запуска без принудительного сброса в `false`.
4. **Очистка и выгрузка DLL (TD-9 / TD-10):**
   - `NativeTaskbarBridge.Stop()` ожидает завершения `ActiveCallbacks` до снятия hook и выгрузки DLL.
   - `WatchdogThreadProc` при разрыве связи или завершении FluentFlyout запускает очистку и корректно завершается до освобождения shared-памяти в `DLL_PROCESS_DETACH`.
5. **Runtime-поля в настройках:**
   - `NativeConsecutiveFailures` и `NativeSessionInProgress` не включаются в экспорт пользовательских настроек.
