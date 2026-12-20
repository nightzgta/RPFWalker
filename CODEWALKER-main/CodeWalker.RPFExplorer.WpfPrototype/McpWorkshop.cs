using CodeWalker.AI.Mcp;
using CodeWalker.AI.Security;
using CodeWalker.AI.Services;
using CodeWalker.ModernImaging;
using CodeWalker.Utils;
using CodeWalker.Tools;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Schema = CodeWalker.AI.Mcp.McpSchemaBuilder;

namespace CodeWalker.RpfExplorer.WpfPrototype;

/// <summary>Expose existing Explorer services without file dialogs. Each export gets its own directory.</summary>
internal sealed class McpWorkshop(McpServerEngine engine, RpfWorkspaceService workspace, RpfCliBackend backend)
{
    private static readonly string[] ImageTypes = [".png", ".jpg", ".jpeg", ".bmp", ".gif", ".tga", ".dds"];
    private static readonly string[] LabOperations = ["copy", "resize", "bump", "spec", "background"];
    private static readonly string[] LabFormats = ["png", "Dxt1", "Dxt5", "Bc7", "A8R8G8B8"];
    private static readonly string[] YtdOperations = ["replace", "add", "delete", "rename", "properties"];

    public void Register()
    {
        void Tool(string name, string description, Dictionary<string, object> fields,
            Func<JsonElement, CancellationToken, Task<object>> handler, bool write, params string[] required)
        {
            if (write) fields["output_dir"] = Schema.String("Absolute parent for a new unique result folder");
            engine.RegisterTool(new McpToolDefinition
            {
                Name = name, Category = "workshop", Description = description,
                AccessLevel = write ? ToolAccessLevel.WriteFiles : ToolAccessLevel.ReadOnly,
                InputSchema = Schema.Object(fields, write ? [.. required, "output_dir"] : required),
                Handler = (args, ct) => Task.Run(() => handler(args, ct), ct)
            });
        }

        Tool("app_get_tool_access", "List registered tools by GUI access level, work directories and available converters. Clients may impose additional restrictions.",
            new(), (_, _) => Task.FromResult<object>(new
            {
                read_only = engine.Security.ReadOnlyMode, allowed_roots = engine.Security.AllowedRoots,
                native_engine = RpfNativeBridge.IsAvailable, cli = File.Exists(backend.ExecutablePath),
                converter = File.Exists(ConverterExecutable.Modern),
                tools = engine.GetTools().GroupBy(t => t.AccessLevel.ToString())
                    .ToDictionary(g => g.Key, g => g.Select(t => t.Name).OrderBy(n => n).ToArray())
            }), false);
        Tool("texture_export_image", "Extract one named texture from a loose YTD as original DDS or full-size PNG.",
            new()
            {
                ["path"] = Schema.String("Source YTD"), ["texture_name"] = Schema.String("Exact internal texture name"),
                ["format"] = Schema.String("Image format", ["dds", "png"])
            }, ExportImageAsync, true, "path", "texture_name", "format");
        Tool("app_search_files", "Search an Explorer root (physical folder plus its RPFs, or one RPF) with the app's global search engine.",
            new()
            {
                ["root"] = Schema.String("Absolute folder or RPF"), ["query"] = Schema.String("File name or mask"),
                ["extension"] = Schema.String("Extension filter"), ["path_filter"] = Schema.String("Path substring"),
                ["offset"] = Schema.Integer("Skip hits", 0), ["limit"] = Schema.Integer("Page size", 1, 200)
            }, SearchAsync, false, "root", "query");
        Tool("app_binary_search", "Find UTF-8 text or hex bytes in a single local game resource. Reports offsets, not decoded content.",
            new()
            {
                ["path"] = Schema.String("Absolute local file path"), ["pattern"] = Schema.String("Text or space-separated hex bytes"),
                ["hex"] = Schema.Boolean("Interpret hex bytes"), ["reverse"] = Schema.Boolean("Also match reverse order"),
                ["limit"] = Schema.Integer("Max hits", 1, 200)
            }, BinarySearchAsync, false, "path", "pattern");
        Tool("app_new_file", "Create a new empty RPF archive or YTD dictionary in a new folder.",
            new() { ["filename"] = Schema.String("Leaf name with .rpf or .ytd extension") }, CreateAsync, true, "filename");
        Tool("app_export_asset", "Export one exact entry as CodeWalker XML, audio from AWC, or raw bytes using Explorer.",
            new()
            {
                ["archive_path"] = Schema.String("Absolute RPF path"), ["entry_path"] = Schema.String("Exact relative entry"),
                ["format"] = Schema.String("Export mode", ["xml", "audio", "raw"])
            }, ExportAsync, true, "archive_path", "entry_path", "format");
        Tool("texture_lab", "Process an image through Texture Lab. Make a normal/specular map, cut out the background, resize or convert to PNG/DDS.",
            new()
            {
                ["path"] = Schema.String("Source image"), ["operation"] = Schema.String("Texture Lab operation", LabOperations),
                ["format"] = Schema.String("Output encoding (default png)", LabFormats),
                ["width"] = Schema.Integer("Resize width", 1, 8192), ["height"] = Schema.Integer("Resize height", 1, 8192),
                ["parameter1"] = new { type = "number", description = "Normal strength, contrast or threshold" },
                ["parameter2"] = new { type = "number", description = "Invert Y, brightness or softness" }
            }, TextureLabAsync, true, "path", "operation");
        Tool("texture_edit_ytd", "Edit a copy of a loose YTD dictionary. Add, replace, rename or delete a texture, or adjust usage, mip levels and compression.",
            new()
            {
                ["path"] = Schema.String("Source YTD"), ["texture_name"] = Schema.String("Exact internal texture name"),
                ["operation"] = Schema.String("Operation", YtdOperations), ["image_path"] = Schema.String("Image for add/replace"),
                ["new_name"] = Schema.String("New name for rename"), ["usage"] = Schema.String("TextureUsage for properties"),
                ["mip_levels"] = Schema.Integer("Mip levels for properties", 1, 16),
                ["format"] = Schema.String("Format for properties", LabFormats.Skip(1).ToArray())
            }, EditYtdAsync, true, "path", "operation", "texture_name");
        Tool("sprite_sheet_convert", "Convert an animated GIF into a PNG sheet or a PNG sheet into an animated GIF.",
            new()
            {
                ["path"] = Schema.String("Source GIF or PNG"), ["columns"] = Schema.Integer("Columns", 1, 128),
                ["rows"] = Schema.Integer("Rows", 1, 128), ["fps"] = Schema.Integer("Frames per second", 1, 100),
                ["fill_empty"] = Schema.Boolean("Repeat last GIF frame in empty cells")
            }, SpriteAsync, true, "path", "columns", "rows");
        Tool("weather_generate", "Generate timecycle XML variants from an EXTRASUNNY template via WeatherTool.",
            new() { ["path"] = Schema.String("Source weather XML") }, WeatherAsync, true, "path");
    }

