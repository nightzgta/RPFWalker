using CodeWalker.AI.Security;
using CodeWalker.AI.Services;
using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Enumeration;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace CodeWalker.AI.Mcp;

/// <summary>Embedded skill references provide search hints. Only an RPF scan produces verified paths.</summary>
internal static class GtaModCatalog
{
    private sealed record Hint(string Domain, string Pattern, string Label, string[] Aliases,
        string Example, string ArchiveHint);

    private sealed record Topic(string Id, string Title, string Extensions)
    {
        public string Uri => "rpfwalker://skills/" + Id;
        public string Folder => "gta-" + Id + "-catalog";
        // Relative links belong to the standalone skill. MCP clients use the catalog tool.
        public string Guide => Regex.Replace(ReadResource(Folder + "/SKILL.md"),
            @"\[([^\]]+)\]\(references/[^)]+\)", "$1 (`gta_catalog`)");
        public IReadOnlyList<Hint> Hints { get; } = LoadHints(Id);
    }

    private static readonly Topic[] Topics =
    {
        new("clothing", "Одежда и носимые аксессуары", "ydd,ytd,yld"),
        new("props", "Предметы мира и декор", "ydr,yft,ydd,ytd,ybn"),
        new("vehicles", "Транспорт и тюнинг", "yft,ytd,ydr,ybn,meta,ymt"),
        new("peds", "Персонажи, животные и татуировки", "yft,ydd,ytd,ymt,yld,meta,xml"),
        new("maps", "Карты, интерьеры и коллизии", "ymap,ytyp,ybn,ymf,ynd,ynv,ywr,yvr"),
        new("animations", "Анимации и походки", "ycd,yed,cut"),
        new("textures", "Текстуры и материалы", "ytd,ydr,ydd,yft,fxc"),
        new("audio", "Аудиобанки и связи", "awc,rel,nametable"),
        new("effects", "Частицы и визуальные эффекты", "ypt,dat,meta,xml,ytd"),
        new("environment", "Погода, вода и освещение", "xml,dat,meta,ytd"),
        new("interface", "HUD, миникарта и локализация", "gfx,gxt2,ytd,xml,dat"),
        new("packs", "DLC, метаданные и FiveM", "xml,meta,ymt,ymf,rpf,dat,rel"),
        new("weapons", "Модели и скины оружия", "ydr,ytd,meta")
    };

    private static string ReadResource(string path)
    {
        var assembly = typeof(GtaModCatalog).Assembly;
        var name = assembly.GetManifestResourceNames().Single(n => n.Replace('\\', '/') == "GtaSkills/" + path);
        using var reader = new StreamReader(assembly.GetManifestResourceStream(name));
        return reader.ReadToEnd();
    }

    private static IReadOnlyList<Hint> LoadHints(string id)
    {
        if (id == "weapons")
            return GtaWeaponCatalogService.AllWeapons.Select(w => new Hint(id, w.ModelName, w.RussianName,
                w.Aliases.Append(w.WeaponId).Append(w.DisplayName).ToArray(), w.YdrFile, w.ArchiveHint)).ToList();

        var rows = ReadResource($"gta-{id}-catalog/references/catalog.tsv").Split('\n', StringSplitOptions.RemoveEmptyEntries);
        return rows.Skip(1).Select(line =>
        {
            var fields = line.TrimEnd('\r').Split('\t');
            if (fields.Length != 5) throw new InvalidDataException($"Invalid catalog row in {id}: {line}");
            return new Hint(id, fields[0], fields[1], fields[2].Split('|'), fields[3], fields[4]);
        }).ToList();
    }

    private static Topic GetTopic(string domain) =>
        Topics.FirstOrDefault(t => t.Id.Equals(domain, StringComparison.OrdinalIgnoreCase))
        ?? throw new ArgumentException("Unknown catalog domain: " + domain);

    private static string Fold(string text) => text.Trim().ToLowerInvariant().Replace('ё', 'е');

    private static IEnumerable<string> Terms(Hint hint) =>
        hint.Aliases.Append(hint.Label).Append(hint.Pattern).Append(hint.Pattern.TrimEnd('*', '_'));

    private static object Index() => Topics.Select(t => new
    {
        domain = t.Id, title = t.Title, extensions = t.Extensions.Split(','), hints = t.Hints.Count, guide = t.Uri
    }).ToArray();

