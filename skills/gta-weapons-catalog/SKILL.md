---
name: gta-weapons-catalog
description: Полный справочник оружия GTA V (кодовые имена WEAPON_*, имена моделей w_*, файлы .ydr/.ytd, архивы) и пайплайн создания скинов оружия через RPF Walker MCP + Blender MCP. Используй, когда пользователь называет оружие (включая сленг: калаш, м4, дигл, узи, хеви снайпа и т.д.) или просит сделать скин/текстуру для оружия GTA V.
---

# GTA V Weapons Catalog & Weapon Reskin Skill

## Когда применять
- Пользователь называет оружие GTA V по-русски, по-английски или на сленге («калаш», «м4», «дигл», «узи», «помпа», «тяжёлая снайпа») и нужно найти его реальные файлы в `.rpf`.
- Пользователь присылает идею или картинку/текстуру и хочет натянуть её на оружие через **RPF Walker MCP + Blender MCP**.

> **Динамический поиск через MCP:** в `RPF Walker.exe` встроен инструмент `gta_list_weapons(query, category)` и ресурс `rpfwalker://catalog/weapons`. Вызывай `gta_list_weapons` для быстрого поиска по любому названию или фильтруй по категории (`pistol`, `smg`, `shotgun`, `assault_rifle`, `lmg`, `sniper`, `heavy`, `throwable`, `melee`).

---

## Полная таблица оружия GTA V (Weapon ID → Model Name)

### Штурмовые винтовки (`assault_rifle`)
| Название | Weapon ID | Имя модели (`.ydr` / `.ytd`) | Архив / DLC |
|---|---|---|---|
| АК-47 (Калаш / Assault Rifle) | `WEAPON_ASSAULTRIFLE` | `w_ar_assaultrifle` | `x64w.rpf` |
| АК-47 Mk II | `WEAPON_ASSAULTRIFLE_MK2` | `w_ar_assaultriflemk2` | `dlcpacks/mpgunrunning` |
| Карабин (М4 / Carbine Rifle) | `WEAPON_CARBINERIFLE` | `w_ar_carbinerifle` | `x64w.rpf` |
| Карабин Mk II | `WEAPON_CARBINERIFLE_MK2` | `w_ar_carbineriflemk2` | `dlcpacks/mpgunrunning` |
| Улучшенная винтовка (TAR-21) | `WEAPON_ADVANCEDRIFLE` | `w_ar_advancedrifle` | `x64w.rpf` |
| Особый карабин (G36C) | `WEAPON_SPECIALCARBINE` | `w_ar_specialcarbine` | `dlcpacks/mpbusiness` |
| Особый карабин Mk II | `WEAPON_SPECIALCARBINE_MK2` | `w_ar_specialcarbinemk2` | `dlcpacks/mpchristmas2017` |
| Винтовка Булл-пап | `WEAPON_BULLPUPRIFLE` | `w_ar_bullpuprifle` | `dlcpacks/mpbusiness2` |
| Винтовка Булл-пап Mk II | `WEAPON_BULLPUPRIFLE_MK2` | `w_ar_bullpupriflemk2` | `dlcpacks/mpchristmas2017` |
| Компактная винтовка (АКСУ) | `WEAPON_COMPACTRIFLE` | `w_ar_assaultrifle_smg` | `dlcpacks/mplowrider2` |
| Военная винтовка (AUG) | `WEAPON_MILITARYRIFLE` | `w_ar_bullpuprifleh4` | `dlcpacks/mpheist4` |
| Тяжёлая винтовка (SCAR) | `WEAPON_HEAVYRIFLE` | `w_ar_heavyrifleh` | `dlcpacks/mpsecurity` |
| Табельный карабин (M16) | `WEAPON_TACTICALRIFLE` | `w_ar_carbinerifle_reh` | `dlcpacks/mpsum2` |
| Боевая винтовка (FN FAL) | `WEAPON_BATTLERIFLE` | `w_ar_battlerifle_m32` | `dlcpacks/mp2023_02` |

