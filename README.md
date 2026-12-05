![Главное окно RPF Walker со списком архивов GTA V](docs/showcase/rpf-walker.png)

# RPF Walker

Редактор архивов GTA V для Windows x64. Интерфейс на WPF, операции с архивами на Rust.

## Скачать

**[Установщик EXE](https://github.com/nightzgta/RPFWalker/releases/download/v1.0.1/RPF-Walker-1.0.1-win-x64-Setup.exe)** · **[Portable ZIP](https://github.com/nightzgta/RPFWalker/releases/download/v1.0.1/RPF-Walker-1.0.1-win-x64-Portable.zip)** · [Что нового в 1.0.1](https://github.com/nightzgta/RPFWalker/releases/tag/v1.0.1)

- **Setup** добавляет ярлыки и регистрирует форматы GTA V. Для обновления запустите установщик поверх текущей версии.
- **Portable** достаточно распаковать в отдельную папку и открыть `RPF Walker.exe`.

Среда .NET входит в оба пакета. Укажите папку GTA V в настройках, чтобы просмотрщик загружал модели PED, анимации и обвесы из игры.

## Возможности

- **Архивы RPF** · Вложенные архивы, поиск по мере ввода и метки шифрования OPEN, AES и NG.
- **Редактирование** · Импорт, извлечение и пакетные операции с откатом при сбое.
- **Просмотр ресурсов** · Модели YDD, YDR и YFT, текстуры YTD и анимации YCD.
- **Свойства файлов** · Размер, дата изменения и метаданные формата, в том числе вершины моделей и размеры текстур.
- **Частицы YPT** · Предпросмотр в 3D с переключателями отдельных эмиттеров.
- **Тюнинг автомобилей** · Выбор деталей, смена цвета кузова и анимация дверей, капота и багажника.
- **Восстановление архивов** · Archive Fix и поддерживаемые варианты ONYX средствами Rust.

## Сборка

Нужны .NET 10 SDK, Rust x64 MSVC, Visual Studio Build Tools с C++ и Windows SDK.

```bat
build.bat
```

Запустите `BUILD-WPF\RPF Walker.exe`. Сборка дистрибутивов описана в [инструкции выпуска](tools/release/README.md).

Основано на [CodeWalker](https://github.com/dexyfex/CodeWalker). [Лицензия MIT](LICENSE) · [Сторонние компоненты](NOTICE.md)
