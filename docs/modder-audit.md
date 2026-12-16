# WARNO Studio modder workflow review

16 December 2026 · commit `ee98fee` · Windows · .NET SDK 11.0.100

**Release recommendation — hold builds that write to existing mod directories.** The strongest evidence is loss of unrelated files under normal operations, including Clean Built and a failed activation. The most widespread gameplay risk is silent over-selection. Fixing the stale unit path alone would expose that problem to every user of Tank Health.

[Complete run log](modder-audit-results.txt) · [Main audit](../tests/ModderAudit/Program.cs) · [Editor command checks](../tests/ModderAudit/EditorChecks.cs) · [Build and merge checks](../tests/ModderAudit/BuildChecks.cs)

## What ran

| Run | Outcome | What that establishes |
|---|---|---|
| Solution build, existing dependency cache | Succeeded with a NU1903 warning for Tmds.DBus.Protocol 0.20.0 | Buildability only. Assess the package warning separately. |
| Existing xUnit suite | 21 passed | Existing examples still work. The sandbox test host timed out, so the successful run used the native runner outside it. |
| Standalone audit | **155 checks, 45 passed, 110 failed** | Expected behaviors, including negative cases and policy choices. Several failures share one cause. |
| Installed data | 4,966 NDF entries, 3,381 exported units, 151 skirmish scenarios | Read-only measurements for this installation. Latest numeric PC directory 217301. |

Archive SHA-256 `C1582C2255C1003635D94CC1EE1069B59B679CF21094FDA29B48C1BFE5F8E51F`. The review used the local SDK and repository. No game assets are included. The installed game, active configuration and user projects were never used as test write targets. Temporary builds used throwaway files, including inert text fixtures for loader copies. Editor checks invoke view-model commands with a stub file picker. Build checks invoke two private staging methods and restore via reflection to isolate them from Eugen's tools.

**Evidence key** — **T** reproduced in an isolated test, **SDK** measured on installed data, **S** established by reading a code path, **D** depends on the intended contract. A failing check is a prompt to inspect that behavior. For example, rounding, category definitions, accepted INI dialects and duplicate display names need explicit product decisions. There are no estimates here of in-game crash rates.

## First priority — protect modders' work

| ID | Evidence | Trigger and observed consequence | Source and acceptance test |
|---|---|---|---|
| P01 | T | Give a project the name of an independently installed local mod. Clean Built deletes that saved directory and removes its activation entry. An SDK marker naming a different project also passes the deletion check. | [ModMaintenanceService.DeleteBuiltMod](../src/WarnoStudio.Warno/ModMaintenanceService.cs), [HomeViewModel](../src/WarnoStudio.App/ViewModels/HomeViewModel.cs). Require ownership of each artifact by full project ID before deactivation or deletion. Preserve unknown outputs. |
| P02 | T | A compiled combine targeting a pre-existing saved folder removed an unrelated sentinel file. Imported projects get fresh IDs but retain names. Punctuation removal and the blank-name fallback create additional collisions. | [ModBuilderService](../src/WarnoStudio.Warno/ModBuilderService.cs) lines 180–302 and SanitizeModName. Check ownership before staging and before promotion. Reject output paths shared with a source. |
| P03 | T | Lock the activation INI after preparing a prior output. Promotion succeeds, the old backup is deleted, activation fails, and the prior output is gone. | Same file, lines 280–302. Keep the previous output and configuration until activation succeeds. Test failures after each move and write. |
| P04 | T | Choose only a missing Workshop source. Staging can write a fresh manifest and activate an empty combined mod. With some missing inputs, the result silently omits them. | Same file, ResolveCompiledPayloadRoot and compiled staging loop. Require every enabled source and a usable payload before replacing anything. |
| P05 | S | The editable build checks only marker existence. If the SDK changed and UpdateMod.py is missing, it recursively removes the working tree before attempting recreation. The replacement marker loses project identity. | Same file, lines 128–158 and 420–456. Preserve the prior tree until a replacement compiles and activates. Audit local changes before restoration. |
| P06 | T | Save two projects whose IDs begin with the same eight characters. Saving the second removes the first as a supposed rename. Delete uses the same suffix. | [ProjectStore](../src/WarnoStudio.Core/Services/ProjectStore.cs) Save/Delete. Check full identity before overwrite or cleanup. Rare with fresh random IDs, deterministic in the fixture. |
| P07 | S | Fields loaded from shared JSON are used to choose write locations. The data layer combines supplied relative filenames with mod and backup roots. Scenario names also become directories. There is no common containment check. | [ModBuilderService](../src/WarnoStudio.Warno/ModBuilderService.cs) lines 473–541, [ScenarioBuilder](../src/WarnoStudio.Warno/ScenarioBuilder.cs). Validate and confine destinations before any write. This was a code review only. |
| P08 | S | Graphs and scenario files are deployed before SDK checks and compilation. A subsequent failure can leave a partially applied project. Cancellation stops waiting for Python without explicitly stopping the child process. | ModBuilderService lines 85–106 and RunSdkScriptAsync. Stage every layer, coordinate cancellation, and test a failed compile with prior graphs present. |