### Пистолеты (`pistol`)
| Название | Weapon ID | Имя модели (`.ydr` / `.ytd`) | Архив / DLC |
|---|---|---|---|
| Пистолет (Beretta 92) | `WEAPON_PISTOL` | `w_pi_pistol` | `x64w.rpf` |
| Пистолет Mk II | `WEAPON_PISTOL_MK2` | `w_pi_pistolmk2` | `dlcpacks/mpgunrunning` |
| Боевой пистолет (Glock / P2000) | `WEAPON_COMBATPISTOL` | `w_pi_combatpistol` | `x64w.rpf` |
| Бронебойный пистолет (AP Pistol) | `WEAPON_APPISTOL` | `w_pi_appistol` | `x64w.rpf` |
| Электрошокер (Тазер) | `WEAPON_STUNGUN` | `w_pi_stungun` | `x64w.rpf` |
| Пистолет .50 (Дигл / Deagle) | `WEAPON_PISTOL50` | `w_pi_pistol50` | `dlcpacks/mpbusiness` |
| Карманный пистолет (SNS) | `WEAPON_SNSPISTOL` | `w_pi_sns_pistol` | `dlcpacks/mpbeach` |
| Карманный пистолет Mk II | `WEAPON_SNSPISTOL_MK2` | `w_pi_sns_pistolmk2` | `dlcpacks/mpchristmas2017` |
| Тяжёлый пистолет (1911) | `WEAPON_HEAVYPISTOL` | `w_pi_heavypistol` | `dlcpacks/mpbusiness` |
| Винтажный пистолет | `WEAPON_VINTAGEPISTOL` | `w_pi_vintage_pistol` | `dlcpacks/mphipster` |
| Сигнальный пистолет | `WEAPON_FLAREGUN` | `w_pi_flaregun` | `dlcpacks/mpheist` |
| Пистолет-мушкет (Marksman) | `WEAPON_MARKSMANPISTOL` | `w_pi_singleshot` | `dlcpacks/mpluxe2` |
| Тяжёлый револьвер | `WEAPON_REVOLVER` | `w_pi_revolver` | `dlcpacks/mpapartment` |
| Тяжёлый револьвер Mk II | `WEAPON_REVOLVER_MK2` | `w_pi_revolvermk2` | `dlcpacks/mpchristmas2017` |
| Револьвер двойного действия | `WEAPON_DOUBLEACTION` | `w_pi_wep1_gun` | `dlcpacks/mpchristmas2017` |
| Атомизатор (Up-n-Atomizer) | `WEAPON_RAYPISTOL` | `w_pi_raygun` | `dlcpacks/mpchristmas2018` |
| Керамический пистолет | `WEAPON_CERAMICPISTOL` | `w_pi_ceramic_pistol` | `dlcpacks/mpheist3` |
| Флотский револьвер (Navy) | `WEAPON_NAVYREVOLVER` | `w_pi_wep2_gun` | `dlcpacks/mpheist3` |
| Пистолет Перико | `WEAPON_GADGETPISTOL` | `w_pi_singleshot_cayo` | `dlcpacks/mpheist4` |
| WM 29 Pistol | `WEAPON_PISTOLXM3` | `w_pi_pistol_xm3` | `dlcpacks/mpchristmas3` |

### Пистолеты-пулемёты (`smg`)
| Название | Weapon ID | Имя модели (`.ydr` / `.ytd`) | Архив / DLC |
|---|---|---|---|
| Микро-ПП (Узи / Micro SMG) | `WEAPON_MICROSMG` | `w_sb_microsmg` | `x64w.rpf` |
| ПП (MP5 / SMG) | `WEAPON_SMG` | `w_sb_smg` | `x64w.rpf` |
| ПП Mk II | `WEAPON_SMG_MK2` | `w_sb_smgmk2` | `dlcpacks/mpgunrunning` |
| Штурмовой ПП (P90) | `WEAPON_ASSAULTSMG` | `w_sb_assaultsmg` | `x64w.rpf` |
| Боевая ПП (PDW) | `WEAPON_COMBATPDW` | `w_sb_pdw` | `dlcpacks/mpluxe` |
| Пистолет-пулемёт (TEC-9) | `WEAPON_MACHINEPISTOL` | `w_sb_compactsmg` | `dlcpacks/mplowrider` |
| Мини-ПП (Скорпион) | `WEAPON_MINISMG` | `w_sb_minismg` | `dlcpacks/mpbiker` |
| Лазерный автомат (Hellbringer) | `WEAPON_RAYCARBINE` | `w_ar_srifle` | `dlcpacks/mpchristmas2018` |
| Тактический ПП | `WEAPON_TECPISTOL` | `w_pi_pistol_2023_1` | `dlcpacks/mp2023_01` |

