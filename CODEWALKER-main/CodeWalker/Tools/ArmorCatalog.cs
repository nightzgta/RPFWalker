using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;

namespace CodeWalker.Tools
{
    public sealed class ArmorCopyTarget
    {
        public ArmorCopyTarget(
            string folderName,
            string modelName,
            string textureBaseName,
            char firstTextureVariant,
            char lastTextureVariant)
        {
            FolderName = folderName;
            ModelName = modelName;
            TextureBaseName = textureBaseName;
            FirstTextureVariant = firstTextureVariant;
            LastTextureVariant = lastTextureVariant;
        }

        public string FolderName { get; }
        public string ModelName { get; }
        public string TextureBaseName { get; }
        public char FirstTextureVariant { get; }
        public char LastTextureVariant { get; }

        public IEnumerable<string> TextureNames()
        {
            for (var letter = FirstTextureVariant; letter <= LastTextureVariant; letter++)
            {
                yield return TextureBaseName + "_" + letter + "_uni.ytd";
            }
        }
    }

    public sealed class ArmorDefinition
    {
        public ArmorDefinition(string platform, string name, params ArmorCopyTarget[] targets)
        {
            Platform = platform;
            Name = name;
            Targets = Array.AsReadOnly(targets);
        }

        public string Platform { get; }
        public string Name { get; }
        public IReadOnlyList<ArmorCopyTarget> Targets { get; }

        public int OutputFileCount
        {
            get
            {
                var count = 0;
                foreach (var target in Targets)
                {
                    count++;
                    count += target.LastTextureVariant - target.FirstTextureVariant + 1;
                }
                return count;
            }
        }
    }

    public static class ArmorCatalog
    {
        public static IReadOnlyList<ArmorDefinition> Items { get; } =
            new ReadOnlyCollection<ArmorDefinition>(new[]
            {
                new ArmorDefinition(
                    "MajesticRP",
                    "Тяжелый служебный бронежилет",
                    new ArmorCopyTarget(
                        "mp_m_freemode_01_mp_m_clothes_pack0",
                        "task_008_u.ydd",
                        "task_diff_008",
                        'a',
                        'h')),

                new ArmorDefinition(
                    "MajesticRP",
                    "Тяжелый бронежилет",
                    new ArmorCopyTarget(
                        "mp_m_freemode_01_mp_m_clothes_pack0",
                        "task_000_u.ydd",
                        "task_diff_000",
                        'a',
                        'i')),

                new ArmorDefinition(
                    "MajesticRP",
                    "Сверхтяжелый бронежилет",
                    new ArmorCopyTarget(
                        "mp_m_freemode_01_male_apt01",
                        "task_002_u.ydd",
                        "task_diff_002",
                        'a',
                        'c')),

                new ArmorDefinition(
                    "MajesticRP",
                    "Легкий бронежилет",
                    new ArmorCopyTarget(
                        "mp_m_freemode_01_mp_m_january2016",
                        "task_011_u.ydd",
                        "task_diff_011",
                        'a',
                        'j')),

                new ArmorDefinition(
                    "GTA5RP",
                    "Государственный бронежилет",
                    new ArmorCopyTarget(
                        "mp_m_freemode_01_mp_m_gta5rp_skins2",
                        "task_005_u.ydd",
                        "task_diff_005",
                        'd',
                        'i')),

                new ArmorDefinition(
                    "GTA5RP",
                    "Крайм бронежилет",
                    new ArmorCopyTarget(
                        "mp_m_freemode_01_mp_m_gta5rp_skins2",
                        "task_000_u.ydd",
                        "task_diff_000",
                        'a',
                        'e'),
                    new ArmorCopyTarget(
                        "mp_m_freemode_01_mp_m_gta5rp_skins2",
                        "task_005_u.ydd",
                        "task_diff_005",
                        'c',
                        'c'))
            });
    }
}