**Practical consequence.** Do not use Clean Built as a way to resolve an output-name conflict. Until ownership checks exist, preserve independent backups of SDK working trees, saved mod directories, activation settings, scenarios and graphs. A successful save of a project JSON does not back up those files.

## Simple Rules — measured scope

[Preset definitions](../src/WarnoStudio.Core/Models/DataChangesLayer.cs) · [NdfPatcher](../src/WarnoStudio.Ndf/NdfPatcher.cs) · [Preview and build](../src/WarnoStudio.Warno/ModBuilderService.cs)

**All four shipped presets failed to produce a nonempty preview as configured.** Three referenced the absent `GameData/Generated/Gameplay/Gfx/UniteDescriptor.ndf`. The fourth opened Ammunition.ndf but targeted an absent property. The second run supplied the actual text of `GameData/Generated/Gameplay/TacticalUnits.ndf` to ApplyRule in memory, preserving the shipped filter, property, operation and value.

| Preset | Configured preview | Diagnostic result | Interpretation |
|---|---|---|---|
| Tank Health +25% | Missing file | 3,168 HP edits to 3,168 units | 572 Tanks, 2,596 outside that category. 81.9% of edited units were outside Tanks. |
| Faster Recon +20% | Missing file | 559 speed edits to 495 units | 482 Recons and 13 others. Multiple speed properties can exist on one unit. |
| Cheaper Units −20% | Missing file | Zero edits | All 3,381 cost entries use resource tuples inside a MAP. The patcher expects a property assignment. |
| Longer Weapon Range +15% | Zero edits | No matching key in configured file | 1,065 occurrences of MaximumRangeGRU and zero of PorteeMaximale. Separate range fields exist for different target types. |

### Why the tank rule spreads

Every unit record contained the text Tank. The first sampled air-defense record includes both `TankFlagsModuleDescriptor` and `PriceCategory = 'tank_A'`. The rule searches every line, then edits any matching numeric property. The 213 untouched records had 2 HP. A 25% increase yields 2.5, which rounds to 2, so no change is recorded. Those records were **matched** too.

| FactoryType | Records | HP edits |
|---|---:|---:|
| Infantry | 922 | 874 |
| Tanks | 572 | 572 |
| Recons | 482 | 442 |
| Planes | 437 | 436 |
| Art | 290 | 212 |
| Logistic | 268 | 267 |
| DCA | 243 | 198 |
| Helis | 167 | 167 |
| Total | 3,381 | 3,168 |

The breakdown comes from grouping the installed records by FactoryType and excluding the unchanged 2 HP rows. The actual patcher's aggregate and category checks are in the run log. Recon examples include `Descriptor_Unit_T34_85M_TCH`, whose mesh and showroom identifiers contain “reco”. A name in a related asset can select a unit.

**D — category definition.** I used Factory/Tanks and Factory/Recons as independent deck-category benchmarks. Factory membership, role, exact TagSet membership and name search answer different questions. A recon vehicle may legitimately count as armor. Decide how each preset defines membership and show that criterion in the editor. The comment and reference false positives remain demonstrable under any of these definitions.

### Filter and property failures