    internal static void CheckAssetPath(string path)
    {
        if (McpSecurityPolicy.IsPathUnderRoot(path, ExplorerSettings.SettingsFolderPath) &&
            !McpSecurityPolicy.IsPathUnderRoot(path, Path.Combine(ExplorerSettings.SettingsFolderPath, "PhotoCraft")))
            throw new UnauthorizedAccessException("Internal RPF Walker profile files are not game assets.");
        var ext = Path.GetExtension(path).ToLowerInvariant();
        if (ext is ".token" or ".key" or ".pem" or ".pfx" or ".env" or ".exe" or ".dll" or ".lnk")
            throw new UnauthorizedAccessException("Expected a game asset.");
    }

    private string Input(JsonElement args, string key, params string[] extensions)
    {
        var path = engine.Security.ValidateFileSystemPath(JsonArgs.RequireString(args, key), mustExist: true);
        CheckAssetPath(path);
        if (!File.Exists(path) || (extensions.Length > 0 && !extensions.Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase)))
            throw new ArgumentException("Expected a file of type " + string.Join(", ", extensions));
        if (new FileInfo(path).Length > engine.Security.MaxInspectionFileBytes)
            throw new InvalidDataException("File exceeds inspection limit.");
        return path;
    }

    private string Output(JsonElement args)
    {
        var parent = engine.Security.ValidateFileSystemPath(JsonArgs.RequireString(args, "output_dir"));
        CheckAssetPath(parent);
        var dir = McpSecurityPolicy.CombineSafeOutputPath(parent, "RPF-" + Guid.NewGuid().ToString("N"));
        engine.Security.EnsureModsOnlyWriteAllowed(dir, workspace.GtaPath);
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static int Number(JsonElement args, string key, int fallback, int min, int max)
    {
        var value = args.TryGetProperty(key, out var item) ? item.GetInt32() : fallback;
        return value >= min && value <= max ? value : throw new ArgumentOutOfRangeException(key);
    }

    private static string Choice(JsonElement args, string key, string[] choices, string fallback = null)
    {
        var value = JsonArgs.GetString(args, key, fallback);
        return choices.FirstOrDefault(c => c.Equals(value, StringComparison.OrdinalIgnoreCase))
            ?? throw new ArgumentException("Invalid " + key);
    }

    private async Task<object> SearchAsync(JsonElement args, CancellationToken ct)
    {
        var root = engine.Security.ValidateFileSystemPath(JsonArgs.RequireString(args, "root"), mustExist: true);
        CheckAssetPath(root);
        if (!Directory.Exists(root) && !root.EndsWith(".rpf", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Expected a folder or RPF.");
        var offset = Number(args, "offset", 0, 0, int.MaxValue);
        var limit = Number(args, "limit", 50, 1, 200);
        var hits = new List<RpfSearchResult>();
        int count = 0;
        await backend.SearchStreamAsync(root, JsonArgs.RequireString(args, "query"),
            JsonArgs.GetString(args, "extension", ""), JsonArgs.GetString(args, "path_filter", ""),
            null, null, batch =>
            {
                foreach (var hit in batch)
                {
                    if (count++ < offset || hits.Count == limit) continue;
                    if (engine.Security.AllowedRoots.Count > 0)
                        engine.Security.ValidateFileSystemPath(string.IsNullOrEmpty(hit.Archive) ? hit.Path : hit.Archive);
                    hits.Add(hit);
                }
            }, null, ct);
        return new { count, offset, hasMore = (long)offset + hits.Count < count, hits };
    }

    private Task<object> BinarySearchAsync(JsonElement args, CancellationToken ct)
    {
        var path = Input(args, "path");
        var text = JsonArgs.RequireString(args, "pattern");
        if (text.Length > 4096) throw new ArgumentException("Pattern exceeds 4096 characters.");
        if (!BinarySearchWindow.TryParsePattern(text, JsonArgs.GetBool(args, "hex"), out var pattern, out var error))
            throw new ArgumentException(error);
        return Task.FromResult<object>(BinarySearchService.Search(path, pattern, false,
            JsonArgs.GetBool(args, "reverse"), Number(args, "limit", 50, 1, 200), ct));
    }

    private async Task<object> CreateAsync(JsonElement args, CancellationToken ct)
    {
        var name = JsonArgs.RequireString(args, "filename");
        if (name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || string.IsNullOrWhiteSpace(Path.GetFileNameWithoutExtension(name)))
            throw new ArgumentException("Use a leaf filename.");
        if (!new[] { ".rpf", ".ytd" }.Contains(Path.GetExtension(name), StringComparer.OrdinalIgnoreCase))
            throw new ArgumentException("Expected .rpf or .ytd.");
        // Only a new file under a generated job directory. Existing RPFs go through confirmed change plans.
        var file = McpSecurityPolicy.CombineSafeOutputPath(Output(args), name);
        if (File.Exists(file) || Directory.Exists(file)) throw new IOException("Destination exists.");
        if (file.EndsWith(".rpf", StringComparison.OrdinalIgnoreCase))
            await backend.CreateRpfAsync(file, ct);
        else await backend.CreateYtdFileAsync(file, ct);
        return new { output_path = file, bytes = new FileInfo(file).Length };
    }

    private async Task<object> ExportAsync(JsonElement args, CancellationToken ct)
    {
        var archive = engine.Security.ValidateFileSystemPath(JsonArgs.RequireString(args, "archive_path"), true);
        if (!archive.EndsWith(".rpf", StringComparison.OrdinalIgnoreCase)) throw new ArgumentException("Expected an RPF.");
        var entry = McpSecurityPolicy.ValidateArchiveEntryPath(JsonArgs.RequireString(args, "entry_path"));
        var rpf = await workspace.EnsureArchiveOpenAsync(archive, ct);
        if (RpfWorkspaceService.FindEntry(rpf, entry) is not CodeWalker.GameFiles.RpfFileEntry file ||
            file.GetFileSize() > engine.Security.MaxExtractBytes)
            throw new InvalidDataException("Entry missing or exceeds extraction limit.");
        // The CLI matches archive-qualified paths. MCP search results are root-relative.
        entry = McpSecurityPolicy.ValidateArchiveEntryPath(file.Path);
        CheckAssetPath(Path.Combine(Path.GetDirectoryName(archive), entry));
        var dir = Output(args);
        switch (JsonArgs.RequireString(args, "format"))
        {
            case "xml": await backend.ExportXmlAsync(archive, entry, dir, ct); break;
            case "audio" when entry.EndsWith(".awc", StringComparison.OrdinalIgnoreCase):
                await backend.ExportAudioAsync(archive, entry, dir, ct); break;
            case "raw": await backend.ExtractRawAsync(archive, entry, dir, ct); break;
            default: throw new ArgumentException("Use xml, raw or audio (AWC only).");
        }
        var files = Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories).Take(201).ToArray();
        if (files.Length == 0) throw new InvalidDataException("Explorer produced no output.");
        return new { output_dir = dir, files = files.Take(200), truncated = files.Length > 200 };
    }

    private async Task<object> TextureLabAsync(JsonElement args, CancellationToken ct)
    {
        var input = Input(args, "path", ImageTypes);
        var operation = Choice(args, "operation", LabOperations);
        var format = Choice(args, "format", LabFormats, "png");
        var w = Number(args, "width", operation == "resize" ? 0 : 1024, 1, 8192);
        var h = Number(args, "height", operation == "resize" ? 0 : 1024, 1, 8192);
        var (p1, p2) = operation switch
        {
            "bump" => (0.12f, 1f), "spec" => (3f, 0.6f), "background" => (25f, 0.4f), _ => (0f, 0f)
        };
        if (args.TryGetProperty("parameter1", out var x)) p1 = x.GetSingle();
        if (args.TryGetProperty("parameter2", out var y)) p2 = y.GetSingle();
        if (!float.IsFinite(p1) || !float.IsFinite(p2)) throw new ArgumentException("Invalid parameters.");
        var path = Path.Combine(Output(args), format == "png" ? "texture.png" : "texture.dds");
        await TextureLabWindow.RunConverterAsync(input, path, operation, w, h, p1, p2, format, ct);
        return new { output_path = path, bytes = new FileInfo(path).Length };
    }

    private Task<object> ExportImageAsync(JsonElement args, CancellationToken ct)
    {
        var input = Input(args, "path", ".ytd");
        var name = JsonArgs.RequireString(args, "texture_name");
        var format = Choice(args, "format", ["dds", "png"]);
        var texture = YtdTextureDecoder.GetTextures(YtdTextureDecoder.LoadYtd(input))
            .SingleOrDefault(t => string.Equals(t.Name, name, StringComparison.OrdinalIgnoreCase))
            ?? throw new InvalidDataException("Texture not found.");
        ct.ThrowIfCancellationRequested();
        var output = Path.Combine(Output(args), "texture." + format);
        if (format == "dds") File.WriteAllBytes(output, DDSIO.GetDDSFile(texture));
        else
        {
            var pixels = YtdTextureDecoder.DecodeMipPixels(texture, 0) ?? throw new InvalidDataException("Unsupported image format.");
            RasterImage.WriteBgraPng(output, pixels, texture.Width, texture.Height);
        }
        return Task.FromResult<object>(new { output_path = output, texture.Name, texture.Width, texture.Height });
    }

    private Task<object> EditYtdAsync(JsonElement args, CancellationToken ct)
    {
        var input = Input(args, "path", ".ytd");
        var op = Choice(args, "operation", YtdOperations);
        var name = JsonArgs.RequireString(args, "texture_name");
        var path = Path.Combine(Output(args), "edited.ytd");
        ct.ThrowIfCancellationRequested();
        switch (op)
        {
            case "add": InProcessYtdEditor.AddTexture(input, Input(args, "image_path", ImageTypes), name, path); break;
            case "replace": InProcessYtdEditor.ReplaceTexture(input, name, Input(args, "image_path", ImageTypes), path); break;
            case "delete": InProcessYtdEditor.DeleteTexture(input, name, path); break;
            case "rename": InProcessYtdEditor.RenameTexture(input, name, JsonArgs.RequireString(args, "new_name"), path); break;
            case "properties":
                InProcessYtdEditor.UpdateProperties(input, name, JsonArgs.RequireString(args, "usage"),
                    Number(args, "mip_levels", 0, 1, 16), Choice(args, "format", LabFormats.Skip(1).ToArray()), path);
                break;
        }
        return Task.FromResult<object>(new { output_ytd = path, bytes = new FileInfo(path).Length });
    }

    private Task<object> SpriteAsync(JsonElement args, CancellationToken ct)
    {
        var input = Input(args, "path", ".gif", ".png");
        var toGif = input.EndsWith(".png", StringComparison.OrdinalIgnoreCase);
        var cols = Number(args, "columns", 0, 1, 128);
        var rows = Number(args, "rows", 0, 1, 128);
        var fps = Number(args, "fps", 12, 1, 100);
        using var image = RasterImage.Load(input, allFrames: true);
        if (toGif ? image.Width % cols != 0 || image.Height % rows != 0 :
            image.Frames.Count > cols * rows || (long)image.Width * image.Height * cols * rows > 67108864)
            throw new ArgumentException("Invalid grid or oversized output.");
        var path = Path.Combine(Output(args), toGif ? "animation.gif" : "sheet.png");
        ct.ThrowIfCancellationRequested();
        SpriteSheetWindow.SaveConvertedResult(image, input, toGif, cols, rows,
            Enumerable.Range(0, toGif ? cols * rows : image.Frames.Count).ToArray(), fps, JsonArgs.GetBool(args, "fill_empty"), path);
        return Task.FromResult<object>(new { output_path = path, bytes = new FileInfo(path).Length });
    }

    private async Task<object> WeatherAsync(JsonElement args, CancellationToken ct)
    {
        var path = Input(args, "path", ".xml");
        if (new FileInfo(path).Length > 4 * 1024 * 1024) throw new InvalidDataException("Weather template exceeds 4 MiB.");
        var files = WeatherTool.Generate(await File.ReadAllTextAsync(path, ct));
        if (files.Count == 0) throw new ArgumentException("Template must contain EXTRASUNNY.");
        var dir = Output(args);
        foreach (var file in files) await File.WriteAllTextAsync(Path.Combine(dir, file.FileName), file.Content, ct);
        return new { output_dir = dir, files = files.Select(f => f.FileName) };
    }
}
