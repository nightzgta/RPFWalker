using System;
using System.Text;

namespace CodeWalker.Cli
{
    /// <summary>
    /// rpfcli — headless CLI для RPF-архивов GTA V поверх CodeWalker.Core.
    /// Предназначен для скриптов и как бэкенд для web-приложения (режим --json).
    /// </summary>
    internal static class Program
    {
        private const string Version = "1.0.0";

        private static int Main(string[] args)
        {
            Console.OutputEncoding = new UTF8Encoding(false);
            Console.InputEncoding = Encoding.UTF8;
            var o = CliOptions.Parse(args, out var parseError);
            if (parseError != null)
            {
                Console.Error.WriteLine("error: " + parseError);
                return Commands.ExUsage;
            }

            if (o.Command == null || o.Command == "help" || o.Command == "-h" || o.Command == "--help")
            {
                PrintHelp();
                return o.Command == null ? Commands.ExUsage : Commands.ExOk;
            }

            try
            {
                switch (o.Command.ToLowerInvariant())
                {
                    case "version": Console.Out.WriteLine("rpfcli " + Version); return Commands.ExOk;
                    case "info": return Commands.Info(o);
                    case "list": return Commands.List(o);
                    case "tree": return Commands.Tree(o);
                    case "browse": return BrowseCommand.Run(o);
                    case "serve": return ServeCommand.Run(o);
                    case "search": return SearchCommand.Run(o);
                    case "extract": return Commands.Extract(o);
                    case "import": return MutationCommands.Import(o);
                    case "import-dir": return MutationCommands.ImportDirectory(o);
                    case "import-many": return MutationCommands.ImportMany(o);
                    case "mkdir": return MutationCommands.CreateDirectory(o);
                    case "rename": return MutationCommands.Rename(o);
                    case "delete": return MutationCommands.Delete(o);
                    case "delete-many": return MutationCommands.DeleteMany(o);
                    case "move-many": return MutationCommands.MoveMany(o);
                    case "replace": return MutationCommands.Replace(o);
                    case "create-rpf": return MutationCommands.CreateRpf(o);
                    case "import-xml": return MutationCommands.ImportXml(o);
                    case "convert-xml": return MutationCommands.ConvertXml(o);
                    case "new-ytd": return MutationCommands.CreateYtd(o);
                    case "new-ytd-file": return MutationCommands.CreateYtdFile(o);
                    case "defrag": return MutationCommands.Defragment(o);
                    case "export-xml": return Commands.ExportXml(o);
                    case "export-audio": return Commands.ExportAudio(o);
                    case "fullfix": return ArchiveFullFix.Run(o);
                    default:
                        Console.Error.WriteLine("error: unknown command '" + o.Command + "'. Run 'rpfcli help'.");
                        return Commands.ExUsage;
                }
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine("error: " + ex.Message);
                return Commands.ExFailed;
            }
        }

        private static void PrintHelp()
        {
            Console.Out.WriteLine(
@"rpfcli " + Version + @" — headless RPF tool (GTA V) for scripts and web backends.

USAGE:
  rpfcli <command> <archive.rpf> [selector] [options]

COMMANDS:
  info        <rpf>                 Archive header/metadata and entry counts.
  list        <rpf> [--recursive]   List entries (top-level, or full with -r).
  tree        <rpf>                 Full internal directory structure.
  browse      <rpf> [folder-path]   Direct children only (lazy UI contract).
  serve                             Long-lived stdin/stdout browse worker with cache.
  search      <gta-folder|rpf> <query> [--ext .ydd] [--path-filter text]
                                     Recursive physical and RPF search; optional
                                     --min-size/--max-size byte filters.
  extract     <rpf> <name|mask> [--out dir] [--raw]
                                     Extract matching files (resource files get a
                                     valid header unless --raw).
  import      <rpf> <folder-path> <source-file>
                                     Import or replace a file in an RPF folder.
  import-dir  <rpf> <folder-path> <source-directory>
                                     Recursively import a physical directory.
  import-many <rpf> <folder-path> <source...>
                                     Import files/directories as one recoverable transaction.
  mkdir       <rpf> <folder-path> <new-name>
                                     Create a directory inside an RPF.
  rename      <rpf> <entry-path> <new-name>
                                     Rename an RPF file or directory entry.
  delete      <rpf> <entry-path>     Delete an RPF entry recursively.
  delete-many <rpf> <entry-path...>  Delete all selected entries in one transaction.
  move-many <source.rpf> <destination.rpf> <folder-path>
                                     Move staged entries with grouped source/destination rollback.
  replace     <rpf> <entry-path> <source-file>
                                     Replace one file while preserving its RPF name.
  create-rpf  <output.rpf>           Create a new empty OPEN archive.
  import-xml  <rpf> <folder-path> <source.xml>
                                     Convert CodeWalker XML and import the binary result.
  convert-xml <source.xml> <out-dir> Convert CodeWalker XML to a loose binary file.
  new-ytd     <rpf> <folder-path> <name.ytd>
                                     Create an empty texture dictionary in an RPF folder.
  new-ytd-file <output.ytd>          Create an empty loose texture dictionary.
  defrag      <rpf>                  Safely defragment an archive recursively.
  export-xml  <rpf> <name|mask> [--out dir]
                                     Convert ydd/ytd/yft/ypt/... to XML (+ .dds).
  export-audio <rpf> [name|mask] [--out dir]
                                     Decode matching .awc files into one WAV (or
                                     MIDI) file per contained audio stream.
  fullfix     <rpf|directory> [...]  FullFix any number of RPF files sequentially.
  version                           Print version.
  help                              This text.

OPTIONS:
  --json            Machine-readable JSON on stdout (errors -> stderr).
  -v, --verbose     Diagnostic logging on stderr.
  -r, --recursive   List all entries recursively.
  --raw             Extract file bytes as-is (no resource header).
  --out <dir>       Output directory for extract/export-xml/export-audio.
  --gta <folder>    GTA V install folder (for decryption keys via gta5.exe).
  --key <base64>    Base64 AES key (overrides --gta).
  --gen9            Treat GTA folder as enhanced/Gen9.

KEYS:
  If neither --key nor --gta is given, a bundled onyx-rpf-utility/keys/gtav_aes_key.dat
  is used automatically. Unencrypted (OPEN) archives work without keys.

EXAMPLES:
  rpfcli info dlc.rpf
  rpfcli tree dlc.rpf --json > structure.json
  rpfcli list dlc.rpf --recursive
  rpfcli extract dlc.rpf ""*.ytd"" --out ./out
  rpfcli export-xml dlc.rpf ""*.ydd"" --out ./xml --json
  rpfcli export-audio dlc.rpf ""*.awc"" --out ./audio --json
  rpfcli fullfix ""C:\packs"" ""C:\more-packs""

EXIT CODES: 0 ok, 1 usage, 2 keys/decrypt, 3 not found, 4 failed.");
        }
    }
}