| ID | Evidence | Reproduction and impact | Review target |
|---|---|---|---|
| R01 | T, SDK | Add a comment containing Tank, a transport reference, a shared module, or RecoveryTime to an unrelated object. It starts matching. | MatchesFilter scans every line. Define separate name, tag and category selectors. |
| R02 | T | Tag:Tank matches AntiTank in an unrelated field. Tag:Scout matches the object name alone. Empty Tag: and Tag:All become mass edits. | ApplyRule strips the prefix before invoking the broad filter. Invalid selectors must fail closed. |
| R03 | T | A list assigned to a different file selects an identically named object here. Duplicate lists are allowed, and the first name match wins. Removing a list leaves dangling rules. | ApplyRule and StudioViewModel lines 660–713. Resolve file and persistent list identity, report ambiguity or missing references. |
| R04 | T | Two modules each have HP. Modules[1].HP edits both. Absent.HP edits both too. Advanced override of index 0 hits index 1. | Both patch methods discard everything before the last dot. Preserve actual object paths, list positions and explicit wildcards. |
| R05 | T | An alias with no body takes ownership of the following object. A comment with an opening parenthesis extends a unit into its neighbor. A quoted closing parenthesis ends one early. | FindTopLevelBlocks counts raw characters and accepts unterminated blocks. Use token boundaries. |
| R06 | T | Inline objects are skipped. Assignments inside block comments are edited. Quoted // splits a replacement in the middle of a string. Replacing a multiline list leaves its previous body behind. | PropertyAssignmentRegex works one line at a time. Only replace complete value spans. |
| R07 | T | 1e2 + 2 becomes 3e2. The parser treats the exponent as untouched suffix text. A ×1 operation on 0.00015 loses precision. | LeadingNumberRegex and TryComputeNumericUpdate. Separate supported numeric literals and defined units from expressions. Refuse ambiguous edits. |
| R08 | T, D | Integer-looking text forces integer rounding, including Set 2.25. A decimal set to 2 loses its decimal type for the next operation. 10 +25% becomes 12, while the demo shows 13. | Define field types and rounding explicitly. Test positive and negative half steps and chained rules. |
| R09 | T | NaN passes the editor's floating-point parse and the patcher. JSON persistence can then fail. Save is outside the build command's exception handler. | StudioViewModel lines 565–610 and 1349–1379. Validate finite operands and results before committing the edit. |
| R10 | T | An unchanged override reports an edit. An unmatched rule changes mixed line endings. Every operation rewrites its file even with zero edits. | SplitLines and ApplyAllDataChangesToMod. Require byte stability for no-ops and separate match counts from change counts. |
| R11 | T | Previewing the same file with forward and backward separators starts two independent edit histories. | GetOrLoad caches raw paths while the archive normalizes them. Use one canonical file key. |
| R12 | T | Vanilla HP 10, editable source HP 20, then Add 2. Preview reports 10 → 12. Staging actually produces 22. | PreviewDataChanges always starts from vanilla. Preview the effective source stack, and label any vanilla-only preview. |
| R13 | T | Combining a Workshop source with a balance rule succeeds while the staged value stays at 10. The plan included the edit. Overrides and additives follow the same early return. | ModBuilderService lines 113–123. Block incompatible combinations or show an explicit excluded-layer plan before writing. |
| R14 | S | Preview displays only the first 150 edits. The text mentions the limit, but no next page exposes the rest. Later rules can disappear entirely from the visible sample. | StudioViewModel lines 788–823. Show per-rule and per-category totals, affected object counts, skipped reasons and a full export. |

**Existing test blind spot.** The direct-override test in [CoreAndNdfTests](../tests/WarnoStudio.Tests/CoreAndNdfTests.cs) lines 171–199 requests ModulesDescriptors[*].MaxSpeedInKmph on a fixture containing only a top-level scalar. It requires the missing path to succeed. The tank test uses a name containing Tank and a clean infantry object. Both pass while the real scope is wrong. Keep explicit leaf targeting available, and define missing-path behavior before changing that older expectation.

## Advanced editor, profiles and entity creation

[StudioViewModel](../src/WarnoStudio.App/ViewModels/StudioViewModel.cs) · [StudioView](../src/WarnoStudio.App/Views/StudioView.axaml) · [EntityCreatorService](../src/WarnoStudio.Ndf/EntityCreatorService.cs) · [CrossFileIntegrityChecker](../src/WarnoStudio.Ndf/CrossFileIntegrityChecker.cs)

