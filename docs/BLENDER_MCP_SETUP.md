# Подключение Blender, Sollumz и Blender MCP к RPF Walker

Этот гайд описывает полную связку для создания и правки 3D-моделей GTA V (`.ydr`, `.ydd`, `.yft`, `.ybn`, `.ytd`) с помощью AI:

- **RPF Walker MCP** (встроен в `RPF Walker.exe`) — читает и редактирует `.rpf`, извлекает модели в CodeWalker XML + `.obj` + `.dds`, компилирует XML обратно в бинарный формат GTA V, проверяет лимиты движка и открывает результат в 3D Model Viewer.
- **Sollumz** (аддон для Blender) — открывает и сохраняет нативный формат CodeWalker XML (`.ydr.xml`, `.ydd.xml`, `.yft.xml`, `.ybn.xml`) со всеми шейдерами GTA V, костями, коллизиями и LOD.
- **Blender MCP** (`blender-mcp`) — даёт AI-клиенту (Claude Code, Claude Desktop, Cursor, Gemini CLI) прямое управление живым окном Blender (создание геометрии, материалов, запуск `bpy`).

---

## 1. Установка Blender и аддона Sollumz

### Шаг 1.1. Установите Blender 4.x
1. Скачайте **Blender 4.2 LTS** или **4.3+** с [blender.org/download](https://www.blender.org/download/) и установите в стандартную папку.
2. RPF Walker автоматически ищет `blender.exe` в:
   - `C:\Program Files\Blender Foundation\Blender*\blender.exe`
   - `C:\Program Files (x86)\Blender Foundation\Blender*\blender.exe`
   - `%LOCALAPPDATA%\Programs\Blender Foundation\Blender*\blender.exe`
   - `C:\Program Files (x86)\Steam\steamapps\common\Blender\blender.exe`
   - системной переменной `PATH`

### Шаг 1.2. Установите Sollumz (для форматов GTA V)
1. Скачайте последний релиз **Sollumz** (`.zip`) со страницы [github.com/Skylumz/Sollumz/releases](https://github.com/Skylumz/Sollumz/releases).
2. Откройте Blender → **Edit → Preferences → Add-ons** (или **Get Extensions → Install from Disk…** в Blender 4.2+).
3. Нажмите **Install from Disk…**, выберите скачанный `.zip` архив Sollumz и поставьте галочку включения.
4. RPF Walker автоматически обнаруживает Sollumz в:
   - `%APPDATA%\Blender Foundation\Blender\<версия>\scripts\addons\Sollumz`
   - `%APPDATA%\Blender Foundation\Blender\<версия>\extensions\user_default\sollumz`

### Шаг 1.3. Проверьте связку из RPF Walker
Запустите `RPF Walker.exe` и попросите AI выполнить инструмент `model_blender_status`:
- `installed: true` + `executablePath` — Blender найден.
- `sollumzInstalled: true` + `sollumzPath` — Sollumz найден и готов к XML round-trip.

---

## 2. Как работает связка RPF Walker ↔ Blender (без Blender MCP)

Даже без внешнего `blender-mcp` внутри `RPF Walker.exe` уже встроены 6 инструментов мастерской моделей (`model_workshop`):

| MCP Tool | Что делает |
|---|---|
| `model_blender_status` | Проверяет установленные версии Blender и наличие Sollumz |
| `model_export_for_blender` | Экспортирует `.ydr/.ydd/.yft/.ybn/.ytd` из RPF или с диска в CodeWalker XML + `.dds` текстуры + `.obj` + готовый скрипт `open_in_blender.py` |
| `model_open_in_blender` | Запускает окно Blender с экспортированным `.obj`, `.blend` или созданным в этом сеансе RPF Walker скриптом `.py` |
| `model_generate_blender_script` | Генерирует готовые `bpy`-скрипты (`create_gta_prop_template`, `import_sollumz_xml`, `create_lod_decimate`, `export_sollumz_xml`) |
| `model_import_from_xml` | Компилирует отредактированный CodeWalker/Sollumz XML обратно в бинарный GTA V ресурс (`.ydr`/`.yft`/`.ydd`/`.ybn`/`.ytd`), валидирует через `CodeWalker.Core` и при `preview_in_viewer: true` сразу открывает в 3D Model Viewer |
| `model_validate_gta_budget` | Проверяет модель на лимиты движка GTA V (≤ 65 535 вершин на геометрию, ≤ 128 костей, наличие LOD, шейдеров и текстур) |

### Типовой цикл правки существующей модели
1. **Экспорт из RPF**: AI вызывает `model_export_for_blender` → в выбранной папке появляются `model.ydr.xml`, текстуры `.dds`, `model.obj` и `open_in_blender.py`.
2. **Открытие в Blender**: AI вызывает `model_open_in_blender` с `open_in_blender.py` → открывается Blender и автоматически импортирует модель (через Sollumz, если установлен, иначе `.obj`).
3. **Правка в Blender**: редактируете геометрию/материалы (вручную или через Blender MCP), затем экспортируете через Sollumz обратно в `model.ydr.xml`.
4. **Компиляция и предпросмотр**: AI вызывает `model_import_from_xml` с `preview_in_viewer: true` → собирается бинарный `.ydr` и сразу открывается в 3D Model Viewer RPF Walker.
5. **Проверка лимитов**: AI вызывает `model_validate_gta_budget`.
6. **Упаковка обратно в `.rpf`** (только после вашего подтверждения): AI создаёт план через `archive_create_change_plan`, делает SHA-256 бэкап и применяет через `archive_apply_plan`.

---

## 3. Настройка Blender MCP (`blender-mcp`) вместе с RPF Walker MCP

Чтобы AI мог **не только экспортировать/импортировать**, но и **сам моделировать прямо в сцене Blender** (двигать вершины, строить пропы, назначать шейдеры, генерировать LOD), подключите `blender-mcp` рядом с `rpfwalker`.

### Шаг 3.1. Установите `uv`

```powershell
winget install --id=astral-sh.uv -e
```

Перезапустите терминал и проверьте `uvx --version`.

### Шаг 3.2. Установите аддон Blender MCP в Blender
1. Скачайте файл `addon.py` из репозитория [github.com/ahujasid/blender-mcp](https://github.com/ahujasid/blender-mcp).
2. В Blender откройте **Edit → Preferences → Add-ons → Install from Disk…** и выберите `addon.py`.
3. Включите галочку **Interface: Blender MCP**.
4. В окне 3D Viewport нажмите клавишу `N` → перейдите во вкладку **BlenderMCP** → нажмите **Connect to Claude** (поднимется локальный сервер на `127.0.0.1:9876`).

Оставьте открытыми **RPF Walker** и **Blender**. Для экспорта и запуска Blender снимите флажок **READ-ONLY** в панели MCP. Используйте отдельную рабочую папку. Для запуска Blender из RPF Walker потребуется подтверждение в окне.

## 4. Готовые MCP-конфиги (RPF Walker + Blender MCP)

В панели MCP (`Ctrl+Shift+A`) нажмите **Скопировать JSON для MCP**. Кнопка копирует только конфигурацию RPF Walker. Добавляйте внешний сервер `blender-mcp` отдельно, если хотите дать клиенту управление Blender. В примерах ниже замените путь к программе на свой. Для HTTP смотрите [инструкцию по токену](AI_MCP_ARCHITECTURE.md#подключение-по-http).

### Вариант A. Claude Code

```bat
claude mcp add rpfwalker -- "C:\Path\To\RPF Walker.exe" --mcp
claude mcp add blender -- uvx blender-mcp
```

### Вариант B: Claude Desktop
Файл: `%APPDATA%\Claude\claude_desktop_config.json`

```json
{
  "mcpServers": {
    "rpfwalker": {
      "command": "C:\\Path\\To\\RPF Walker.exe",
      "args": ["--mcp"]
    },
    "blender": {
      "command": "uvx",
      "args": ["blender-mcp"]
    }
  }
}
```

### Вариант C: Cursor
Файл: `%USERPROFILE%\.cursor\mcp.json` (или `.cursor/mcp.json` в проекте)

```json
{
  "mcpServers": {
    "rpfwalker": {
      "command": "C:\\Path\\To\\RPF Walker.exe",
      "args": ["--mcp"]
    },
    "blender": {
      "command": "uvx",
      "args": ["blender-mcp"]
    }
  }
}
```

### Вариант D: Gemini CLI
Файл: `%USERPROFILE%\.gemini\settings.json`

```json
{
  "mcpServers": {
    "rpfwalker": {
      "command": "C:\\Path\\To\\RPF Walker.exe",
      "args": ["--mcp"]
    },
    "blender": {
      "command": "uvx",
      "args": ["blender-mcp"]
    }
  }
}
```

---

## 5. Примеры задач для связки RPF Walker + Blender MCP

- *«Проверь через `model_blender_status`, готовы ли Blender и Sollumz.»*
- *«Экспортируй `prop_chair_01a.ydr` из открытого архива в `E:\work\chair` и открой его в Blender.»*
- *«В Blender создай новый GTA V проп (неоновая вывеска), настрой LOD через Decimate, экспортируй в Sollumz XML, скомпилируй через `model_import_from_xml` и покажи в Model Viewer RPF Walker.»*
- *«Проверь скомпилированный `.ydr` через `model_validate_gta_budget` и подготовь план добавления в `dlc.rpf`.»*

---

## 6. Частые проблемы и решения

| Проблема | Причина и решение |
|---|---|
| Клиент не видит окно RPF Walker | Окно `RPF Walker.exe` не запущено (`headless = false`). Сначала откройте `RPF Walker.exe` или добавьте флаг `--launch-gui` в `args`. |
| `model_blender_status` показывает `installed: false` | Blender установлен в нестандартную папку. Добавьте папку с `blender.exe` в системный `PATH` и перезапустите RPF Walker. |
| `sollumzInstalled: false` | Sollumz не установлен или выключен в Blender Preferences. Установите `.zip` из GitHub Sollumz в нужную версию Blender. |
| Blender MCP не отвечает | В открытом Blender нажмите `N` → **BlenderMCP** → **Connect to Claude** (порт `9876`). |
| Ошибка записи в `.rpf` (`READ-ONLY`) | По умолчанию в приложении включён безопасный режим `READ-ONLY`. Снимите галочку **READ-ONLY** в панели **MCP → «Настройка и гайд»** внутри `RPF Walker.exe` и подтвердите план изменений. |
