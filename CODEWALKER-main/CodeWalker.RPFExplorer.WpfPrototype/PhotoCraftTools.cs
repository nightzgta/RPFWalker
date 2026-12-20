using CodeWalker.AI.Mcp;
using CodeWalker.AI.Security;
using CodeWalker.AI.Services;
using CodeWalker.GameFiles;
using CodeWalker.ModernImaging;
using System;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace CodeWalker.RpfExplorer.WpfPrototype;

/// <summary>Exchange single PNGs with a separate PhotoCraft MCP. Never give the editor archive access.</summary>
internal sealed class PhotoCraftTools(McpServerEngine engine, RpfWorkspaceService workspace)
{
    private sealed record Source(string Path, string Entry, string TextureName);
    private sealed record Edit(Source Source, byte[] Hash);
    private readonly ConcurrentDictionary<string, Edit> edits = new();
    private static string Root => Path.GetFullPath(Path.Combine(ExplorerSettings.SettingsFolderPath, "PhotoCraft"));
    private static string FileInRoot(string path) => McpSecurityPolicy.CombineSafeOutputPath(Root, path);

    private static string FindCli() => new[]
    {
        Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs")
    }.Where(Path.IsPathFullyQualified)
     .Select(root => Path.Combine(root, "ArtCraft", "PhotoCraft", "photocraft-cli.exe")).FirstOrDefault(File.Exists);

    public static (string Command, string[] Args) ServerConfig()
    {
        var cli = FindCli() ?? throw new FileNotFoundException("Не найден photocraft-cli.exe. Установите PhotoCraft от ArtCraft.");
        var input = FileInRoot("Input");
        var edited = FileInRoot("Edited");
        Directory.CreateDirectory(input);
        Directory.CreateDirectory(edited);
        // PhotoCraft 0.23.1 uses headless STDIO by default. It does not accept --headless.
        return (cli, new[] { "mcp", "--automation-read-root", input,
            "--automation-read-root", edited, "--automation-write-root", edited });
    }

    public void Register()
    {
        engine.RegisterPrompt(new McpPromptDefinition
        {
            Name = "edit_gtav_texture_photocraft", Title = "Редактировать текстуру в PhotoCraft",
            Description = "Изменить одну текстуру через PhotoCraft MCP и собрать копию YTD.",
            Arguments = new() { new() { Name = "request", Description = "Файл, текстура и желаемая правка", Required = true } },
            Builder = (args, _) => Task.FromResult(
                $"Задача: {args["request"]}\n" +
                "Проверь texture_photocraft_status и подключение PhotoCraft через session_list. " +
                "Определи texture_name через texture_analyze_ytd. Вызови texture_export_photocraft. " +
                "Открой input_png в PhotoCraft через doc_open. В активном документе подбери команду через command_list, " +
                "выполни command_run, покажи doc_render_preview и вызови doc_export с format=png и path=edited_png. " +
                "Сохрани размер. Передай edit_id в texture_import_photocraft. Сохрани альфу, если её не просили менять. " +
                "Сообщи output_ytd, формат, mip_levels и max_alpha_error. Не заменяй исходный архив.")
        });
        engine.RegisterTool(new McpToolDefinition
        {
            Name = "texture_photocraft_status", Category = "texture", AccessLevel = ToolAccessLevel.ReadOnly,
            Description = "Check local PhotoCraft CLI installation and exchange folder. Check the client's tools for the separate photocraft MCP connection.",
            InputSchema = McpSchemaBuilder.Object(new()),
            Handler = (_, _) =>
            {
                var cli = FindCli();
                return Task.FromResult<object>(new { installed = cli != null, command = cli, exchange_root = Root,
                    read_only = engine.Security.ReadOnlyMode, native_encoder = RpfNativeBridge.IsAvailable &&
                        ExplorerSettings.Current.UseRustEngine && ExplorerSettings.Current.UseRustTextureCodec,
                    setup = "Ctrl+Shift+A → RPF Walker + PhotoCraft MCP" });
            }
        });
        engine.RegisterTool(new McpToolDefinition
        {
            Name = "texture_export_photocraft", Category = "texture", AccessLevel = ToolAccessLevel.WriteFiles,
            Description = "Export one named YTD texture to PNG. Open input_png with PhotoCraft doc_open, edit and doc_export PNG to edited_png. Keep edit_id for import in this GUI session.",
            InputSchema = McpSchemaBuilder.Object(new()
            {
                ["local_file_path"] = McpSchemaBuilder.String("Absolute path to a loose YTD, or supply archive_path and entry_path"),
                ["archive_path"] = McpSchemaBuilder.String("Absolute path to an RPF"),
                ["entry_path"] = McpSchemaBuilder.String("Relative YTD path in the archive"),
                ["texture_name"] = McpSchemaBuilder.String("Exact internal name from texture_analyze_ytd")
            }, "texture_name"),
            Handler = (args, ct) => Task.Run(() => ExportAsync(args, ct), ct)
        });
        engine.RegisterTool(new McpToolDefinition
        {
            Name = "texture_import_photocraft", Category = "texture", AccessLevel = ToolAccessLevel.WriteFiles,
            Description = "Build and verify a NEW YTD from the PhotoCraft PNG. Preserves dimensions, format and mip count. Never writes to the original YTD or RPF.",
            InputSchema = McpSchemaBuilder.Object(new()
            {
                ["edit_id"] = McpSchemaBuilder.String("ID returned by texture_export_photocraft"),
                ["preserve_alpha"] = McpSchemaBuilder.Boolean("Restore source alpha before compression (default true). Disable only for intentional alpha edits.")
            }, "edit_id"),
            Handler = (args, ct) => Task.Run(() => ImportAsync(args, ct), ct)
        });
    }

