# WARNO Studio

A unified Windows desktop studio for **WARNO** modding built from the ground up in **.NET + Avalonia**.

**[Download the latest release](https://github.com/Samy109/WARNOStudio/releases/latest)** — self-contained Windows x64 zip; no .NET runtime installation required.

Instead of five disconnected tools with separate outputs, **WARNO Studio** is built around one unifying concept: **a Mod Project**. Every project compiles into a single WARNO mod composed of five cohesive layers:

1. **Base & Sources** — Start from Vanilla WARNO, or layer installed Steam Workshop and local SDK mods in priority order with SHA-256 delta analysis, 3-way text NDF merging, full binary `EUG0/CNDF` (`.txn` / `.ndfbin`) semantic 3-way merging, and automatic cross-revision Workshop mod rebasing.
2. **Units & Data** — Unified **Simple Rules** (plain-English balance rules with live before/after WARNO previews) and **Advanced NDF** (live NDF file browser, unit card portraits, direct property overrides, complete unit creator with synchronized GUIDs, and cross-file integrity checker).
3. **Maps & Scenarios** — Scan installed WARNO skirmish maps, convert Conquest ↔ Destruction, customize lobby names and player slots, and tune per-zone command points read from `*_Details.dat`.
4. **Runtime Mod Loader** — Visual 2D node-graph workbench for the full **[WarnoModLoader](https://github.com/Samy109/WarnoModLoader)** runtime framework in plain English (`When` / `If` / `Do` / `Game Rules` plus all 84 game hooks from `events.tsv`), `.wmlgraph` export, safe DLL install/uninstall, and an in-app game log viewer.
5. **Review & Build** — One unified build plan, Eugen SDK execution (`CreateNewMod.py` / `GenerateMod.py`), atomic staging with rollback protection, and automatic WARNO mod activation.

---

## Download & Quick Start

1. Download `WARNO-Studio-win-x64.zip` from the **[latest release](https://github.com/Samy109/WARNOStudio/releases/latest)**.
2. Extract anywhere and run `WarnoStudio.App.exe`.
3. WARNO Studio automatically detects your Steam WARNO installation and installed Workshop / local SDK mods (or you can point it to any custom WARNO folder with **Set Folder**).
4. Click **+ New Mod Project** to start from Vanilla, or **Quick Combine** to layer existing mods immediately.

> **Requirements:** Windows 10/11 (x64) and a local WARNO installation. Building SDK mods requires Python 3 on your PC (WARNO's `CreateNewMod.py` / `GenerateMod.py` scripts use Python 3).

---

## Screens & Features

### Home — Mod Library & Workspace

Manage all your `.warnoproject.json` projects alongside every installed Steam Workshop and local editable SDK mod on your machine.

- **Automatic Steam/Registry WARNO detection** plus a manual folder picker fallback (**Set Folder**).
- **Native Windows Import / Export** for sharing whole `.warnoproject.json` projects in one click.
- **Check Outdated & Update Outdated:** Finds everything a WARNO patch left behind and updates it:
  - **Your SDK mods in `WARNO\Mods`** whose `base.zip` is older than the game's (the ones Eugen's GenerateMod rejects with "Mod outdated"). Each is backed up to `Documents\WARNO Studio\Backups`, then its changes are re-applied onto the current game files. Where the mod and the patch changed the same value, the mod's value is kept, and no conflict markers are left behind.
  - **Modpacks built by WARNO Studio**, which are rebuilt on the new SDK base with your profile re-applied.
  - **Compiled Workshop sources built for an older WARNO**, which are rebased at build time against that version's game data from `Data\PC\<revision>`. Anything the patch deleted but the mod still uses is kept. A mod whose version is no longer on disk is reported by name.
- **Use in WARNO:** Makes an already built project the active mod without rebuilding it. WARNO tells mods apart in a lobby by Workshop ID, and every mod that was never uploaded has ID 0, so only one of them can be in its mod folder at a time. Whenever Studio builds or activates a mod, other generated mods with the same ID are moved to `Saved Games\EugenSystems\WARNO\mod-set-aside` (never deleted), and this button brings yours back.
- **Clean Built:** Removes a built mod from `WARNO\Mods`, `Saved Games\EugenSystems\WARNO\mod`, and `ActivatedMods` in one click.

![Home — Mod Library & Workspace](docs/screenshots/home.png)

---

### 1. Base & Sources (Mod Combining & Conflict Inspector)

Start from Vanilla WARNO or stack multiple installed mods in priority order (top wins conflicts).

- **Analyze Merge Plan** scans every source mod using SHA-256 deltas against `base.zip` (for editable SDK mods) and runtime folders (`Gen`, `GameData`, `CommonData`, `DatasMap`, `DecorsSets`, `Maps`, `Scenarios`) for Workshop mods.
- **3-Way NDF Merging:** When multiple editable mods modify the same `.ndf` file, independent property edits are preserved and only same-property conflicts fall back to priority order.
- **Full Binary `EUG0/CNDF` (`.txn` / `.ndfbin`) Semantic 3-Way Merging & Rebasing:** Pure-C# binary NDF decompiler, compiler, and object/property/map/list-level 3-way merger (verified on all 168 live WARNO `Transactions.dat` databases) with `.dbg` preservation, `TPoolModel` Required-first ordering, and automatic cross-revision Workshop mod rebasing (`VersionMigrationService` learns removed properties & class renames across WARNO patches).
- **Dedicated Clickable Conflict Table:** Filter by file/mod name or toggle **Conflicts & 3-way merges only**, click any row to inspect the winning mod and competing mods, and click **Promote Competing Mod to #1** to flip priority and re-analyze in one click.

![1. Base & Sources — Mod Stack and Merge Plan Inspector](docs/screenshots/sources.png)

---

### 2. Units & Data — Simple Rules

Author custom balance rules without touching raw NDF syntax, or load a 1-click preset and customize it.

- Target any WARNO `.ndf` file (`TacticalUnits.ndf`, `Ammunition.ndf`, `AmmunitionMissiles.ndf`, `WeaponDescriptor.ndf`, `BuildingDescriptors.ndf`, or any of the 4,900+ NDF files in WARNO's `base.zip`).
- Filter by unit tag/name (e.g. `Tank`, `Reco`, `Abrams`), target a hand-picked **Manual List** (`List:NATO Heavy Tanks`), or leave blank to edit every object in mass.
- **Import Profile / Export Profile** (`.warnorules.json`) with native Windows file dialogs to share or reuse rule sets across projects.
- **Preview Against WARNO** reads your installed `Mods\ModData\base.zip` and shows exact `OldValue → NewValue` diffs across every matched object before building.

![2. Units & Data — Simple Rules and Live WARNO Preview](docs/screenshots/data-simple.png)

---

### 2. Units & Data — Advanced NDF

Switch to **Advanced NDF** at any time to work on the exact same mod at full property depth.

- **Live NDF File Browser, Custom `.ndf` Picker & Multi-File Tabs:** Filter and open any of WARNO's 4,966 `.ndf` files from `base.zip` or browse any custom local `.ndf` file on disk into simultaneous clickable **tabs** with close buttons, view decoded in-game **unit card portraits** (`.tgv` atlases), and click **Edit** on any property to add a format-preserving override.
- **Create Complete Entity (Multi-File):** Generate template-cloned objects with synchronized fresh GUIDs across WARNO's full cross-file dependency chain (`CompleteUnit`, `MissileUnit`, `Building`, `WeaponAndEffect` — spanning `TacticalUnits.ndf`, `WeaponDescriptor`, `Ammunition`, `AmmunitionMissiles`, `MissileDescriptors`, `UniteCadavreDescriptor`, `ShowRoomUnits`, `SoundDescriptors`, `EffetsSurUnite`, `FireDescriptor`, and `SmokeDescriptor`).
- **Manual Unit / Object Lists:** Build custom hand-picked checklists of units from the NDF browser and target them directly from Simple Rules (`List:<Name>`).
- **Additive Operations:** Declaratively clone objects from templates (with fresh GUIDs), add new properties to objects, or append elements to any list property (`TagSet`, `ModulesDescriptors`, etc.).
- **Cross-File Integrity Checker:** Validates enabled rules, overrides, and detects duplicate GUIDs before compilation.

![2. Units & Data — Advanced NDF Browser and Direct Overrides](docs/screenshots/data-advanced.png)

---

### 3. Maps & Scenarios

Convert skirmish scenarios between **Conquest** and **Destruction** and bundle them into your mod.

- **Scan WARNO Maps** discovers installed skirmish scenarios from `Data\PC\<revision>\Scenarios\*_Definition.dat`.
- Customize the lobby display name, target game mode, player slots (2–20), global zone scaling (%), **Map Size** (`SIZESMA`/`SIZEMED`/`SIZELAR`), **Density** (`DENSLOW`/`DENSMED`/`DENSHIGH`), **Environment / Time of Day**, **Rivers**, and **per-zone command points** read from and patched directly into binary `CommandZone.ndfbin` / `LevelDesign.ndfbin`, then compiled via WARNO's headless generation + `AssetCooker.exe` + `DataPacker.exe`.

![3. Maps & Scenarios — Skirmish Conversion and Per-Zone Tuning](docs/screenshots/scenarios.png)

---

### 4. Runtime Mod Loader (Single Player)

Build runtime game rules, match hooks, combat effect modifiers, variables, and tactical behaviors for the full **WarnoModLoader** framework — no C++ required.

- **Plain-English Node Catalog + All 84 Game Hooks:** Start with approachable `1. When`, `2. If: Conditions`, `3. Do: Actions`, and `4. Game Rules` nodes, or toggle **Show all 84 hooks** to access every hook from `events.tsv`.
- **2D Visual Node Canvas:** Drag and arrange color-coded nodes with smooth bezier wires, click any node to edit parameters inline or delete it, and **Import / Export** standard `wmlgraph 1` `.wmlgraph` files with native Windows file pickers.
- **Safe Loader Management & Game Log:** Installs `XINPUT9_1_0.dll` + `graphs.dll` safely (never overwrites foreign DLLs or runs while `WARNO.exe` is open), includes 1-click **Remove Loader** to return to clean multiplayer, and lets you read `wml.log` right inside the app.
- Projects without enabled runtime graphs are automatically badged **Multiplayer Safe (Standard Mod)**.

![4. Runtime Mod Loader — 2D Visual Node Canvas and Node Catalog](docs/screenshots/runtime-loader.png)

---

### 5. Review & Build

One unified build pipeline for every active layer of your project.

- Displays the ordered build plan across Base, Units & Data, Maps & Scenarios, Runtime Mod Loader, SDK Compile, and Activation.
- Runs Eugen's `CreateNewMod.py` and `GenerateMod.py` with live streaming stdout/stderr logs, preserves untouched originals in `warnostudio-originals/` so rebuilds never compound, stages combined Workshop payloads atomically with rollback safety, and activates your mod in `Saved Games\EugenSystems\WARNO\mod\Config.ini` while deactivating conflicting or contained mods.

![5. Review & Build — Unified Pipeline and Live SDK Output Log](docs/screenshots/build.png)

---

## Solution Architecture

| Project | Responsibility |
| :--- | :--- |
| `src/WarnoStudio.Core` | Unified `ModProject` schema, layer models, atomic JSON `ProjectStore`, `BuildPlanner`, `RuntimeNodeCatalog`, and `WmlGraphSerializer` (`wmlgraph 1`) |
| `src/WarnoStudio.Ndf` | 100%-coverage NDF text tokenizer, AST, parser/writer (verified on all 4,966 vanilla `.ndf` files), `NdfPatcher`, `NdfThreeWayMerger`, `EntityCreatorService`, `CrossFileIntegrityChecker`, and full binary `EUG0/CNDF` (`.txn` / `.ndfbin`) codec (`NdfBinaryCodec`) + semantic 3-way merger (`NdfBinarySemanticMerger`) |
| `src/WarnoStudio.Warno` | Windows Steam/Registry `WarnoLocator`, `IniDocument`, `ModScanner`, `EdatArchive` (v2/v3), `VanillaArchive`, `SourceDeltaAnalyzer`, `MergePlannerService`, `ModRebaserService`, `VersionMigrationService`, `UnitPictureAtlas`, `ScenarioScanner`/`ScenarioBuilder`, `RuntimeLoaderService`, `ActivatedModsService`, and `ModBuilderService` |
| `src/WarnoStudio.App` | Avalonia 11 Fluent desktop UI (MVVM via `CommunityToolkit.Mvvm`), custom 2D `NodeCanvasControl`, and bundled `WarnoModLoader` assets |
| `tests/WarnoStudio.Tests` | xUnit suite for the patcher, text/binary mergers, integrity checks and core services (not part of the release) |

---

## Building from Source

Requires the **.NET SDK** (`.NET 11.0` / Windows x64).

```powershell
# Build
dotnet build

# Run the unit tests
dotnet test tests/WarnoStudio.Tests

# Launch the desktop app
dotnet run --project src/WarnoStudio.App

# Build a self-contained Windows x64 release zip (no .NET install required for end users).
# Only the app project is published; the test projects never ship.
powershell -ExecutionPolicy Bypass -File .\publish.ps1
```

To regenerate all documentation screenshots automatically:

```powershell
dotnet run --project src/WarnoStudio.App -- --capture-screenshots docs/screenshots
```

---

## Troubleshooting

- **WARNO isn't detected automatically:** Enter the folder containing `WARNO.exe` in the top-right box on the Home screen and click **Set Folder**.
- **SDK build says Python 3 is missing:** Install Python 3 from [python.org](https://www.python.org/) (tick *"Add python.exe to PATH"*) and retry.
- **Multiplayer compatibility:** Keep **Enable Runtime Mod Loader graphs** unchecked (and use **Remove Loader** if previously installed) to ensure your mod stays 100% multiplayer-safe.

---

## License & Credits

- **WARNO Studio** is licensed under the **[MIT License](LICENSE)**.
- Bundled **[WarnoModLoader](https://github.com/Samy109/WarnoModLoader)** binaries in `src/WarnoStudio.App/Assets/wml/` are licensed under **GPL-3.0** (see `LICENSE-WarnoModLoader.txt`).
- WARNO, its NDF/EDAT formats, and its Mod SDK are made by **Eugen Systems**. Every Workshop or local mod you combine remains the work of its original author.
