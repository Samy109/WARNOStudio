# WARNO Studio

A ground-up **.NET + Avalonia** desktop studio for WARNO modding built around one cohesive concept: **a Mod Project**.

Instead of five separate tools with separate outputs, every project is a single mod composed of optional layers:

1. **Base & Sources** — Start from Vanilla WARNO or layer installed Workshop/local mods in priority order (with auto version migration).
2. **Units & Data** — Unified **Simple Rules** (friendly balance tweaks) and **Advanced NDF** (direct property overrides) targeting the same mod.
3. **Maps & Scenarios** — Skirmish mode conversions (Conquest ↔ Destruction) and zone tuning bundled into the mod.
4. **AI & Match Logic** — Optional single-player runtime graphs powered by `WarnoModLoader` (clearly badged so multiplayer-safe mods stay clean).
5. **Review & Build** — One unified build plan, SDK compilation, verification, and activation pipeline.

## Solution Layout

| Project | Responsibility |
| :--- | :--- |
| `src/WarnoStudio.Core` | Unified `ModProject` schema, layer models, `ProjectStore`, and `BuildPlanner` |
| `src/WarnoStudio.Ndf` | NDF text tokenizer, AST, recursive-descent parser, and deterministic writer |
| `src/WarnoStudio.Warno` | Windows Steam/Registry `WarnoLocator`, `IniDocument`, and `ModScanner` |
| `src/WarnoStudio.App` | Avalonia 11 Fluent desktop UI (MVVM via `CommunityToolkit.Mvvm`) |
| `tests/WarnoStudio.Tests` | xUnit test suite |

## Building & Running

```powershell
dotnet build
dotnet test
dotnet run --project src/WarnoStudio.App
```
