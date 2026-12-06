# AGENTS.md

Постоянные правила работы с репозиторием.

## Документы проекта

- Спецификация: `docs/spec.md`
- План реализации: `docs/plan.md`
- Стандарты разработки и проверки: `docs/coding-standards.md`

## Обязательные правила

- Выполняй только запрошенный объём работ; не изменяй согласованные требования без подтверждения пользователя.
- Соблюдай ограничения целевой платформы (portable x64, Windows 11 24H2/25H2) и правила из `docs/coding-standards.md`.
- Не запускай приложение автоматически для проверки и не вызывай `dotnet test` при отсутствии тестовых проектов.
- Не заявляй об успешной сборке или проверке, если команда не была фактически выполнена.

## Сборка проекта

- Нативный C++-проект `FluentFlyout.NativeTaskbar\FluentFlyout.NativeTaskbar.vcxproj` собирается через MSBuild Build Tools:
  `& "C:\Program Files (x86)\Microsoft Visual Studio\2022\BuildTools\MSBuild\Current\Bin\amd64\MSBuild.exe" FluentFlyout.NativeTaskbar\FluentFlyout.NativeTaskbar.vcxproj /p:Configuration=Release /p:Platform=x64 /v:minimal`
- WPF-проект `FluentFlyoutWPF\FluentFlyout.csproj` собирается через:
  `dotnet build FluentFlyoutWPF/FluentFlyout.csproj -c Release -p:Platform=x64 --no-restore -v:minimal`
- После сборки обязательно копируй `FluentFlyout.NativeTaskbar\x64\Release\FluentFlyout.NativeTaskbar.dll` в выходную папку рядом с `FluentFlyout.exe` (`FluentFlyoutWPF\bin\x64\Release\net10.0-windows10.0.22000.0\`) и всегда указывай полный путь к исполняемому файлу.

## Отчётность после работы над тикетом

При первом завершении работы над тикетом отвечай коротко, чётко, понятно и на русском языке в следующем формате:
1) Тикет полностью выполнен?
2) Что мне нужно запускать и где это находится (полный путь)?
3) Что мне нужно тестировать вручную?
3.1) Какой ожидаемый результат?
4) Что не было сделано?
5) Какие есть проблемы?
6) Что мне ещё стоит знать?
