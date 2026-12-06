# 03: Выгрузка внедрённой Native DLL из explorer.exe при закрытии ПО

**What to build:** При корректном закрытии приложения внедрённая в `explorer.exe` текущего пользователя библиотека `FluentFlyout.NativeTaskbar.dll` гарантированно выгружается из памяти в безопасном порядке (снятие хука, ожидание завершения активных коллбэков, освобождение shared memory и выгрузка модуля).

**Blocked by:** None (can start immediately)

**Status:** done

- [x] После корректного закрытия приложения `FluentFlyout.NativeTaskbar.dll` отсутствует в списке загруженных модулей `explorer.exe` текущего пользователя.
- [x] `explorer.exe` продолжает работать стабильно после выгрузки DLL.
