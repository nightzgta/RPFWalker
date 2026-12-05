# RPF Walker

Редактор архивов GTA V для Windows x64 на базе CodeWalker с интерфейсом WPF и движком Rust

[![RPF Walker в работе — просмотр архивов RPF, частиц YPT и тюнинга автомобилей](docs/showcase/rpf-walker-preview.gif)](docs/showcase/rpf-walker-demo.mp4?raw=true)

[Смотреть полный ролик в 1080p](docs/showcase/rpf-walker-demo.mp4?raw=true) · [Скачать RPF Walker](https://github.com/nightzgta/RPFWalker/releases)

## Возможности

- **Архивы RPF** — просмотр вложенных архивов с метками OPEN, AES и NG, импорт, извлечение и пакетное редактирование
- **Частицы YPT** — воспроизведение эффектов в 3D с отдельными переключателями эмиттеров и направляющих
- **Тюнинг автомобилей** — просмотр деталей из архивов тюнинга, смена цвета кузова и анимация дверей, капота и багажника
- **Модели и текстуры** — просмотр YDD, YDR, YFT, YTD и анимаций YCD
- **Восстановление архивов** — Archive Fix и поддерживаемые заголовки ONYX средствами Rust

Укажите папку GTA V в настройках, чтобы просмотрщик загружал из игры PED, анимации и обвесы.

## Скачать

В разделе [Releases](https://github.com/nightzgta/RPFWalker/releases) доступны Setup с ярлыками и ассоциациями файлов и Portable ZIP. Распакуйте ZIP и запустите `RPF Walker.exe`. Среда .NET входит в оба пакета.

## Собрать из исходников

Нужны .NET 10 SDK, Rust x64 MSVC, Visual Studio Build Tools с C++ и Windows SDK.

```bat
build.bat
```

Запуск приложения из результата сборки — `BUILD-WPF\RPF Walker.exe`. Сборка дистрибутивов описана в [инструкции выпуска](tools/release/README.md). Локальные игровые ресурсы для опционального комплекта и таблицы для автономного Archive Fix добавляются отдельно и в исходники не входят.

Ранний вариант проекта сохранён в `src/`. Активные проекты WPF и Rust находятся в `CODEWALKER-main/`.

Проект основан на [CodeWalker](https://github.com/dexyfex/CodeWalker). См. [лицензию](LICENSE) и [уведомления о сторонних компонентах](NOTICE.md).