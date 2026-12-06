# Выпуск новой версии RPF Walker

1. Обновите `Version` и `FileVersion` в проекте `CodeWalker.RPFExplorer.WpfPrototype.csproj`. Например, `1.0.1` и `1.0.1.0`.
2. Запустите из корня проекта в PowerShell 7. Укажите пути к NSIS, Obfuscar и 7-Zip на машине сборки. Скрипту также нужны .NET 10 SDK, Rust, MSVC Build Tools и Windows SDK. Для дистрибутива подготовьте данные в `CODEWALKER-main/PortableAssets` согласно `build_wpf.bat`. Таблицы ArchiveFix для Rust берутся из `gta-v-archive-fix-main/Cryptokeys`.

   ```powershell
   ./tools/release/New-WpfRelease.ps1 -MakeNsis 'C:\Tools\NSIS\makensis.exe' `
     -Obfuscar 'C:\Tools\Obfuscar\obfuscar.console.exe' -SevenZip 'C:\Program Files\7-Zip\7z.exe' -IncludeZip -GtaFolder 'D:\GTAV'
   ```

3. Проверьте собранный пакет. Укажите папку GTA V Legacy с `GTA5.exe` и зашифрованным `x64a.rpf` для проверки загрузки ключей в Setup и Portable. `-PreviousSetup` дополнительно проверяет обновление поверх старой установки. Тест использует временные папки и регистрацию для текущего пользователя, поэтому запускайте его в Windows-профиле без установленного RPF Walker.

   ```powershell
   ./tools/release/Test-WpfReleasePackages.ps1 -ReleaseDirectory './portable/1.0.3' -GtaFolder 'D:\GTAV' `
     -PreviousSetup './portable/1.0.2/RPF-Walker-1.0.2-win-x64-Setup.exe'
   ```

4. Прикрепите готовые `Setup.exe`, `Portable.zip`, `Portable.7z` и `SHA256SUMS.txt` из `portable/<версия>` к GitHub Release. Текст релиза берите из сгенерированного `RELEASE-NOTES.md`.

Обновление у пользователя запускается вручную. Для установленной копии закройте приложение, запустите новый Setup и выберите запомненную папку. Для Portable распакуйте свежий архив в отдельную папку. Оба режима используют настройки из `%LOCALAPPDATA%\RPF Walker`.
