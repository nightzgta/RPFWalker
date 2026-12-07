using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace CodeWalker.RpfExplorer.WpfPrototype
{
    internal enum ExplorerMenuAction
    {
        Open, FileInfo, ArchiveInfo, Export, ExportXml, ExportArchive, ExportFolder,
        Import, Replace, NewFolder, NewArchive, Paste, CopyName, CopyPath, OpenInExplorer,
        Rename, Delete, Defragment, ArchiveFix, FolderArchiveFix, RecoverArchive,
        PinRoot, CloseRoot, CloseSearch
    }

    internal sealed record ExplorerMenuItemSetting(string Action, bool Visible = true,
        bool SeparatorBefore = false, string Title = null);

    internal sealed record ExplorerMenuProfile(string Id, string Area, string Title, string Sample,
        IReadOnlyList<ExplorerMenuItemSetting> Defaults)
    {
        public override string ToString() => Title;
    }

    internal static class ExplorerContextMenus
    {
        private const string Disk = "Файлы на диске";
        private const string Archive = "Файлы в архиве";
        private const string Selection = "Папки и выбор";
        private const string Tree = "Дерево";

        private static readonly (string Extension, string Title, string Sample)[] XmlFormats =
        {
            (".ydd", "Модель YDD", "head_000_r.ydd"), (".ydr", "Модель YDR", "prop_roadcone02a.ydr"),
            (".yft", "Модель YFT", "carbonizzare.yft"), (".ytd", "Текстуры YTD", "body_diff.ytd"),
            (".ycd", "Анимация YCD", "move_m@multiplayer.ycd"), (".ypt", "Эффекты YPT", "core.ypt"),
            (".ybn", "Коллизии YBN", "collision.ybn"), (".ymap", "Карта YMAP", "objects.ymap"),
            (".ytyp", "Архетипы YTYP", "props.ytyp"), (".ymt", "Метаданные YMT", "peds.ymt"),
            (".ymf", "Манифест YMF", "_manifest.ymf"), (".rel", "Аудиоданные REL", "game.dat151.rel"),
            (".ynd", "Пути YND", "nodes0.ynd"), (".ynv", "Навигация YNV", "navmesh.ynv"),
            (".yvr", "Запись транспорта YVR", "recording.yvr"), (".ywr", "Запись YWR", "recording.ywr"),
            (".yld", "Ткань YLD", "cloth.yld"), (".yed", "Выражения YED", "expressions.yed"),
            (".yfd", "Фильтры YFD", "filters.yfd"), (".awc", "Аудио AWC", "boar_near.awc"),
            (".fxc", "Шейдеры FXC", "water_foam.fxc"), (".mrf", "Анимация MRF", "movement.mrf"),
            (".pso", "Метаданные PSO", "data.pso"), (".cut", "Кат-сцена CUT", "intro.cut"),
            (".ypdb", "Выражения YPDB", "expressions.ypdb"),
            ("heightmap.dat", "Карта высот", "heightmap.dat"), ("cache_y.dat", "Кэш карты", "cache_y.dat")
        };

        private static readonly HashSet<string> XmlExtensions = new(
            XmlFormats.Select(format => format.Extension), StringComparer.OrdinalIgnoreCase);

        internal static IReadOnlyList<ExplorerMenuProfile> Profiles { get; } = MakeProfiles().ToArray();
        private static readonly Dictionary<string, ExplorerMenuProfile> ProfilesById = Profiles.ToDictionary(profile => profile.Id);

        internal static ExplorerMenuProfile GetProfile(string id) => ProfilesById[id];
        internal static bool IsXmlResource(string name) => XmlExtensions.Contains(GetXmlFormat(name));

        private static string GetXmlFormat(string name)
        {
            var file = Path.GetFileName(name ?? string.Empty).ToLowerInvariant();
            if (file.EndsWith("cache_y.dat", StringComparison.Ordinal)) return "cache_y.dat";
            if (file.StartsWith("heightmap", StringComparison.Ordinal) && file.EndsWith(".dat", StringComparison.Ordinal)) return "heightmap.dat";
            return Path.GetExtension(file);
        }

        internal static ExplorerMenuProfile ForFile(string name, bool insideArchive)
        {
            var ext = GetXmlFormat(name);
            return GetProfile((insideArchive ? "file.archive" : "file.disk") +
                (XmlExtensions.Contains(ext) ? ext : ".other"));
        }

        internal static IReadOnlyList<ExplorerMenuItemSetting> GetItems(ExplorerMenuProfile profile,
            IReadOnlyDictionary<string, List<ExplorerMenuItemSetting>> settings)
        {
            if (settings == null || !settings.TryGetValue(profile.Id, out var saved) || saved == null)
                return profile.Defaults;

            var allowed = profile.Defaults.Select(item => item.Action).ToHashSet(StringComparer.Ordinal);
            var result = new List<ExplorerMenuItemSetting>(allowed.Count);
            foreach (var item in saved)
            {
                if (item?.Action != null && allowed.Remove(item.Action))
                    result.Add(item with { Title = NormalizeTitle(item.Title) });
            }
            result.AddRange(profile.Defaults.Where(item => allowed.Contains(item.Action)));
            return result;
        }

        internal static string NormalizeTitle(string title)
        {
            if (string.IsNullOrWhiteSpace(title)) return null;
            title = title.Trim().Replace('\r', ' ').Replace('\n', ' ').Replace('\t', ' ');
            return title.Length > 80 ? title[..80] : title;
        }

        internal static string GetTitle(ExplorerMenuAction action) => action switch
        {
            ExplorerMenuAction.Open => "Открыть",
            ExplorerMenuAction.FileInfo => "Информация о файле…",
            ExplorerMenuAction.ArchiveInfo => "Информация об архиве…",
            ExplorerMenuAction.Export => "Экспортировать",
            ExplorerMenuAction.ExportXml => "Экспортировать XML",
            ExplorerMenuAction.ExportArchive => "Экспортировать всё из архива…",
            ExplorerMenuAction.ExportFolder => "Экспортировать всё из папки…",
            ExplorerMenuAction.Import => "Импортировать файл сюда",
            ExplorerMenuAction.Replace => "Заменить…",
            ExplorerMenuAction.NewFolder => "Создать папку",
            ExplorerMenuAction.NewArchive => "Создать новый RPF…",
            ExplorerMenuAction.Paste => "Вставить",
            ExplorerMenuAction.CopyName => "Копировать имя",
            ExplorerMenuAction.CopyPath => "Копировать путь",
            ExplorerMenuAction.OpenInExplorer => "Открыть в проводнике Windows",
            ExplorerMenuAction.Rename => "Переименовать",
            ExplorerMenuAction.Delete => "Удалить",
            ExplorerMenuAction.Defragment => "Дефрагментировать RPF",
            ExplorerMenuAction.ArchiveFix => "Archive Fix",
            ExplorerMenuAction.FolderArchiveFix => "Archive Fix для всех RPF…",
            ExplorerMenuAction.RecoverArchive => "Восстановление RPF",
            ExplorerMenuAction.PinRoot => "Закрепить корень",
            ExplorerMenuAction.CloseRoot => "Закрыть этот корень",
            ExplorerMenuAction.CloseSearch => "Закрыть поиск",
            _ => throw new ArgumentOutOfRangeException(nameof(action))
        };

        private static IEnumerable<ExplorerMenuProfile> MakeProfiles()
        {
            foreach (var inside in new[] { false, true })
            {
                var prefix = inside ? "file.archive" : "file.disk";
                var area = inside ? Archive : Disk;
                yield return new ExplorerMenuProfile(prefix + ".other", area, "Обычный файл", "readme.txt", FileActions(inside, false));
                foreach (var (extension, title, sample) in XmlFormats)
                    yield return new ExplorerMenuProfile(prefix + extension, area, title, sample, FileActions(inside, true));
            }

            yield return Profile("list.archive", Selection, "Архив RPF", "update.rpf",
                [ExplorerMenuAction.Open, ExplorerMenuAction.ArchiveInfo],
                [ExplorerMenuAction.Export, ExplorerMenuAction.ExportArchive, ExplorerMenuAction.Import],
                CopyActions(), RenameDelete(), ArchiveTools(false));
            yield return Profile("list.folder.disk", Selection, "Папка на диске", "update",
                [ExplorerMenuAction.Open], [ExplorerMenuAction.Export, ExplorerMenuAction.Import, ExplorerMenuAction.NewFolder],
                CopyActions(), RenameDelete(), [ExplorerMenuAction.FolderArchiveFix]);
            yield return Profile("list.folder.archive", Selection, "Папка в архиве", "models",
                [ExplorerMenuAction.Open], [ExplorerMenuAction.Export, ExplorerMenuAction.Import, ExplorerMenuAction.NewFolder],
                CopyActions(), RenameDelete());
            yield return Profile("list.multiple", Selection, "Несколько элементов", "3 файла",
                [ExplorerMenuAction.Export, ExplorerMenuAction.ExportXml], CopyActions(), [ExplorerMenuAction.Delete]);
            yield return Profile("list.empty.disk", Selection, "Пустая область папки", "Свободное место",
                [ExplorerMenuAction.Import, ExplorerMenuAction.NewFolder, ExplorerMenuAction.NewArchive, ExplorerMenuAction.Paste]);
            yield return Profile("list.empty.archive", Selection, "Пустая область в архиве", "Свободное место",
                [ExplorerMenuAction.Import, ExplorerMenuAction.NewFolder, ExplorerMenuAction.NewArchive, ExplorerMenuAction.Paste],
                [ExplorerMenuAction.ExportFolder], ArchiveTools(false));

            yield return TreeFolder("tree.root.gta", "Корень GTA V", "GTA V", true, false);
            yield return TreeFolder("tree.root.disk", "Корневая папка", "Mods", true, true);
            yield return TreeFolder("tree.folder.disk", "Папка на диске", "update", false, false);
            yield return Profile("tree.folder.archive", Tree, "Папка в архиве", "cdimages",
                [ExplorerMenuAction.Open], [ExplorerMenuAction.Export, ExplorerMenuAction.Import, ExplorerMenuAction.NewFolder],
                CopyActions(), RenameDelete(), ArchiveTools(true));
            yield return TreeArchive("tree.root.archive", "Архив во вкладке", "x64v.rpf", false, true);
            yield return TreeArchive("tree.archive.disk", "Архив на диске", "update.rpf", true, false);
            yield return TreeArchive("tree.archive.nested", "Вложенный архив", "ptfx_hi.rpf", false, false);
            yield return Profile("tree.search", Tree, "Результаты поиска", "Поиск",
                [ExplorerMenuAction.CloseSearch]);
        }

        private static IReadOnlyList<ExplorerMenuItemSetting> FileActions(bool inside, bool xml)
        {
            var export = new List<ExplorerMenuAction> { ExplorerMenuAction.Export };
            if (xml) export.Add(ExplorerMenuAction.ExportXml);
            if (inside) export.Add(ExplorerMenuAction.Replace);
            return Items([ExplorerMenuAction.FileInfo, ExplorerMenuAction.Open], export.ToArray(), CopyActions(), RenameDelete());
        }

        private static ExplorerMenuProfile TreeFolder(string id, string title, string name, bool root, bool canClose) =>
            Profile(id, Tree, title, name, [ExplorerMenuAction.Open],
                [ExplorerMenuAction.Import, ExplorerMenuAction.NewFolder, ExplorerMenuAction.NewArchive],
                [ExplorerMenuAction.CopyName, ExplorerMenuAction.CopyPath, ExplorerMenuAction.OpenInExplorer],
                root ? [] : RenameDelete(), [ExplorerMenuAction.FolderArchiveFix],
                !root ? [] : canClose ? [ExplorerMenuAction.PinRoot, ExplorerMenuAction.CloseRoot] : [ExplorerMenuAction.PinRoot]);

        private static ExplorerMenuProfile TreeArchive(string id, string title, string name, bool physical, bool root) =>
            Profile(id, Tree, title, name, [ExplorerMenuAction.Open, ExplorerMenuAction.ArchiveInfo],
                physical ? [ExplorerMenuAction.ExportArchive, ExplorerMenuAction.Import, ExplorerMenuAction.NewFolder] :
                    [ExplorerMenuAction.Export, ExplorerMenuAction.ExportArchive, ExplorerMenuAction.Import, ExplorerMenuAction.NewFolder],
                physical ? [ExplorerMenuAction.CopyName, ExplorerMenuAction.CopyPath, ExplorerMenuAction.OpenInExplorer] : CopyActions(),
                root ? [] : RenameDelete(), ArchiveTools(true), root ? [ExplorerMenuAction.PinRoot, ExplorerMenuAction.CloseRoot] : []);

        private static ExplorerMenuProfile Profile(string id, string area, string title, string sample, params ExplorerMenuAction[][] groups) =>
            new(id, area, title, sample, Items(groups));

        private static IReadOnlyList<ExplorerMenuItemSetting> Items(params ExplorerMenuAction[][] groups) =>
            groups.Where(group => group.Length > 0)
                .SelectMany((group, i) => group.Select((action, j) => new ExplorerMenuItemSetting(action.ToString(),
                    Visible: action != ExplorerMenuAction.FileInfo, SeparatorBefore: i > 0 && j == 0)))
                .ToArray();

        private static ExplorerMenuAction[] CopyActions() => [ExplorerMenuAction.CopyName, ExplorerMenuAction.CopyPath];
        private static ExplorerMenuAction[] RenameDelete() => [ExplorerMenuAction.Rename, ExplorerMenuAction.Delete];
        private static ExplorerMenuAction[] ArchiveTools(bool recovery) => recovery
            ? [ExplorerMenuAction.Defragment, ExplorerMenuAction.ArchiveFix, ExplorerMenuAction.RecoverArchive]
            : [ExplorerMenuAction.Defragment, ExplorerMenuAction.ArchiveFix];
    }
}