| ID | Evidence | What goes wrong | Acceptance criterion |
|---|---|---|---|
| E01 | T | Export a profile with a named list, a clone, a rule and an override. Import through the editor. Only the rule and override arrive. A list rule may silently bind to a different existing list. | ImportDataProfileAsync lines 1092–1113 should import all collections together and remap references, or reject conflicts without partial changes. |
| E02 | T | Edit a rule, remove it, then add a new one. The command updates the detached object, finds no collection index and reports success. | Clear edit state on removal. Verify the resulting project and the UI collection after each transition. |
| E03 | T | Load Units, then a missing file, then search Scout. Old results return while the new filename remains selected. | Clear the cached document and selection at load start. Associate the displayed document with the successful load path. |
| E04 | T, S | MAP entries and primitive list members are absent from the flattened property view. Command points are inaccessible through this path. | FlattenProperties lines 1415–1446 must represent tuples, map keys and list indices as editable, addressable values. |
| E05 | SDK, S | Both selectors use five hard-coded files, one missing. The archive lists 4,966 NDF entries. Search returns at most 200 matches. | Bind to the installed catalog, retain common shortcuts and expose paging and exact identifiers. |
| E06 | T | Append to TagSet when OtherTagSet comes first. The latter is modified. A trailing comma becomes two commas. A quoted bracket or nested list redirects insertion. | ApplyAdditive should identify one exact list, use its balanced closing delimiter and validate the resulting syntax. |
| E07 | T | Add Property duplicates an existing key. Cloning Scout of type TScout as New renames the type TNew because the entire header is replaced. | Validate duplicate keys and replace only the declaration's name token. |
| E08 | T, S | Generated operations do not establish references from the new unit to the new weapon or from that weapon to its new ammo. The clone method changes the declaration and DescriptorId, leaving template references intact. | Parse the resulting files and follow every dependency from the new root. Count reachable objects, not just generated operations. |
| E09 | SDK | Default templates unresolved by archetype — CompleteUnit 4/5, MissileUnit 6/7, Building 2/2, WeaponAndEffect 1/2. This uses the UI's default unit and weapon text, with standard optional files enabled. | Require the requested templates to exist before appending anything. Use archetype-specific defaults and derive dependent names from actual references. |
| E10 | SDK, S | Unit, cadavre and showroom paths are absent. The default ammo name is normalized to Ammo_120mmM256, absent from Ammunition.ndf. The weapon template exists. The optional effects path points under Gfx while the archive has Effects. | Resolve paths and names by SDK revision. Validate the unit cost MAP and actual range fields before reporting success. |
| E11 | S | Missing additive files are skipped during staging. Missing rule/override files throw. A missing template in an existing file produces zero edits. The editor says “Created” when it only queued instructions. | Preflight all required operations together. Report planned, applied, unresolved and skipped dependencies separately. |
| E12 | T | The integrity checker reports success for unresolved lists and duplicate clone GUIDs. It flags two references to the same parent GUID as duplicate definitions. | Separate definitions and references, examine enabled additions, and resolve targets against effective files. |
| E13 | T | Truncated input ending at an equals sign raises ArgumentOutOfRangeException. A scalar alias becomes an empty object when written back. | [NdfParser](../src/WarnoStudio.Ndf/NdfParser.cs) ParsePrimaryValue and [NdfWriter](../src/WarnoStudio.Ndf/NdfWriter.cs) WriteObject need EOF handling and distinct alias representation. |
| E14 | SDK | All 3,381 exports were counted by the parser. The portrait index had eight keys. None of the actual ButtonTexture values returned an image. | [UnitPictureAtlas](../src/WarnoStudio.Warno/UnitPictureAtlas.cs) indexes page stems with full-page coordinates. Verify texture-to-page mapping and a known nonempty crop. |
| E15 | S | Blueprint creation uses numeric fallback values on bad input. Coalition is supplied as NATO and the generator never consumes the field. | Show invalid inputs and unsupported fields explicitly. Verify faction and other inherited attributes after generation. |

## Combining mods, verification and maintenance

[NdfThreeWayMerger](../src/WarnoStudio.Ndf/NdfThreeWayMerger.cs) · [MergePlannerService](../src/WarnoStudio.Warno/MergePlannerService.cs) · [ModBuilderService](../src/WarnoStudio.Warno/ModBuilderService.cs) · [BinaryNdfMerger](../src/WarnoStudio.Ndf/Binary/BinaryNdfMerger.cs) · [ModRebaserService](../src/WarnoStudio.Warno/ModRebaserService.cs)