    private async Task<(YtdFile Dictionary, Texture Texture, byte[] Hash)> ReadAsync(Source source, CancellationToken ct)
    {
        if (!Path.IsPathFullyQualified(source.Path)) throw new ArgumentException("Expected an absolute source path.");
        var path = engine.Security.ValidateFileSystemPath(source.Path, mustExist: true);
        var name = source.Entry ?? path;
        if (!name.EndsWith(".ytd", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Expected a YTD file.");
        byte[] bytes;
        if (source.Entry == null)
        {
            if (new FileInfo(path).Length > engine.Security.MaxInspectionFileBytes)
                throw new InvalidDataException("YTD exceeds the inspection limit.");
            bytes = await File.ReadAllBytesAsync(path, ct);
        }
        else
        {
            var entry = await workspace.ReadEntryBytesAsync(path, source.Entry, includeResourceHeader: true, ct: ct);
            bytes = entry.PackedBytes;
        }

        var hash = SHA256.HashData(bytes);
        var ytd = YtdTextureDecoder.LoadYtd(name, bytes);
        var tex = Select(ytd, source.TextureName);
        if (tex.Depth > 1 || tex.Width == 0 || tex.Height == 0 || (long)tex.Width * tex.Height > 8192L * 8192)
            throw new NotSupportedException("Expected one 2D texture up to 64 megapixels.");
        return (ytd, tex, hash);
    }

    private static Texture Select(YtdFile ytd, string name) =>
        YtdTextureDecoder.GetTextures(ytd).SingleOrDefault(t => string.Equals(t.Name, name, StringComparison.OrdinalIgnoreCase))
            ?? throw new InvalidDataException("Texture not found in YTD: " + name);

    private static byte[] Decode(Texture texture) =>
        YtdTextureDecoder.DecodeMipPixels(texture, 0) ?? throw new InvalidDataException("Could not decode the top mip.");

    private async Task<object> ExportAsync(JsonElement args, CancellationToken ct)
    {
        var local = JsonArgs.GetString(args, "local_file_path");
        if (local != null && (args.TryGetProperty("archive_path", out _) || args.TryGetProperty("entry_path", out _)))
            throw new ArgumentException("Choose a loose YTD or an archive entry.");
        var source = new Source(local ?? JsonArgs.RequireString(args, "archive_path"),
            local == null ? JsonArgs.RequireString(args, "entry_path") : null, JsonArgs.RequireString(args, "texture_name"));
        var id = Guid.NewGuid().ToString("N");
        var input = engine.Security.ValidateOutputFilePath(FileInRoot($"Input/{id}.png"), ".png");
        var edited = engine.Security.ValidateOutputFilePath(FileInRoot($"Edited/{id}.png"), ".png");
        var (_, tex, hash) = await ReadAsync(source, ct);
        var pixels = Decode(tex);
        ct.ThrowIfCancellationRequested();
        Directory.CreateDirectory(Path.GetDirectoryName(input));
        Directory.CreateDirectory(Path.GetDirectoryName(edited));
        RasterImage.WriteBgraPng(input, pixels, tex.Width, tex.Height);
        edits[id] = new Edit(source, hash);
        return new { edit_id = id, input_png = input, edited_png = edited, texture_name = tex.Name,
            width = tex.Width, height = tex.Height, format = tex.Format.ToString(), mip_levels = tex.Levels };
    }

    private async Task<object> ImportAsync(JsonElement args, CancellationToken ct)
    {
        var id = JsonArgs.RequireString(args, "edit_id");
        if (!edits.TryGetValue(id, out var edit)) throw new ArgumentException("Unknown edit_id. Export again in this GUI session.");
        var preserveAlpha = !args.TryGetProperty("preserve_alpha", out var value) || value.GetBoolean();
        var png = engine.Security.ValidateFileSystemPath(FileInRoot($"Edited/{id}.png"), mustExist: true);
        var output = engine.Security.ValidateOutputFilePath(FileInRoot($"Results/{Guid.NewGuid():N}.ytd"), ".ytd");
        var (ytd, tex, hash) = await ReadAsync(edit.Source, ct);
        if (!hash.AsSpan().SequenceEqual(edit.Hash)) throw new InvalidDataException("Source YTD changed. Export again.");
        if (ytd.RpfFileEntry is RpfResourceFileEntry res && res.Version != ytd.GetVersion(RpfManager.IsGen9))
            throw new NotSupportedException("YTD version does not match the game generation selected in RPF Walker.");

        var pixels = ReadEditedPng(png, tex);
        var before = Decode(tex);
        if (preserveAlpha)
        {
            for (var i = 3; i < pixels.Length; i += 4)
            {
                pixels[i] = before[i];
                // Editors can zero hidden RGB. Preserve it to avoid fringes on transparent edges.
                if (before[i] == 0) before.AsSpan(i - 3, 3).CopyTo(pixels.AsSpan(i - 3));
            }
        }

        ct.ThrowIfCancellationRequested();
        if (!RpfNativeBridge.TryEncodeMipChainBgra((uint)tex.Format, pixels, tex.Width, tex.Height, tex.Levels,
            out var payload, out var levels) || levels != tex.Levels || payload.Length != tex.Data.FullData.Length)
            throw new NotSupportedException("Cannot preserve this format and mip layout. Check the Rust texture encoder.");
        tex.Data = new TextureData { FullData = payload };
        var packed = ytd.Save();
        var check = YtdTextureDecoder.LoadYtd(output, packed);
        var saved = Select(check, tex.Name);
        if (saved.Width != tex.Width || saved.Height != tex.Height || saved.Format != tex.Format ||
            saved.Levels != tex.Levels || !saved.Data.FullData.AsSpan().SequenceEqual(payload) ||
            YtdTextureDecoder.GetTextures(check).Count != YtdTextureDecoder.GetTextures(ytd).Count)
            throw new InvalidDataException("YTD round-trip validation failed.");
        var decoded = Decode(saved);
        var maxAlphaError = 0;
        for (var i = 3; i < pixels.Length; i += 4)
            maxAlphaError = Math.Max(maxAlphaError, Math.Abs(decoded[i] - pixels[i]));
        if (maxAlphaError == 255) throw new InvalidDataException("Compression lost full transparency or opacity.");
        ct.ThrowIfCancellationRequested();
        Directory.CreateDirectory(Path.GetDirectoryName(output));
        using (var stream = new FileStream(output, FileMode.CreateNew, FileAccess.Write)) stream.Write(packed);
        return new { output_ytd = output, texture_name = saved.Name, width = saved.Width, height = saved.Height,
            format = saved.Format.ToString(), mip_levels = saved.Levels, preserve_alpha = preserveAlpha,
            max_alpha_error = maxAlphaError, archive_modified = false };
    }

    private byte[] ReadEditedPng(string path, Texture texture)
    {
        using var stream = File.OpenRead(path);
        if (stream.Length > engine.Security.MaxInspectionFileBytes) throw new InvalidDataException("PNG exceeds the inspection limit.");
        Span<byte> header = stackalloc byte[24];
        stream.ReadExactly(header);
        if (!header[..8].SequenceEqual(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }) ||
            !header[12..16].SequenceEqual("IHDR"u8) ||
            BinaryPrimitives.ReadUInt32BigEndian(header[16..]) != texture.Width ||
            BinaryPrimitives.ReadUInt32BigEndian(header[20..]) != texture.Height)
            throw new InvalidDataException($"Export a PNG at the original size {texture.Width}x{texture.Height}.");
        stream.Position = 0;
        var (bgra, width, height) = RasterImage.ReadBgra(stream, ".png");
        if (width != texture.Width || height != texture.Height) throw new InvalidDataException("Unexpected PNG dimensions.");
        return bgra;
    }
}