### Дробовики (`shotgun`)
| Название | Weapon ID | Имя модели (`.ydr` / `.ytd`) | Архив / DLC |
|---|---|---|---|
| Помповый дробовик | `WEAPON_PUMPSHOTGUN` | `w_sg_pumpshotgun` | `x64w.rpf` |
| Помповый дробовик Mk II | `WEAPON_PUMPSHOTGUN_MK2` | `w_sg_pumpshotgunmk2` | `dlcpacks/mpchristmas2017` |
| Обрез | `WEAPON_SAWNOFFSHOTGUN` | `w_sg_sawnoff` | `x64w.rpf` |
| Штурмовой дробовик | `WEAPON_ASSAULTSHOTGUN` | `w_sg_assaultshotgun` | `x64w.rpf` |
| Дробовик Булл-пап | `WEAPON_BULLPUPSHOTGUN` | `w_sg_bullpupshotgun` | `x64w.rpf` |
| Мушкет | `WEAPON_MUSKET` | `w_ar_musket` | `dlcpacks/mpindependence` |
| Тяжёлый дробовик (Сайга) | `WEAPON_HEAVYSHOTGUN` | `w_sg_heavyshotgun` | `dlcpacks/mplts` |
| Двустволка | `WEAPON_DBSHOTGUN` | `w_sg_doublebarrel` | `dlcpacks/mplowrider2` |
| Автоматический дробовик (Sweeper) | `WEAPON_AUTOSHOTGUN` | `w_sg_sweeper` | `dlcpacks/mpbiker` |
| Боевой дробовик (SPAS-12) | `WEAPON_COMBATSHOTGUN` | `w_sg_pumpshotgunh4` | `dlcpacks/mpheist4` |

### Пулемёты (`lmg`)
| Название | Weapon ID | Имя модели (`.ydr` / `.ytd`) | Архив / DLC |
|---|---|---|---|
| Пулемёт (ПКМ / MG) | `WEAPON_MG` | `w_mg_mg` | `x64w.rpf` |
| Боевой пулемёт (M249) | `WEAPON_COMBATMG` | `w_mg_combatmg` | `x64w.rpf` |
| Боевой пулемёт Mk II | `WEAPON_COMBATMG_MK2` | `w_mg_combatmgmk2` | `dlcpacks/mpgunrunning` |
| Томми-ган (Гузенберг) | `WEAPON_GUSENBERG` | `w_sb_gusenberg` | `dlcpacks/mpvalentines` |

### Снайперские винтовки (`sniper`)
| Название | Weapon ID | Имя модели (`.ydr` / `.ytd`) | Архив / DLC |
|---|---|---|---|
| Снайперская винтовка | `WEAPON_SNIPERRIFLE` | `w_sr_sniperrifle` | `x64w.rpf` |
| Тяжёлая снайперка (Barrett) | `WEAPON_HEAVYSNIPER` | `w_sr_heavysniper` | `x64w.rpf` |
| Тяжёлая снайперка Mk II | `WEAPON_HEAVYSNIPER_MK2` | `w_sr_heavysnipermk2` | `dlcpacks/mpgunrunning` |
| Марксманская винтовка | `WEAPON_MARKSMANRIFLE` | `w_sr_marksmanrifle` | `dlcpacks/mplts` |
| Марксманская винтовка Mk II | `WEAPON_MARKSMANRIFLE_MK2` | `w_sr_marksmanriflemk2` | `dlcpacks/mpchristmas2017` |
| Высокоточная винтовка | `WEAPON_PRECISIONRIFLE` | `w_sr_precisionrifle_reh` | `dlcpacks/mpsum2` |