| ID | Evidence | What goes wrong | Acceptance criterion |
|---|---|---|---|
| M01 | T | A lower-priority mod adds or deletes an entire object or a scalar property. None of the four changes survive. Changes to primitive list items also disappear. | ExtractScalarChanges considers only modified keys. Model additions, deletions and collections or report unsupported changes as conflicts. |
| M02 | T | A change to the first of two identical module property names is lost. A change to the second propagates to both. Independent edits to opposite modules fail to compose. | CollectScalars indexes by object and leaf. Use stable module identity and path, and explicitly handle reordered modules. |
| M03 | T | SourceDeltaAnalyzer correctly detects a removed file. Planner and builder both skip the deletion. A project can therefore show a clean plan and keep a file the source removed. | Include deletion decisions in planning, conflicts, staging and rollback. |
| M04 | T | Apply a source that introduces Added.ndf, remove that source, restore originals. Added.ndf survives because it never had a backup. | Record additions in a per-build manifest. A rebuild after deselection should equal a fresh build. |
| M05 | S | For two mods adding the same new NDF, the second pass can back up the first mod's addition as “vanilla”. Subsequent restores then retain it. | Distinguish absence, true vanilla content and higher-priority additions in ApplyEditableSourceMods. |
| M06 | S | Mixed builds can substitute a local mod's previously compiled Saved Games output for its current editable source. The analyzer inspected the editable delta. If no saved output exists, the raw source directory becomes the payload fallback. | Plan and build must resolve the same input snapshot. Require current compiled inputs or an explicit compilation stage. |
| M07 | T | Binary merge only inspects tags shared by both inputs. A secondary-only EXTR chunk was omitted from differing chunks and notes, even while the common chunk matched. | Compare the union of tags, log discarded chunks and reject unsupported structural changes. |
| M08 | T | A database with an out-of-range table-of-contents pointer counted as verified. A truncated signature was skipped and verification returned normally. | [NdfBinaryContainer](../src/WarnoStudio.Ndf/Binary/NdfBinaryContainer.cs) ParseToc returns an empty map. Validate expected content, bounds, record counts and required entries before promotion. |
| M09 | S | Equal-length chunk copying has no check for dependencies between string, object, type or property tables. A decompressible container alone does not establish referential integrity. | Exercise real cross-chunk references and reject merges with incompatible indices. No in-game corruption was inferred from this code alone. |
| M10 | S | InspectForRebase finds a historical archive and emits a migration note, but the merge requests the installed revision. A single compiled source is simply copied. The manifest stamps the installed revision and combines existing Config entries. | Demonstrate an old-base diff replayed onto the new base. Distinguish revision stamping from successful migration. |
| M11 | T, S | Empty and scenario-only plans promise SDK operations. The builder rejects empty projects and returns before compilation for scenario-only projects. The planner advertises double-load headless verification and SHA-256 staging without corresponding execution for every branch. | Generate the plan from the executable steps. Report what actually ran and which outputs were checked. |
| M12 | S | AutoMigrateOlderVersions changes wording in BuildPlanner. The actual patch migration and rebase path do not consult that choice. | Test the same outdated input with both settings and verify the resulting actions. |
| M13 | T | Maintenance misses changed source payloads if Config.ini is unchanged. An active project edit alone also has no comparison against the last built profile. | Compare a build manifest containing the project inputs, revision, source identities and payload hashes. |
| M14 | T | Two Workshop subscriptions with different IDs and the same display name cannot both enter the editor. | AddSourceMod compares ModName. Identify Workshop inputs by ID and editable inputs by normalized path. |
| M15 | T | A numeric Workshop ID in legacy JSON causes GetString to throw. The outer catch returns the already-read prefix. A three-source test imported only the first source. | [LegacyCombinedModImporter](../src/WarnoStudio.Warno/LegacyCombinedModImporter.cs) should normalize IDs or reject the record with an item-specific error. |
| M16 | T, D | A revision followed by a semicolon comment falls back to the default integer. | [IniDocument](../src/WarnoStudio.Warno/IniDocument.cs) retains the comment. Decide which fields accept inline comments and preserve quoted text. |
| M17 | T | When a config lacks ActivatedMods and ends in another section, the service appends the key under that section. Its own regex can still read the misplaced key. | [ActivatedModsService](../src/WarnoStudio.Warno/ActivatedModsService.cs) should insert it within General, preserve comments and atomically replace the file. |
| M18 | S | Batch update discards the build log callback, then replaces the detailed failure with a count pointing the user to a log that was never collected. Each rebuild invokes activation. | [HomeViewModel](../src/WarnoStudio.App/ViewModels/HomeViewModel.cs) lines 202–243. Persist per-project results and preserve the user's chosen active set across maintenance. |

