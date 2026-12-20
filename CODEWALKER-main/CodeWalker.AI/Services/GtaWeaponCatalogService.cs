// CodeWalker.AI/Services/GtaWeaponCatalogService.cs
using System;
using System.Collections.Generic;
using System.Linq;

namespace CodeWalker.AI.Services
{
    public sealed class GtaWeaponEntryDto
    {
        public string WeaponId { get; set; }
        public string ModelName { get; set; }
        public string DisplayName { get; set; }
        public string RussianName { get; set; }
        public string Category { get; set; }
        public string YdrFile => ModelName + ".ydr";
        public string HiYdrFile => ModelName + "_hi.ydr";
        public string YtdFile => ModelName + ".ytd";
        public string ArchiveHint { get; set; }
        public string[] Aliases { get; set; } = Array.Empty<string>();
    }

    /// <summary>
    /// Built-in GTA V weapon code-name &amp; model-name catalog (base game + major DLCs)
    /// for fast lookup by Russian/English names, slang aliases, WEAPON_* IDs, or w_* model names.
    /// </summary>
    public static class GtaWeaponCatalogService
    {
        private static GtaWeaponEntryDto W(
            string id, string model, string en, string ru, string category, string archiveHint, params string[] aliases) =>
            new GtaWeaponEntryDto
            {
                WeaponId = id,
                ModelName = model,
                DisplayName = en,
                RussianName = ru,
                Category = category,
                ArchiveHint = archiveHint,
                Aliases = aliases ?? Array.Empty<string>()
            };