    public static void Register(McpServerEngine engine, RpfWorkspaceService workspace)
    {
        var domains = Topics.Select(t => t.Id).ToArray();
        engine.RegisterResource(new McpResourceDefinition
        {
            Uri = "rpfwalker://catalog/modding",
            Name = "GTA V Modding Catalog",
            Description = "Domains, extensions and skill URIs. Use gta_catalog for RU/EN lookup.",
            Reader = _ => Task.FromResult(Index())
        });
        foreach (var topic in Topics)
        {
            engine.RegisterResource(new McpResourceDefinition
            {
                Uri = topic.Uri, Name = topic.Title, MimeType = "text/markdown",
                Description = "RPF Walker · " + topic.Folder,
                Reader = _ => Task.FromResult<object>(topic.Guide)
            });
            engine.RegisterPrompt(new McpPromptDefinition
            {
                Name = "inspect_gtav_" + topic.Id, Title = topic.Title,
                Description = "Поиск и проверка ресурсов GTA V · " + topic.Title,
                Arguments = new List<McpPromptArgument>
                {
                    new() { Name = "query", Description = "Название, имя файла или задача", Required = true }
                },
                Builder = (args, _) =>
                {
                    if (!args.TryGetValue("query", out var query) || string.IsNullOrWhiteSpace(query))
                        throw new ArgumentException("Expected a query.");
                    return Task.FromResult($"{topic.Guide}\n\nЗапрос пользователя\n{query}\n" +
                        $"Начни с gta_catalog (domain={topic.Id}). Проверь пути через gta_find_assets. " +
                        "Покажи найденные файлы и возможные зависимости. Выполни только чтение.");
                }
            });
        }

        engine.RegisterTool(new McpToolDefinition
        {
            Name = "gta_catalog", Category = "gta_asset", AccessLevel = ToolAccessLevel.ReadOnly,
            Description = "Look up GTA V modding hints by RU/EN name, slang, ID or prefix. Omit arguments for the domain index. Examples are not verified archive contents.",
            InputSchema = McpSchemaBuilder.Object(new Dictionary<string, object>
            {
                ["domain"] = McpSchemaBuilder.String("Optional topic", domains),
                ["query"] = McpSchemaBuilder.String("e.g. худи, очки, bench, adder, component 11"),
                ["offset"] = McpSchemaBuilder.Integer("Skip matches", 0),
                ["limit"] = McpSchemaBuilder.Integer("Page size (default 30)", 1, 100)
            }),
            Handler = (args, _) => Task.FromResult(Lookup(args))
        });
        engine.RegisterTool(new McpToolDefinition
        {
            Name = "gta_find_assets", Category = "gta_asset", AccessLevel = ToolAccessLevel.ReadOnly,
            Description = "Read real entry paths in one RPF including nested archives. Accepts an exact catalog alias or any custom filename, substring or glob. Domain filters extensions, not semantic identity. Clothing supports drawable numbers and FiveM prefixes.",
            InputSchema = McpSchemaBuilder.Object(new Dictionary<string, object>
            {
                ["domain"] = McpSchemaBuilder.String("Topic from gta_catalog", domains),
                ["archive_path"] = McpSchemaBuilder.String("Absolute path to the physical RPF"),
                ["query"] = McpSchemaBuilder.String("Exact alias (скамейка), file, substring or glob such as *_hi.yft"),
                ["path_filter"] = McpSchemaBuilder.String("Part of a path or collection, e.g. mp_f_freemode_01"),
                ["extension"] = McpSchemaBuilder.String("Single extension, e.g. .ydd"),
                ["drawable"] = McpSchemaBuilder.Integer("Clothing filename index only, not a global ID", 0, 99999),
                ["offset"] = McpSchemaBuilder.Integer("Skip matches", 0),
                ["limit"] = McpSchemaBuilder.Integer("Page size (default 30)", 1, 100)
            }, "domain", "archive_path"),
            Handler = (args, ct) => FindAsync(workspace, args, ct)
        });
    }

    private static (int Offset, int Limit) Page(JsonElement args)
    {
        var offset = JsonArgs.GetInt(args, "offset");
        var limit = JsonArgs.GetInt(args, "limit", 30);
        if (offset < 0 || limit is < 1 or > 100) throw new ArgumentException("Use offset >= 0 and limit 1..100.");
        return (offset, limit);
    }

    private static object Lookup(JsonElement args)
    {
        var domain = JsonArgs.GetString(args, "domain");
        var q = Fold(JsonArgs.GetString(args, "query", ""));
        if (string.IsNullOrWhiteSpace(domain) && q == "") return new { domains = Index() };
        var topics = string.IsNullOrWhiteSpace(domain) ? Topics : new[] { GetTopic(domain) };
        var (offset, limit) = Page(args);
        var local = q[(q.LastIndexOf('^') + 1)..];
        var extension = Path.GetExtension(local).TrimStart('.');
        var matches = topics.SelectMany(t => t.Hints.Where(h =>
                q == "" || Terms(h).Append(h.Example).Any(s => Fold(s).Contains(q)) ||
                (extension != "" && t.Extensions.Split(',').Contains(extension) && Matches(local, h.Pattern))))
            .OrderByDescending(h => q != "" && Terms(h).Any(s => Fold(s) == q)).ToArray();
        var hints = matches.Skip(offset).Take(limit).ToArray();
        return new { total = matches.Length, offset, hints, hasMore = offset + hints.Length < matches.Length };
    }

