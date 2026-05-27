# RPF Explorer

[![License: MIT](https://img.shields.io/badge/License-MIT-blue.svg)](LICENSE)

A custom **GTA V RPF Explorer** based on [CodeWalker](https://github.com/dexyfex/CodeWalker) with additional features for viewing and editing `.rpf` archives, Model Viewer, RPF Unlock (ONYX), and Archive Fix.

## Features

- **RPF Browser** — Navigate and extract GTA V RPF archives
- **Model Viewer** — 3D model preview with shaders
- **RPF Unlock** — ONYX RPF Utility integration for protected archives
- **Archive Fix** — Repair corrupted GTA V archives

## Quick Start (Windows)

1. Install [.NET SDK](https://dotnet.microsoft.com/download)
2. Clone the repository
3. Run `build.bat`
4. A portable `RPFExplorer` folder will appear on your Desktop
5. Launch `CodeWalker RPF Explorer.exe` and point it to your GTA V folder

For development: run `run-dev.bat` for a Debug build from `src\`.

## Portable Build Contents

| Folder / File | Purpose |
|---------------|---------|
| `CodeWalker RPF Explorer.exe` | Main application |
| `lib\` | Dependencies (.dll) |
| `icons\` | File tree icons (OpenIV-style) |
| `Shaders\` | Compiled shaders for Model Viewer |
| `archive-fix\` | ArchiveFix + crypto keys |
| `onyx\` | ONYX RPF Utility (unlock) |
| `localization\` | UI localization |

## Repository Structure

```
rpf-explorer/
├── build.bat              # Portable build → Desktop\RPFExplorer
├── run-dev.bat            # Debug build for development
├── build/Build-Portable.ps1
└── src/
    ├── CodeWalker.sln
    ├── assets/            # icons, archive-fix, onyx
    ├── Shaders/           # *.cso for rendering
    └── CodeWalker*.csproj
```

## Requirements

- Windows 10+
- .NET SDK (for building)

## Third-Party Components

- **CodeWalker** — [dexyfex/CodeWalker](https://github.com/dexyfex/CodeWalker) (MIT)
- **ArchiveFix / GTAToolkit** — `src/assets/archive-fix`
- **ONYX RPF Utility** — `src/assets/onyx` by mirz
- **Explorer icons** — OpenIV-style icon pack

See [NOTICE.md](NOTICE.md) for details.

## License

See [LICENSE](LICENSE). Derivative works must follow upstream CodeWalker license terms.

## Disclaimer

This tool is intended for modding game data you legally own. Use responsibly.
