# RPFWalker

[![License: MIT](https://img.shields.io/badge/License-MIT-blue.svg)](LICENSE)

Кастомный **GTA V RPF Explorer** на базе [CodeWalker](https://github.com/dexyfex/CodeWalker): просмотр и редактирование `.rpf` архивов, Model Viewer, RPF Unlock (ONYX), Archive Fix.

## Возможности

- **RPF Browser** — навигация и извлечение RPF архивов GTA V
- **Model Viewer** — 3D просмотр моделей с шейдерами
- **RPF Unlock** — интеграция ONYX RPF Utility для защищённых архивов
- **Archive Fix** — восстановление повреждённых архивов GTA V

## Быстрый старт (Windows)

1. Установите [.NET SDK](https://dotnet.microsoft.com/download)
2. Клонируйте репозиторий
3. Запустите `build.bat`
4. На рабочем столе появится папка `RPFWalker`
5. Запустите `CodeWalker RPF Explorer.exe` и укажите папку с GTA V

Для разработки: `run-dev.bat` — Debug-сборка из `src\`.

## Состав portable-сборки

| Папка / файл | Назначение |
|--------------|------------|
| `CodeWalker RPF Explorer.exe` | Главное приложение |
| `lib\` | Зависимости (.dll) |
| `icons\` | Иконки дерева файлов (OpenIV-style) |
| `Shaders\` | Скомпилированные шейдеры Model Viewer |
| `archive-fix\` | ArchiveFix + crypto keys |
| `onyx\` | ONYX RPF Utility (unlock) |
| `localization\` | Локализация UI |

## Структура репозитория

```
rpf-explorer/
├── build.bat              # portable → Desktop\RPFExplorer
├── run-dev.bat            # Debug для разработчиков
├── build/Build-Portable.ps1
└── src/
    ├── CodeWalker.sln
    ├── assets/            # icons, archive-fix, onyx
    ├── Shaders/           # *.cso для рендера
    └── CodeWalker*.csproj
```

## Требования

- Windows 10+
- .NET SDK (для сборки)

## Сторонние компоненты

- **CodeWalker** — [dexyfex/CodeWalker](https://github.com/dexyfex/CodeWalker) (MIT)
- **ArchiveFix / GTAToolkit** — `src/assets/archive-fix`
- **ONYX RPF Utility** — `src/assets/onyx` by mirz
- **Иконки** — OpenIV-style icon pack

Подробности: [NOTICE.md](NOTICE.md).

## Лицензия

См. [LICENSE](LICENSE). Производные работы должны соответствовать лицензии upstream CodeWalker.

## Дисклеймер

Инструмент предназначен для модификации игровых данных, которыми вы владеете легально. Используйте ответственно.