    private static readonly HashSet<string> ClothingSlots = GetTopic("clothing").Hints
        .Select(h => h.Pattern.TrimEnd('*', '_')).ToHashSet(StringComparer.OrdinalIgnoreCase);

    private static readonly Regex ClothingName = new(
        @"^(?<slot>p_[a-z]+|[a-z]+)_(?:diff_)?(?<id>[0-9]{3,5})(?:_|[.])",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    private static bool Matches(string name, string pattern)
    {
        if (pattern.Contains('*') || pattern.Contains('?'))
            return FileSystemName.MatchesSimpleExpression(pattern, name, ignoreCase: true);
        if (pattern.Contains('.')) return name.Equals(pattern, StringComparison.OrdinalIgnoreCase);
        var stem = Path.GetFileNameWithoutExtension(name);
        return stem.Equals(pattern, StringComparison.OrdinalIgnoreCase) ||
               stem.Equals(pattern + "_hi", StringComparison.OrdinalIgnoreCase);
    }

    private static async Task<object> FindAsync(RpfWorkspaceService workspace, JsonElement args, CancellationToken ct)
    {
        var topic = GetTopic(JsonArgs.RequireString(args, "domain"));
        var archive = JsonArgs.RequireString(args, "archive_path");
        var query = Fold(JsonArgs.GetString(args, "query", ""));
        if (query.Length > 256) throw new ArgumentException("Query exceeds 256 characters.");
        var filter = JsonArgs.GetString(args, "path_filter", "").Replace('/', '\\');
        var ext = JsonArgs.GetString(args, "extension", "").TrimStart('.');
        var extensions = topic.Extensions.Split(',').ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (ext != "" && !extensions.Contains(ext)) throw new ArgumentException("Supported extensions: " + topic.Extensions);
        var drawable = JsonArgs.GetNullableInt(args, "drawable");
        if (args.TryGetProperty("drawable", out _) && (topic.Id != "clothing" || drawable is null or < 0 or > 99999))
            throw new ArgumentException("drawable requires clothing and a non-negative integer up to 99999.");
        var (offset, limit) = Page(args);
        var patterns = query == "" ? Array.Empty<string>() : topic.Hints
            .Where(h => Terms(h).Any(t => Fold(t) == query)).Select(h => h.Pattern).ToArray();
        var root = await workspace.EnsureArchiveOpenAsync(archive, ct).ConfigureAwait(false);
        return await Task.Run<object>(() =>
        {
            var results = new List<object>();
            var total = 0;
            foreach (var file in RpfWorkspaceService.EnumerateAllFileEntries(root))
            {
                ct.ThrowIfCancellationRequested();
                var path = file.Path ?? file.Name;
                if (filter != "" && !path.Contains(filter, StringComparison.OrdinalIgnoreCase)) continue;
                var name = file.Name ?? "";
                var extension = Path.GetExtension(name).TrimStart('.');
                if (!extensions.Contains(extension) || (ext != "" && !extension.Equals(ext, StringComparison.OrdinalIgnoreCase))) continue;
                // FiveM streamed garments can carry a <ped>_<collection>^ prefix.
                var local = name[(name.LastIndexOf('^') + 1)..];
                int? index = null;
                string slot = null;
                if (topic.Id == "clothing")
                {
                    var match = ClothingName.Match(local);
                    if (match.Success && ClothingSlots.Contains(match.Groups["slot"].Value))
                    {
                        slot = match.Groups["slot"].Value;
                        index = int.Parse(match.Groups["id"].Value);
                    }
                    // Explicit filenames can also identify non-standard add-on clothing.
                    if (slot == null && (query == "" || patterns.Length > 0)) continue;
                    if (drawable.HasValue && index != drawable) continue;
                }
                if (patterns.Length > 0)
                {
                    if (!patterns.Any(p => Matches(local, p))) continue;
                }
                else if (query != "")
                {
                    if (query.Contains('*') || query.Contains('?'))
                    {
                        if (!Matches(name, query) && !Matches(local, query)) continue;
                    }
                    else if (!name.Contains(query, StringComparison.OrdinalIgnoreCase)) continue;
                }
                if (total++ < offset || results.Count >= limit) continue;
                results.Add(new { name, entry_path = RpfWorkspaceService.NormalizeRelative(root, path),
                    bytes = file.GetFileSize(), slot, drawable = index });
            }
            return new { domain = topic.Id, archive_path = root.GetPhysicalFilePath(), patterns, total, offset,
                hasMore = offset + results.Count < total, results };
        }, ct).ConfigureAwait(false);
    }
}
