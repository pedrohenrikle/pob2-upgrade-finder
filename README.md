# PoB2 Upgrade Finder

Local Windows web application (`.NET 10` ASP.NET Core + WinForms system tray host) that runs the **Path of Building Community (PoE2)** LuaJIT engine (`lua51.dll`) installed on your PC to find and optimize real Path of Exile 2 trade upgrades.

## Features

- **Exact PoB2 calculations (XML-only):** Loads saved `.xml` builds automatically from your PoB2 `Builds` folder (or via XML paste/upload), preserving all configs, buffs, and enemy settings. No app login required.
- **Weapon Set I & II and full class support:** Detects your equipped item categories dynamically (bows, quivers, daggers, traps, wands, staves, shields, etc.) and evaluates Weapon Set II items against Set II skills.
- **Smart skill & attribute handling:** Separates item-granted skills from socketed gems (avoiding bogus duplicate gem requirements from PoB2 XML exports), shows per-item `Str/Dex/Int` contributions on hover, tracks requirements across combos, and includes an optional attribute respec toggle.
- **Gear, Jewels, Flasks & Charms:** Scans core equipment plus all unlocked Jewel sockets (passive tree and item sockets), Life/Mana Flasks, and up to 3 Charm slots (optional utility scoring).
- **Crafting Simulator with live pricing:** Evaluates upgrades including **Artificer's Orbs** (missing natural sockets), **Runes**, **Soul Cores** (respecting `limit = 1` and item restrictions), **20% Quality** (`Whetstone` / `Armourer's Scrap` / `Arcanist's Etcher`), and optional **Vaal Orb** (`+1 socket`, RNG — 1-attempt cost, disabled by default). Uses live market prices so a cheaper base + craft beats an overpriced ready-made item when total cost is better.
- **Live Trade2 integration:** Queries the official PoE2 Trade2 API (`api/trade2`) with local caching, rate-limit protection, multi-currency conversion (Exalted, Chaos, Divine, etc.), total **Gold Fee** calculation per combo, and exact-listing availability verification links.
- **System Tray & Auto-Updater:** Runs as a console-free Windows GUI app (`WinExe`) in the system tray (left-click to open the browser, right-click for quick actions or exit). Checks GitHub Releases for updates automatically with one-click in-app updating.

## Quick Start (Portable Release)

1. Install **Path of Building Community (PoE2)** on Windows.
2. Download `PoB2UpgradeFinder.zip` from [GitHub Releases](https://github.com/pedrohenrikle/pob2-upgrade-finder/releases/latest).
3. Extract it to a folder and run `PoB2UpgradeFinder.exe` (no .NET SDK required).

The app starts in the system tray and opens automatically at `http://127.0.0.1:5080`. Future updates appear as an **Update** button in the top bar.

## Build from Source

Requires the **.NET 10 SDK** on Windows x64:

```powershell
# Run in development
dotnet run

# Build portable single-file executable
dotnet publish -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -o .\dist\PoB2UpgradeFinder
```

## Configuration & User Data

All app configuration, trade caches, and temporary files are isolated in:

```text
%LOCALAPPDATA%\PoB2UpgradeFinder\
  ├── config.json
  ├── cache\
  └── tmp\
```

No files inside your Path of Building 2 installation or `Documents\Path of Building (PoE2)` directory are ever modified.