        public static IReadOnlyList<GtaWeaponEntryDto> AllWeapons { get; } = new[]
        {
            // ===== PISTOLS =====
            W("WEAPON_PISTOL", "w_pi_pistol", "Pistol", "Пистолет", "pistol", "update/x64/dlcpacks/patchday8ng or x64e.rpf\\models\\cdimages\\weapons.rpf (update\\update.rpf may override)", "пистолет", "беретта", "beretta", "9mm"),
            W("WEAPON_PISTOL_MK2", "w_pi_pistolmk2", "Pistol Mk II", "Пистолет Mk II", "pistol", "dlcpacks/mpgunrunning/dlc.rpf (weapons.rpf)", "пистолет мк2", "mk2 pistol"),
            W("WEAPON_COMBATPISTOL", "w_pi_combatpistol", "Combat Pistol", "Боевой пистолет", "pistol", "x64e.rpf\\models\\cdimages\\weapons.rpf (update\\update.rpf may override)", "глок", "glock", "p2000", "боевой"),
            W("WEAPON_APPISTOL", "w_pi_appistol", "AP Pistol", "Бронебойный пистолет", "pistol", "x64e.rpf\\models\\cdimages\\weapons.rpf (update\\update.rpf may override)", "ап пистолет", "автопистолет", "бронебойный"),
            W("WEAPON_STUNGUN", "w_pi_stungun", "Stun Gun", "Электрошокер", "pistol", "x64e.rpf\\models\\cdimages\\weapons.rpf (update\\update.rpf may override)", "тазер", "шокер", "taser"),
            W("WEAPON_PISTOL50", "w_pi_pistol50", "Pistol .50", "Пистолет .50", "pistol", "dlcpacks/mpbusiness or x64e.rpf\\models\\cdimages\\weapons.rpf", "дигл", "deagle", "desert eagle", ".50"),
            W("WEAPON_SNSPISTOL", "w_pi_sns_pistol", "SNS Pistol", "Карманный пистолет", "pistol", "dlcpacks/mpbeach/dlc.rpf", "карманный", "снс", "sns"),
            W("WEAPON_SNSPISTOL_MK2", "w_pi_sns_pistolmk2", "SNS Pistol Mk II", "Карманный пистолет Mk II", "pistol", "dlcpacks/mpchristmas2017/dlc.rpf", "снс мк2"),
            W("WEAPON_HEAVYPISTOL", "w_pi_heavypistol", "Heavy Pistol", "Тяжёлый пистолет", "pistol", "dlcpacks/mpbusiness/dlc.rpf", "тяжелый пистолет", "1911", "кольт"),
            W("WEAPON_VINTAGEPISTOL", "w_pi_vintage_pistol", "Vintage Pistol", "Винтажный пистолет", "pistol", "dlcpacks/mphipster/dlc.rpf", "винтажный", "fn1922"),
            W("WEAPON_FLAREGUN", "w_pi_flaregun", "Flare Gun", "Сигнальный пистолет", "pistol", "dlcpacks/mpheist/dlc.rpf", "сигналка", "ракетница"),
            W("WEAPON_MARKSMANPISTOL", "w_pi_singleshot", "Marksman Pistol", "Пистолет-мушкет", "pistol", "dlcpacks/mpluxe2/dlc.rpf", "марксман пистолет"),
            W("WEAPON_REVOLVER", "w_pi_revolver", "Heavy Revolver", "Тяжёлый револьвер", "pistol", "dlcpacks/mpapartment/dlc.rpf", "револьвер", "магнум", "magnum"),
            W("WEAPON_REVOLVER_MK2", "w_pi_revolvermk2", "Heavy Revolver Mk II", "Тяжёлый револьвер Mk II", "pistol", "dlcpacks/mpchristmas2017/dlc.rpf", "револьвер мк2"),
            W("WEAPON_DOUBLEACTION", "w_pi_wep1_gun", "Double-Action Revolver", "Револьвер двойного действия", "pistol", "dlcpacks/mpchristmas2017/dlc.rpf", "золотой револьвер", "rdr"),
            W("WEAPON_RAYPISTOL", "w_pi_raygun", "Up-n-Atomizer", "Атомизатор", "pistol", "dlcpacks/mpchristmas2018/dlc.rpf", "атомизатор", "бластер", "raygun"),
            W("WEAPON_CERAMICPISTOL", "w_pi_ceramic_pistol", "Ceramic Pistol", "Керамический пистолет", "pistol", "dlcpacks/mpheist3/dlc.rpf", "керамический"),
            W("WEAPON_NAVYREVOLVER", "w_pi_wep2_gun", "Navy Revolver", "Флотский револьвер", "pistol", "dlcpacks/mpheist3/dlc.rpf", "флотский револьвер", "navy"),
            W("WEAPON_GADGETPISTOL", "w_pi_singleshoth4", "Perico Pistol", "Пистолет Перико", "pistol", "update/update.rpf/dlc_patch/mpheist4/x64/models/cdimages/weapons.rpf", "перико", "кайо", "cayo"),
            W("WEAPON_PISTOLXM3", "w_pi_pistol_xm3", "WM 29 Pistol", "Пистолет WM 29", "pistol", "dlcpacks/mpchristmas3/dlc.rpf", "wm29", "p7"),

            // ===== SMGs =====
            W("WEAPON_MICROSMG", "w_sb_microsmg", "Micro SMG", "Микро-ПП", "smg", "x64e.rpf\\models\\cdimages\\weapons.rpf (update\\update.rpf may override)", "узи", "uzi", "микро пп", "micro smg"),
            W("WEAPON_SMG", "w_sb_smg", "SMG", "ПП", "smg", "x64e.rpf\\models\\cdimages\\weapons.rpf (update\\update.rpf may override)", "мп5", "mp5", "смг", "пп"),
            W("WEAPON_SMG_MK2", "w_sb_smgmk2", "SMG Mk II", "ПП Mk II", "smg", "dlcpacks/mpgunrunning/dlc.rpf", "мп5 мк2", "смг мк2", "mpx"),
            W("WEAPON_ASSAULTSMG", "w_sb_assaultsmg", "Assault SMG", "Штурмовой ПП", "smg", "x64e.rpf\\models\\cdimages\\weapons.rpf (update\\update.rpf may override)", "p90", "п90", "штурмовой пп"),
            W("WEAPON_COMBATPDW", "w_sb_pdw", "Combat PDW", "Боевая ПП (PDW)", "smg", "dlcpacks/mpluxe/dlc.rpf", "пдв", "pdw", "mpx"),
            W("WEAPON_MACHINEPISTOL", "w_sb_compactsmg", "Machine Pistol", "Пистолет-пулемёт (TEC-9)", "smg", "dlcpacks/mplowrider/dlc.rpf", "тек9", "tec9", "tec-9"),
            W("WEAPON_MINISMG", "w_sb_minismg", "Mini SMG", "Мини-ПП (Скорпион)", "smg", "dlcpacks/mpbiker/dlc.rpf", "скорпион", "skorpion", "мини пп"),
            W("WEAPON_RAYCARBINE", "w_ar_srifle", "Unholy Hellbringer", "Лазерный автомат", "smg", "dlcpacks/mpchristmas2018/dlc.rpf", "хеллбрингер", "лазер"),
            W("WEAPON_TECPISTOL", "w_pi_pistolsmg_m31", "Tactical SMG", "Тактический ПП", "smg", "dlcpacks/mp2023_01/dlc.rpf", "тактический пп", "tactical smg"),

            // ===== SHOTGUNS =====
            W("WEAPON_PUMPSHOTGUN", "w_sg_pumpshotgun", "Pump Shotgun", "Помповый дробовик", "shotgun", "x64e.rpf\\models\\cdimages\\weapons.rpf (update\\update.rpf may override)", "помпа", "дробовик", "ремингтон", "mossberg"),
            W("WEAPON_PUMPSHOTGUN_MK2", "w_sg_pumpshotgunmk2", "Pump Shotgun Mk II", "Помповый дробовик Mk II", "shotgun", "dlcpacks/mpchristmas2017/dlc.rpf", "помпа мк2"),
            W("WEAPON_SAWNOFFSHOTGUN", "w_sg_sawnoff", "Sawed-Off Shotgun", "Обрез", "shotgun", "x64e.rpf\\models\\cdimages\\weapons.rpf (update\\update.rpf may override)", "обрез", "sawed off"),
            W("WEAPON_ASSAULTSHOTGUN", "w_sg_assaultshotgun", "Assault Shotgun", "Штурмовой дробовик", "shotgun", "x64e.rpf\\models\\cdimages\\weapons.rpf (update\\update.rpf may override)", "штурмовой дробовик", "uts15"),
            W("WEAPON_BULLPUPSHOTGUN", "w_sg_bullpupshotgun", "Bullpup Shotgun", "Дробовик Булл-пап", "shotgun", "x64e.rpf\\models\\cdimages\\weapons.rpf (update\\update.rpf may override)", "буллпап дробовик", "ksg"),
            W("WEAPON_MUSKET", "w_ar_musket", "Musket", "Мушкет", "shotgun", "dlcpacks/mpindependence/dlc.rpf", "мушкет"),
            W("WEAPON_HEAVYSHOTGUN", "w_sg_heavyshotgun", "Heavy Shotgun", "Тяжёлый дробовик (Сайга)", "shotgun", "dlcpacks/mplts/dlc.rpf", "сайга", "saiga", "тяжелый дробовик"),
            W("WEAPON_DBSHOTGUN", "w_sg_doublebarrel", "Double Barrel Shotgun", "Двустволка", "shotgun", "dlcpacks/mplowrider2/dlc.rpf", "двустволка", "двухстволка"),
            W("WEAPON_AUTOSHOTGUN", "w_sg_sweeper", "Sweeper Shotgun", "Автоматический дробовик", "shotgun", "dlcpacks/mpbiker/dlc.rpf", "свипер", "барабанный дробовик"),
            W("WEAPON_COMBATSHOTGUN", "w_sg_pumpshotgunh4", "Combat Shotgun", "Боевой дробовик (SPAS-12)", "shotgun", "update/update.rpf/dlc_patch/mpheist4/x64/models/cdimages/weapons.rpf", "спас", "spas12", "spas-12"),

            // ===== ASSAULT RIFLES =====
            W("WEAPON_ASSAULTRIFLE", "w_ar_assaultrifle", "Assault Rifle", "Штурмовая винтовка (АК-47)", "assault_rifle", "x64e.rpf\\models\\cdimages\\weapons.rpf (update\\update.rpf may override)", "калаш", "ак", "ак47", "ак-47", "ak", "ak47", "ak-47"),
            W("WEAPON_ASSAULTRIFLE_MK2", "w_ar_assaultriflemk2", "Assault Rifle Mk II", "Штурмовая винтовка Mk II", "assault_rifle", "dlcpacks/mpgunrunning/dlc.rpf", "калаш мк2", "ак мк2", "ak mk2"),
            W("WEAPON_CARBINERIFLE", "w_ar_carbinerifle", "Carbine Rifle", "Карабин (М4)", "assault_rifle", "x64e.rpf\\models\\cdimages\\weapons.rpf (update\\update.rpf may override)", "карабин", "м4", "м4а1", "m4", "m4a1", "ar15", "эмка"),
            W("WEAPON_CARBINERIFLE_MK2", "w_ar_carbineriflemk2", "Carbine Rifle Mk II", "Карабин Mk II", "assault_rifle", "dlcpacks/mpgunrunning/dlc.rpf", "карабин мк2", "м4 мк2", "m4 mk2"),
            W("WEAPON_ADVANCEDRIFLE", "w_ar_advancedrifle", "Advanced Rifle", "Улучшенная винтовка (TAR-21)", "assault_rifle", "x64e.rpf\\models\\cdimages\\weapons.rpf (update\\update.rpf may override)", "тавор", "tar21", "улучшенная"),
            W("WEAPON_SPECIALCARBINE", "w_ar_specialcarbine", "Special Carbine", "Особый карабин (G36C)", "assault_rifle", "dlcpacks/mpbusiness/dlc.rpf", "g36", "g36c", "особый карабин"),
            W("WEAPON_SPECIALCARBINE_MK2", "w_ar_specialcarbinemk2", "Special Carbine Mk II", "Особый карабин Mk II", "assault_rifle", "dlcpacks/mpchristmas2017/dlc.rpf", "g36 мк2", "особый карабин мк2"),
            W("WEAPON_BULLPUPRIFLE", "w_ar_bullpuprifle", "Bullpup Rifle", "Винтовка Булл-пап", "assault_rifle", "dlcpacks/mpbusiness2/dlc.rpf", "буллпап", "qbz", "famas"),
            W("WEAPON_BULLPUPRIFLE_MK2", "w_ar_bullpupriflemk2", "Bullpup Rifle Mk II", "Винтовка Булл-пап Mk II", "assault_rifle", "dlcpacks/mpchristmas2017/dlc.rpf", "буллпап мк2"),
            W("WEAPON_COMPACTRIFLE", "w_ar_assaultrifle_smg", "Compact Rifle", "Компактная винтовка (АКСУ)", "assault_rifle", "dlcpacks/mplowrider2/dlc.rpf", "аксу", "ксюха", "draco", "компактный калаш"),
            W("WEAPON_MILITARYRIFLE", "w_ar_bullpuprifleh4", "Military Rifle", "Военная винтовка (AUG)", "assault_rifle", "update/update.rpf/dlc_patch/mpheist4/x64/models/cdimages/weapons.rpf", "ауг", "aug", "военная винтовка"),
            W("WEAPON_HEAVYRIFLE", "w_ar_heavyrifleh", "Heavy Rifle", "Тяжёлая винтовка (SCAR)", "assault_rifle", "update/update.rpf/dlc_patch/mpsecurity/x64/models/cdimages/weapons.rpf", "скар", "scar", "тяжелая винтовка"),
            W("WEAPON_TACTICALRIFLE", "w_ar_carbinerifle_reh", "Service Carbine", "Табельный карабин (M16)", "assault_rifle", "dlcpacks/mpsum2/dlc.rpf", "м16", "m16", "табельный карабин"),
            W("WEAPON_BATTLERIFLE", "w_sl_battlerifle_m32", "Battle Rifle", "Боевая винтовка (FN FAL)", "assault_rifle", "dlcpacks/mp2023_02/dlc.rpf", "фал", "fal", "боевая винтовка"),

            // ===== LIGHT MACHINE GUNS =====
            W("WEAPON_MG", "w_mg_mg", "MG", "Пулемёт (ПКМ)", "lmg", "x64e.rpf\\models\\cdimages\\weapons.rpf (update\\update.rpf may override)", "пулемет", "пкм", "pkm", "mg"),
            W("WEAPON_COMBATMG", "w_mg_combatmg", "Combat MG", "Боевой пулемёт (M249)", "lmg", "x64e.rpf\\models\\cdimages\\weapons.rpf (update\\update.rpf may override)", "боевой пулемет", "m249", "m60"),
            W("WEAPON_COMBATMG_MK2", "w_mg_combatmgmk2", "Combat MG Mk II", "Боевой пулемёт Mk II", "lmg", "dlcpacks/mpgunrunning/dlc.rpf", "боевой пулемет мк2"),
            W("WEAPON_GUSENBERG", "w_sb_gusenberg", "Gusenberg Sweeper", "Томми-ган (Гузенберг)", "lmg", "dlcpacks/mpvalentines/dlc.rpf", "томми", "томпсон", "tommy", "гузенберг"),

            // ===== SNIPER RIFLES =====
            W("WEAPON_SNIPERRIFLE", "w_sr_sniperrifle", "Sniper Rifle", "Снайперская винтовка", "sniper", "x64e.rpf\\models\\cdimages\\weapons.rpf (update\\update.rpf may override)", "снайпа", "снайперка", "awp", "авп"),
            W("WEAPON_HEAVYSNIPER", "w_sr_heavysniper", "Heavy Sniper", "Тяжёлая снайперская винтовка (Barrett)", "sniper", "x64e.rpf\\models\\cdimages\\weapons.rpf (update\\update.rpf may override)", "тяжелая снайпа", "барретт", "barrett", "хеви снайпа"),
            W("WEAPON_HEAVYSNIPER_MK2", "w_sr_heavysnipermk2", "Heavy Sniper Mk II", "Тяжёлая снайперка Mk II", "sniper", "dlcpacks/mpgunrunning/dlc.rpf", "хеви снайпа мк2", "снайпа мк2"),
            W("WEAPON_MARKSMANRIFLE", "w_sr_marksmanrifle", "Marksman Rifle", "Марксманская винтовка", "sniper", "dlcpacks/mplts/dlc.rpf", "марксманка", "марксман", "m14"),
            W("WEAPON_MARKSMANRIFLE_MK2", "w_sr_marksmanriflemk2", "Marksman Rifle Mk II", "Марксманская винтовка Mk II", "sniper", "dlcpacks/mpchristmas2017/dlc.rpf", "марксманка мк2"),
            W("WEAPON_PRECISIONRIFLE", "w_sr_precisionrifle_reh", "Precision Rifle", "Высокоточная винтовка", "sniper", "dlcpacks/mpsum2/dlc.rpf", "высокоточная", "remington 700"),

            // ===== HEAVY WEAPONS =====
            W("WEAPON_RPG", "w_lr_rpg", "RPG", "РПГ", "heavy", "x64e.rpf\\models\\cdimages\\weapons.rpf (update\\update.rpf may override)", "рпг", "базука", "гранатомет"),
            W("WEAPON_GRENADELAUNCHER", "w_lr_grenadelauncher", "Grenade Launcher", "Гранатомёт", "heavy", "x64e.rpf\\models\\cdimages\\weapons.rpf (update\\update.rpf may override)", "гранатомет", "подствольник"),
            W("WEAPON_MINIGUN", "w_mg_minigun", "Minigun", "Миниган", "heavy", "x64e.rpf\\models\\cdimages\\weapons.rpf (update\\update.rpf may override)", "миниган", "гатлинг"),
            W("WEAPON_FIREWORK", "w_lr_firework", "Firework Launcher", "Фейерверк-пушка", "heavy", "dlcpacks/mpindependence/dlc.rpf", "фейерверк", "салют"),
            W("WEAPON_RAILGUN", "w_ar_railgun", "Railgun", "Рельсотрон", "heavy", "x64w.rpf/dlcpacks/spupgrade/dlc.rpf/x64/models/cdimages/weapons.rpf", "рельса", "рельсотрон"),
            W("WEAPON_RAILGUNXM3", "w_ar_railgun_xm3", "Railgun (Online XM3)", "Рельсотрон XM3", "heavy", "dlcpacks/mpchristmas3/dlc.rpf", "рельса онлайн", "рельсотрон мк2"),
            W("WEAPON_HOMINGLAUNCHER", "w_lr_homing", "Homing Launcher", "ПЗРК (Стингер)", "heavy", "dlcpacks/mpchristmas2/dlc.rpf", "стингер", "пзрк", "хоминг"),
            W("WEAPON_COMPACTLAUNCHER", "w_lr_compactgl", "Compact Grenade Launcher", "Компактный гранатомёт", "heavy", "dlcpacks/mpbiker/dlc.rpf", "компактный гранатомет", "m79"),
            W("WEAPON_RAYMINIGUN", "w_mg_sminigun", "Widowmaker", "Лазерный миниган (Вдоводел)", "heavy", "dlcpacks/mpchristmas2018/dlc.rpf", "вдоводел", "лазерный миниган"),
            W("WEAPON_EMPLAUNCHER", "w_lr_compactml", "Compact EMP Launcher", "ЭМИ-гранатомёт", "heavy", "update/update.rpf/dlc_patch/mpsecurity/x64/models/cdimages/weapons.rpf", "эми", "emp"),

            // ===== THROWABLES =====
            W("WEAPON_GRENADE", "w_ex_grenadefrag", "Grenade", "Граната", "throwable", "x64e.rpf\\models\\cdimages\\weapons.rpf (update\\update.rpf may override)", "граната", "хаешка"),
            W("WEAPON_BZGAS", "w_ex_grenadesmoke", "BZ Gas", "Слезоточивый газ", "throwable", "x64e.rpf\\models\\cdimages\\weapons.rpf (update\\update.rpf may override)", "газ", "дым"),
            W("WEAPON_MOLOTOV", "w_ex_molotov", "Molotov", "Коктейль Молотова", "throwable", "x64e.rpf\\models\\cdimages\\weapons.rpf (update\\update.rpf may override)", "молотов", "молик"),
            W("WEAPON_STICKYBOMB", "w_ex_pe", "Sticky Bomb", "Бомба-липучка (C4)", "throwable", "x64e.rpf\\models\\cdimages\\weapons.rpf (update\\update.rpf may override)", "липучка", "с4", "c4"),
            W("WEAPON_PROXMINE", "w_ex_apmine", "Proximity Mine", "Мина-ловушка", "throwable", "dlcpacks/mpchristmas2/dlc.rpf", "мина"),
            W("WEAPON_PIPEBOMB", "w_ex_pipebomb", "Pipe Bomb", "Самодельная бомба", "throwable", "dlcpacks/mpbiker/dlc.rpf", "трубчатая бомба"),
            W("WEAPON_SMOKEGRENADE", "w_ex_grenadesmoke", "Tear Gas", "Дымовая граната", "throwable", "x64e.rpf\\models\\cdimages\\weapons.rpf (update\\update.rpf may override)", "дымовуха", "смок"),

            // ===== MELEE =====
            W("WEAPON_KNIFE", "w_me_knife_01", "Knife", "Нож", "melee", "x64e.rpf\\models\\cdimages\\weapons.rpf (update\\update.rpf may override)", "нож", "ножик"),
            W("WEAPON_NIGHTSTICK", "w_me_nightstick", "Nightstick", "Полицейская дубинка", "melee", "x64e.rpf\\models\\cdimages\\weapons.rpf (update\\update.rpf may override)", "дубинка"),
            W("WEAPON_HAMMER", "w_me_hammer", "Hammer", "Молоток", "melee", "x64e.rpf\\models\\cdimages\\weapons.rpf (update\\update.rpf may override)", "молоток"),
            W("WEAPON_BAT", "w_me_bat", "Baseball Bat", "Бейсбольная бита", "melee", "x64e.rpf\\models\\cdimages\\weapons.rpf (update\\update.rpf may override)", "бита"),
            W("WEAPON_CROWBAR", "w_me_crowbar", "Crowbar", "Лом (Монтировка)", "melee", "x64e.rpf\\models\\cdimages\\weapons.rpf (update\\update.rpf may override)", "лом", "монтировка"),
            W("WEAPON_GOLFCLUB", "w_me_gclub", "Golf Club", "Клюшка для гольфа", "melee", "x64e.rpf\\models\\cdimages\\weapons.rpf (update\\update.rpf may override)", "клюшка"),
            W("WEAPON_BOTTLE", "w_me_bottle", "Broken Bottle", "Розочка (бутылка)", "melee", "dlcpacks/mpbeach/dlc.rpf", "бутылка", "розочка"),
            W("WEAPON_DAGGER", "w_me_dagger", "Antique Cavalry Dagger", "Кинжал", "melee", "dlcpacks/mphipster/dlc.rpf", "кинжал"),
            W("WEAPON_HATCHET", "w_me_hatchet", "Hatchet", "Топорик", "melee", "x64w.rpf/dlcpacks/spupgrade/dlc.rpf/x64/models/cdimages/weapons.rpf", "топор", "топорик"),
            W("WEAPON_KNUCKLE", "w_me_knuckle", "Brass Knuckles", "Кастет", "melee", "dlcpacks/mpluxe2/dlc.rpf", "кастет"),
            W("WEAPON_MACHETE", "w_me_machette_lr", "Machete", "Мачете", "melee", "dlcpacks/mplowrider/dlc.rpf", "мачете"),
            W("WEAPON_FLASHLIGHT", "w_me_flashlight", "Flashlight", "Фонарик", "melee", "dlcpacks/mphalloween/dlc.rpf", "фонарик"),
            W("WEAPON_SWITCHBLADE", "w_me_switchblade", "Switchblade", "Выкидной нож", "melee", "dlcpacks/mpapartment/dlc.rpf", "выкидуха", "выкидной"),
            W("WEAPON_BATTLEAXE", "w_me_battleaxe", "Battle Axe", "Боевой топор", "melee", "dlcpacks/mpbiker/dlc.rpf", "боевой топор"),
            W("WEAPON_WRENCH", "w_me_wrench", "Pipe Wrench", "Газовый ключ", "melee", "dlcpacks/mpbiker/dlc.rpf", "ключ", "разводной"),
            W("WEAPON_STONE_HATCHET", "w_me_stonehatchet", "Stone Hatchet", "Каменный топор", "melee", "update/update.rpf/dlc_patch/mpbattle/x64/models/cdimages/weapons.rpf", "каменный топор"),
            W("WEAPON_CANDYCANE", "w_me_candy_xm3", "Candy Cane", "Леденец", "melee", "dlcpacks/mpchristmas3/dlc.rpf", "леденец"),
            W("WEAPON_STUNROD", "w_me_rod_m41", "The Shocker", "Электродубинка", "melee", "dlcpacks/mp2024_01/dlc.rpf", "электродубинка")
        };

        public static IReadOnlyList<string> Categories { get; } = new[]
        {
            "pistol", "smg", "shotgun", "assault_rifle", "lmg", "sniper", "heavy", "throwable", "melee"
        };

        public static IReadOnlyList<GtaWeaponEntryDto> Search(string query = null, string category = null)
        {
            IEnumerable<GtaWeaponEntryDto> items = AllWeapons;

            if (!string.IsNullOrWhiteSpace(category))
            {
                var cat = category.Trim().ToLowerInvariant();
                items = items.Where(w => string.Equals(w.Category, cat, StringComparison.OrdinalIgnoreCase));
            }

            if (!string.IsNullOrWhiteSpace(query))
            {
                var q = query.Trim();
                items = items.Where(w =>
                    w.WeaponId.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                    w.ModelName.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                    w.DisplayName.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                    w.RussianName.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                    w.Aliases.Any(a => a.Contains(q, StringComparison.OrdinalIgnoreCase)));
            }

            return items.ToList();
        }
    }
}