### Тяжёлое оружие (`heavy`)
| Название | Weapon ID | Имя модели (`.ydr` / `.ytd`) | Архив / DLC |
|---|---|---|---|
| РПГ | `WEAPON_RPG` | `w_lr_rpg` | `x64w.rpf` |
| Гранатомёт | `WEAPON_GRENADELAUNCHER` | `w_lr_grenadelauncher` | `x64w.rpf` |
| Миниган | `WEAPON_MINIGUN` | `w_mg_minigun` | `x64w.rpf` |
| Фейерверк-пушка | `WEAPON_FIREWORK` | `w_lr_firework` | `dlcpacks/mpindependence` |
| Рельсотрон (Railgun) | `WEAPON_RAILGUN` | `w_ar_railgun` | `x64w.rpf` |
| Рельсотрон XM3 | `WEAPON_RAILGUNXM3` | `w_ar_railgun_xm3` | `dlcpacks/mpchristmas3` |
| ПЗРК (Стингер) | `WEAPON_HOMINGLAUNCHER` | `w_lr_homing` | `dlcpacks/mpchristmas2` |
| Компактный гранатомёт | `WEAPON_COMPACTLAUNCHER` | `w_lr_compactml` | `dlcpacks/mpbiker` |
| Лазерный миниган (Вдоводел) | `WEAPON_RAYMINIGUN` | `w_mg_sminigun` | `dlcpacks/mpchristmas2018` |
| ЭМИ-гранатомёт | `WEAPON_EMPLAUNCHER` | `w_lr_compactml_h` | `dlcpacks/mpsecurity` |

### Метательное и ближний бой (`throwable`, `melee`)
| Название | Weapon ID | Имя модели (`.ydr` / `.ytd`) |
|---|---|---|
| Граната / Липучка C4 / Молотов | `WEAPON_GRENADE` / `WEAPON_STICKYBOMB` / `WEAPON_MOLOTOV` | `w_ex_grenadefrag` / `w_ex_pe` / `w_ex_molotov` |
| Нож / Выкидной нож / Мачете | `WEAPON_KNIFE` / `WEAPON_SWITCHBLADE` / `WEAPON_MACHETE` | `w_me_knife_01` / `w_me_switchblade` / `w_me_machete_lr` |
| Бита / Кастет / Лом / Топор | `WEAPON_BAT` / `WEAPON_KNUCKLE` / `WEAPON_CROWBAR` / `WEAPON_HATCHET` | `w_me_bat` / `w_me_knuckle` / `w_me_crowbar` / `w_me_hatchet` |

---

## Пайплайн: скин на оружие через RPF Walker + Blender MCP

1. **Определи кодовое имя** по таблице выше или через `gta_list_weapons(query: "...")` → получи `<model>` (например `w_ar_carbinerifle`).
2. **Найди файлы в открытом `.rpf`** через `rpf_search_files(query: "<model>")` → найдутся `<model>.ydr`, `<model>_hi.ydr` и `<model>.ytd`.
3. **Выгрузи для Blender** через `model_export_for_blender` (сначала `.ydr`, затем `.ytd` в ту же рабочую папку).
4. **Наложи текстуру в Blender** (`blender-mcp` / Sollumz):
   - Импортируй модель и оригинальный диффуз (`.dds`).
   - **Видимость в Blender:** в каждом вызове `execute_blender_code` обновляй статус-бар (`bpy.context.workspace.status_text_set("AI: <шаг>")`), включай отображение текстур (`space.shading.type = 'MATERIAL'`), вызывай `bpy.context.view_layer.update()`, центрируй камеру на объекте (`bpy.ops.view3d.view_selected()`) и перерисовывай вьюпорт (`bpy.ops.wm.redraw_timer(type='DRAW_WIN_SWAP', iterations=1)`), чтобы пользователь видел прогресс в реальном времени.
   - Наложи/запеки (bake) пользовательский арт на родную UV-развёртку оружия, **не трогая** карты нормалей (`_n`) и спекуляра (`_s`), если не нужен рельеф.
   - Сохрани обновлённую диффузную текстуру в `.dds` (DXT1/DXT5/BC7, размеры кратные 2^n).
5. **Скомпилируй и покажи в 3D Model Viewer**:
   - Вызови `model_import_from_xml` на `.ytd.xml` (и на `.ydr.xml`, если менялась геометрия/UV) с `preview_in_viewer: true`.
   - Проверь лимиты через `model_validate_gta_budget`.
6. **Упакуй в архив** только после подтверждения пользователя (`archive_create_change_plan` → `archive_apply_plan` с SHA-256 бэкапом) или выгрузи готовые `.ytd`/`.ydr` в папку `stream/` для FiveM.