**What worked in these tests.** Simple scalar merging, same-property priority reporting, unmodified-file detection, restoring an existing original, source reordering, compatible activation retention, literal LZ4 decoding, binary vanilla preference, equal-size disjoint synthetic chunks and same-chunk priority passed. Those tests do not verify a complete compiled game database.

## Maps and scenarios

[ScenarioScanner](../src/WarnoStudio.Warno/ScenarioScanner.cs) · [ScenarioBuilder](../src/WarnoStudio.Warno/ScenarioBuilder.cs) · [StudioViewModel](../src/WarnoStudio.App/ViewModels/StudioViewModel.cs) lines 385–398 and 921–952

| ID | Evidence | What goes wrong | Acceptance criterion |
|---|---|---|---|
| S01 | SDK | 151 definitions discovered. Zero paired details files. Matching filenames existed for 128 scenarios in other revisions, and direct calls returned candidate zone strings for all 128. | Resolve the latest applicable definition and compatible details independently. Verify revision compatibility before using older assets. |
| S02 | SDK, D | All 151 names had explicit player variants. 101 defaults differed from the sum of the vs counts. For example, a 2x2 map with a 1vs1 variant gets four slots. | GuessSlots reads the first grid. Prefer explicit player metadata, then variant, then grid. Confirm which modes allow intentional overrides. |
| S03 | T | Destination contains DEST. The scanner classifies the map without a separate mode tag, and conversion can replace part of the map name. | Require delimited mode tokens and preserve the remaining name exactly. |
| S04 | S | ReadZones searches string-table entries for Zone or Command, assigns two points to every candidate and stops at 24. Errors become an empty list. | Prove each entry is a playable zone and read its original value. A positive string match is insufficient evidence. |
| S05 | T | Adding without a selection fabricates a Death Row source. Adding variants of one selected map produces the same output name. | Require a real source and a unique destination per variant. Test two player counts in the same project. |
| S06 | S | SuggestedConvertedName uses OtherMode even when the user changes the target. Generation writes MapPack.ndf and LobbyName.txt. No datapacker invocation, source asset copy or package inclusion follows. | Derive names from the selected mode, verify generated assets and report descriptor-only output accurately. |
| S07 | S | Scale formatting follows current culture and the scenario name is inserted directly into an identifier and quoted text. The output directory is reused on duplicate names. | Test decimal-comma locales, quotes, whitespace and duplicate destinations. Keep identifiers and display strings distinct. |

## Runtime graphs and project lifecycle

[RuntimeLoaderService](../src/WarnoStudio.Warno/RuntimeLoaderService.cs) · [WmlGraphSerializer](../src/WarnoStudio.Core/Services/WmlGraphSerializer.cs) · [RuntimeNodeCatalog](../src/WarnoStudio.Core/Services/RuntimeNodeCatalog.cs) · [NodeCanvasControl](../src/WarnoStudio.App/Views/NodeCanvasControl.cs)

| ID | Evidence | What goes wrong | Acceptance criterion |
|---|---|---|---|
| G01 | T | Two enabled graphs with the same title produce one file. Sanitized title collisions have the same outcome. | Use stable graph IDs. Validate filenames before removing old deployments. |
| G02 | S | Turning off the runtime layer or disabling the final graph makes the builder skip deployment. Old graph files remain. Switching projects only clears files sharing the new project's prefix. | Reconcile deployed graphs when changing projects or disabling the layer. Check actual loader state before claiming a clean configuration. |
| G03 | S | The installer protects an existing unmarked input DLL but can overwrite a pre-existing graphs.dll. Uninstall removes only the input DLL and marker. It reports a clean state while graph and plugin files remain. | Track installed files and prior ownership. Verify cleanup against a pre-install inventory and avoid blanket compatibility assurances. |
| G04 | T | Duplicate node IDs and dangling links are accepted silently. Links preceding nodes are discarded in one-pass parsing. A node parameter named x is consumed as layout data on reimport. | Validate IDs and resolve edges after parsing all nodes. Reserve coordinate keys explicitly or separate parameter namespaces. |
| G05 | S | Canvas wiring uses the same then/exec ports for every pair, including value nodes. Imported alternate ports render at the same endpoints. Pair-only duplicate detection prevents distinct parallel links. | Represent port definitions, validate compatibility and preserve the identity of each connection. |
| G06 | S | The early-air-strike template contains a generator hook, a time check and a block action. The graph contains no air-strike selector. The event logger description mentions ticks and unit events but its graph only uses Engine_Init. | Verify actual hook contracts and scope in a supported single-player test. The review did not execute these hooks. |
| G07 | T | Disabling the whole runtime layer still counts its enabled graphs in TotalChangeCount. Disabled sources are counted unconditionally too. | [ModProject](../src/WarnoStudio.Core/Models/ModProject.cs) and BuildPlanner should share enabled-item semantics. |
| G08 | T | Empty JSON objects import as valid projects or empty profiles. A project and profile can be confused by the generic JSON picker. No schema migration check runs on import. | Validate document type, required collections and supported version before saving. |
| G09 | S | ProjectStore.LoadAll suppresses every load error. Home's invalid manual path branch marks detection false without clearing the previously detected path. | Show which files were skipped. Treat the effective installation path as a single consistent state. |
| G10 | S | Rule and graph enabled flags are plain properties. Toggling a row does not itself invalidate preview or refresh plan state. Entering Build refreshes the plan, but prior preview rows can still look current. | Tie preview and plan to a project revision. Invalidate both when inputs change. |

The catalog loaded all 84 bundled hooks. All three starter templates used existing catalog entries and preserved their link counts on export/import. The Easy Builder produced a three-node chain and deleting the middle node cleared both links. Graph names containing quotes and backslashes survived roundtrip. Runtime semantics remain unverified.

## Recommended order for a future fix pass

1. **Protect files first.** Gate writes by ownership, confine output paths, reject missing inputs, and keep backups until activation commits. Require P01–P08 to pass using disposable folders.
2. **Make the target set inspectable.** Resolve paths against the installed archive. Define selector semantics, exact property paths, supported numeric types and a policy for zero matches. Resolve R01–R14 before shipping a path-only patch.
3. **Unify preview and build.** Stage the same snapshot for both. Compare planned edits, actual staged diffs and a clean rebuild byte for byte. Include removed sources and missing files.
4. **Stop partial imports and merges.** Validate all dependencies, support structural changes explicitly and show conflicts for unsupported cases. Roundtrip a project and its profile through the editor commands.
5. **Verify delivery claims.** Check scenario packaging, entity reachability, loader deployment state and revision migration with representative installations before treating generated files as playable mods.

## Reproduction

Run from the repository root with .NET 11. The audit is a standalone console project outside the solution, so its intentional failing expectations do not change the existing xUnit suite.

```powershell
dotnet build WARNOStudio.slnx --disable-build-servers -m:1
dotnet test tests/WarnoStudio.Tests --no-build
dotnet run --project tests/ModderAudit
dotnet run --project tests/ModderAudit -- 'D:\SteamLibrary\steamapps\common\WARNO'
```

The first audit command runs the disposable cases. The second repeats those checks and adds the installed SDK, atlas and scenario reads. Substitute the appropriate game root. Exit 1 means one or more expectations failed. The loader fixture skips if WARNO is running. Paths in the optional SDK checks reflect this archive layout. A later SDK may need a different unit filename. The build checks use nonpublic method names and will need updating if the build pipeline is refactored.

**Limits.** No production source was changed. No live installation, activation, deletion, update, Python SDK compile, native loader execution, launched game, multiplayer session or visual pointer automation was attempted. The tests cover data operations, editor commands, synthetic staging, selected codecs and archive metadata. They do not prove all branches of every module, cross-version compatibility, full binary semantics or the validity of every generated scenario. The source-only observations have separate evidence labels for that reason.
