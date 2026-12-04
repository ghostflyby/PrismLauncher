# Layering and roaming (architecture reform · layering)

Status: **decided** (2026-12-04). None of it is implemented: the code still writes the
pre-layering layout described in section 2.
Inputs: the decisions of [CONFIG.md](CONFIG.md), [DATA.md](DATA.md) and [STATE.md](STATE.md),
and an audit of the config and instance stores (`FlintLauncher.Core/Config`,
`FlintLauncher.Core/Instances`).

This document supersedes the layer stack and the format direction of CONFIG.md §2, the
instance file split of DATA.md D4 and the playtime member of STATE.md S5. Each of them
carries a revision note; their original decision text stays where it is.

---

## 1. Decisions

| Decision | Content |
|---|---|
| **Levels are the classification** | Config is classified by level only: launcher config and instance config. "Interface" versus "launch" is not a classification — interface preferences are one config type at the launcher level. A classification is logical: it owns several config types and several stores. |
| **Types span levels** | A config type is a record family with a fixed key set. An overridable type exists at both levels, and the launcher value is the default of the instance value. The other types belong to one level. Section 3 lists every type. |
| **Roamable means usable on another machine** | A config type is roamable when its value holds on a machine other than the one that wrote it. It is a property of the type: there is no middle state such as "roamable with a machine override", and no key of a type is classified on its own. |
| **The override family is the unit of placement** | A family — the keys one instance gate covers, such as memory or java location — lands in one store, at both levels. Resetting a family stays a single commit of one file. Two boolean preferences that are portable by themselves ride with their families: `LowMemWarning` (memory) and `IgnoreJavaCompatibility` (java location). |
| **The store follows level and roamability** | See the table below. One file per cell; types are its top-level sections. A type gets a file of its own when it needs one. |
| **Non-roaming config sits with the data** | The config root is the roamable set and nothing else. Every non-roaming file the launcher writes sits under a `.local/` directory: `<data-root>/.local/` at the launcher level, `<instance>/.local/` at the instance level. |
| **Resolution** | Per key: instance value, else launcher value, else default. There is no layer between the two levels. |
| **Raw layers** | Every store file carries the values that were set explicitly and nothing else. Defaults live in the record initializers only. |
| **Structured stores are typed JSON** | JSON through a source-generated type info of a record. The store types have a serializer context of their own, and it writes indented. The files carry no comments: JSONC is not adopted. Section 6. |
| **Memory, JVM arguments and commands are non-roaming** | The "machine" column of the CONFIG.md matrix was right for them; section 3 gives the reasons. |
| **`groups.json` is config** | Launcher config, roamable, in the config root next to `flint.json`. C8 is unchanged. |
| **Config, data and state are told apart by what losing them costs** | Section 4. Applied to the instance directory: `instance.json` is a data descriptor, the config moves to the settings files. |
| **Data splits by roamability too** | Section 5, with its two limits: the game owns the layout of `.minecraft/`, and for data "usable elsewhere" is not enough. |
| **Secrets are a third class** | They take part in neither side. |
| **The uuid is syncable** | An instance replicated on two machines keeps its uuid. |
| **Playtime is syncable data** | At both levels, in files of their own. |
| **The write side ignores the Prism and MultiMC layouts** | What Flint writes uses its own names and places. |
| **A migration moves values, not files** | A legacy source is read into key values, and the ordinary write path of the owning store takes them from there. No migration code writes a config, state or descriptor file. Section 8. |
| **The launcher's own format evolves automatically at start** | The import of Prism and MultiMC data stays a user decision. Section 8. |

| Level | Roamable | Non-roaming |
|---|---|---|
| launcher | `<config-root>/flint.json`, `<config-root>/groups.json` | `<data-root>/.local/flint.json` |
| instance | `<instance>/settings.json` | `<instance>/.local/settings.json` |

Why `.local/` is a directory and not a file at the data root: directory watching is recursive
(`DirectoryWatch.cs:168`), so a file at the data root would put the whole instance tree under
a watcher. An instance root is watched already; its `.local/` costs nothing.

Why raw layers: today `flint.json` stores the resolved shape, every member written even at
its default (`FlintConfigStore.cs:113`). An unset member is then unobservable, and a default
that depends on the machine — `MaxMemAlloc` by RAM, `DownloadsDir` by the home directory —
travels as if it were a choice.

---

## 2. Current state

- `flint.json` is the only launcher layer. The fold is defaults ← user ← instance
  (`FlintConfigFold.cs`).
- The INI projection merges on "the member is still at its record default"
  (`LegacyConfigProjection.cs:158`) because absence cannot be seen.
- The `/settings` groups follow the C++ settings pages: concurrency, console display and
  modpack switches share the `launcher` group (`SettingsAndIconsEndpoints.cs:40`).
- One change token covers the whole file. Any key's write re-applies the network stack and
  the directory models (`WebHostBuilder.cs:388`).
- `instance.json` holds data, config and remembered dialog input together: `Identity`,
  `Launch`, `Managed`, `Export`, `Misc` (`InstanceConfigFile.cs:41`). `Profiler` is config and
  sits in the export record (`InstanceConfigFile.cs:175`).
- The launcher owns more files in an instance root than the config: `natives/`, extracted at
  every launch (`ExtractNatives.cs:61`), and the instance-local `libraries/`
  (`MinecraftInstance.cs:335`). `ModsCacheLocation` names a `mods.cache`
  (`MinecraftInstance.cs:298`) that nothing reads or writes; it is not part of the layout.
- Every `JsonSerializer` call site passes a source-generated type info: no store writes INI
  or an untyped document. Each file format Flint writes already has a context of its own in
  Core, and those write indented: `accounts.json` (`AccountWire.cs:147`), the skins index
  (`SkinModel.cs:64`), `mmc-pack.json` (`PackProfile.cs:1201`) and the patches
  (`VersionFormatJson.cs:504`). The stores registered in `FlintJsonContext` do not — it is
  the wire context and writes compact (`WriteIndented = false`, `FlintJsonContext.cs:22`) —
  and `groups.json` has a context of its own that kept the compact default
  (`InstanceGroupModel.cs:92`).
- An instance copy copies the whole directory, then rewrites name, icon and uuid
  (`InstanceCopyTask.cs:85`).
- The imports already take the write path for config. The INI projection is pruned against
  the rules and handed to `config.Update` (`FlintConfigImporter.cs:151`); the instance
  conversion hands its layer to the instance store (`LegacyInstanceConversion.cs:112`). The
  same conversion seeds the time trio with a direct `TypedJsonFile.Save`
  (`LegacyInstanceConversion.cs:100`).

---

## 3. Key placement

"Both" marks an overridable type: the launcher value is the default, the instance value the
override. "Launcher only" and "instance only" mark a type of one level. The section names are
not normative; the placement is.

### Launcher config, roamable — `flint.json`

| Type | Keys | Levels |
|---|---|---|
| concurrency | `NumberOfConcurrentTasks`, `NumberOfConcurrentDownloads`, `NumberOfManualRetries`, `RequestTimeout` | launcher only |
| API endpoints | `MSAClientIDOverride`, `UserAgentOverride`, `PastebinType`, `PastebinCustomAPIBase` | launcher only |
| mods behaviour | `ModMetadataDisabled`, `ModDependenciesDisabled`, `DownloadGameFilesDuringInstanceCreation`, `ModUpdateReleaseTypes`, `SkipModpackUpdatePrompt`, `ShowModIncompat` | launcher only |
| interface | `InstSortMode`, `InstRenamingMode`, `MenuBarInsteadOfToolBar`, `Language`, `UseSystemLocale`, `IgnoreJavaWizard` | launcher only |
| console buffer | `ConsoleMaxLines`, `ConsoleOverflowStop` | launcher only (an instance value is not stored) |
| window | `LaunchMaximized`, `MinecraftWinWidth`, `MinecraftWinHeight` | both |
| console | `ShowConsole`, `AutoCloseConsole`, `ShowConsoleOnError`, `LogPrePostOutput` | both |
| game time | `ShowGameTime`, `RecordGameTime` | both |
| game time | `ShowGlobalGameTime`, `ShowGameTimeWithoutDays` | launcher only |
| launcher lifecycle | `CloseAfterLaunch`, `QuitAfterGameStop` | both |
| legacy fixes | `OnlineFixes` | both |
| java automation | `AutomaticJavaSwitch`, `AutomaticJavaDownload` | launcher only |

`MenuBarInsteadOfToolBar` stays in the interface type. `AutomaticJava` is an instance key
although the launcher `java` group of the wire exposes it today.

### Launcher config, non-roaming — `.local/flint.json`

| Type | Keys | Levels | Depends on the machine through |
|---|---|---|---|
| java location | `JavaPath`, `IgnoreJavaCompatibility` | both | the java installation path |
| java arguments | `JvmArgs` | both | paths in `-D` options, hardware and core-count flags |
| memory | `MinMemAlloc`, `MaxMemAlloc`, `LowMemWarning` | both | the physical RAM |
| commands | `PreLoadCommand`, `PreLaunchCommand`, `WrapperCommand`, `PostExitCommand` | both | the tools the commands name |
| environment map | `Env` | both | the paths and tokens it carries |
| performance | `EnableFeralGamemode`, `EnableMangoHud`, `UseDiscreteGpu`, `UseZink` | both | the tools and hardware of one Linux machine |
| native libraries | `UseNativeOpenAL`, `CustomOpenALPath`, `UseNativeGLFW`, `CustomGLFWPath`, `UseNativeSDL`, `CustomSDLPath` | both | the operating system and the library paths |
| directories | `IconsDir`, `SkinsDir`, `JavaDir`, `DownloadsDir`, `DownloadsDirWatchRecursive`, `MoveModsFromDownloadsDir` | launcher only | the folder layout |
| proxy | `ProxyType`, `ProxyAddr`, `ProxyPort`, `ProxyUser` | launcher only | the network |
| mirrors | `MetaURLOverride`, `ResourceURLOverride`, `LegacyFMLLibsURLOverride` | launcher only | the network |
| external tools | `JsonEditor`, `JProfilerPath`, `JVisualVMPath`, `MCEditPath` | launcher only | the installed tools |

Three of these are the ones that look like intent and are not:

- **Memory.** The maximum allocation is bound by the physical RAM and its default is derived
  from it (`FlintConfigFile.cs:276`). The launch pipeline guards it: an allocation above
  70 % of the available RAM warns or asks for confirmation (`EnsureAvailableMemory.cs:61`).
- **JVM arguments.** The pre-launch check catches manual memory options and `-version:` only
  (`JavaCommon.cs:50`). Any other argument reaches the JVM, and one the JVM does not know is
  a launch failure.
- **Commands.** A wrapper names a tool by its path. Nothing checks it before the launch.

Consequence: an instance's memory, JVM argument and command overrides stay behind when the
instance roams.

### Instance config, roamable — `settings.json`

| Type | Keys |
|---|---|
| window, console, launcher lifecycle, legacy fixes | the keys listed for `flint.json` |
| game time | `ShowGameTime`, `RecordGameTime`, `CountGameTime` |
| java automation | `AutomaticJava` |
| join target | `JoinServerOnLaunch`, `JoinServerOnLaunchAddress`, `JoinWorldOnLaunch` |
| account binding | `UseAccountForInstance`, `InstanceAccountId` |
| profiler | `Profiler` |
| latest version | `UseLatestMinecraftVersion`, `UseLatestMinecraftVersionType` |
| global data packs | `GlobalDataPacksEnabled` |
| mod loaders | `ModDownloadLoaders` |

`InstanceAccountId` names an account of `accounts.json`, which does not roam. The reference
roams; an account that is missing on the other machine is a dangling reference, not an error.

### Instance config, non-roaming — `.local/settings.json`

| Type | Keys |
|---|---|
| java location | `JavaPath`, `IgnoreJavaCompatibility` |
| java arguments | `JvmArgs` |
| memory | `MinMemAlloc`, `MaxMemAlloc`, `LowMemWarning` |
| commands | `PreLoadCommand`, `PreLaunchCommand`, `WrapperCommand`, `PostExitCommand` |
| environment map | `Env` |
| performance | `EnableFeralGamemode`, `EnableMangoHud`, `UseDiscreteGpu`, `UseZink` |
| native libraries | `UseNativeOpenAL`, `CustomOpenALPath`, `UseNativeGLFW`, `CustomGLFWPath`, `UseNativeSDL`, `CustomSDLPath` |
| global data packs | `GlobalDataPacksPath` |

### Not config

- **Instance data, `instance.json`:** `uuid`, `name`, `iconKey`, `notes`, `shortcuts`,
  `InstanceType`, the managed pack family (`ManagedPack`, `ManagedPackType`, `ManagedPackID`,
  `ManagedPackName`, `ManagedPackVersionID`, `ManagedPackVersionName`, `ManagedPackURL`),
  `linkedInstances`, the export family (`ExportName`, `ExportVersion`, `ExportSummary`,
  `ExportAuthor`, `ExportOptionalFiles`, `ExportRecommendedRAM`).
- **Instance playtime, `playtime.json`:** `lastLaunchTime`, `lastTimePlayed`,
  `totalTimePlayed`.
- **Secrets:** `ProxyPass`, `ModrinthToken`, `FlameKeyOverride`.

The instance gates keep the C7 semantics. The fourteen `Override*` keys are gates: derived
from the members of their family in the instance store, and stored in no file. Writing
`false` to a gate clears its family.

---

## 4. Config, data and state

| Class | Losing it costs | Home |
|---|---|---|
| config | a preference — the default takes over | the stores of section 1 |
| data | content that cannot be rebuilt: identity, provenance, user files | the data root, the instance directory |
| state | nothing — the runtime produces it again | the state root, `.local/` |
| secret | — | the secret store model (C3, C4, D7) |

`instance.json` is the data descriptor of an instance: what the instance is. `settings.json`
and `.local/settings.json` say how it is launched and shown.

---

## 5. Data by roamability

| Area | Roamable | Non-roaming | Secret |
|---|---|---|---|
| data root | `playtime.json`, `icons/`, `skins/` | `.local/`, `instances/.tmp/` | `accounts.json`, `secrets.json` |
| instance root, owned by the launcher | `instance.json`, `settings.json`, `playtime.json`, `mmc-pack.json`, `patches/`, `jarmods/`, `libraries/` | `.local/` (`settings.json`, `natives/`) | — |
| `.minecraft/`, owned by the game | saves, mods, `config`, resource packs, `servers.dat`, `options.txt`, screenshots | `logs/`, `crash-reports/` and the caches the game and the mods write | — |
| store root | — (`assets/` and `libraries/` are portable, large and rebuilt, so not worth roaming) | `java/`, bound to the operating system and the architecture | — |
| cache root, state root | — | everything | — |

Two limits on this split:

- **The game owns the layout of `.minecraft/`.** A save has to sit in `.minecraft/saves`.
  That part of the split is an exclusion list, not a directory. Only the files the launcher
  owns are separated physically.
- **For data, "usable elsewhere" is not enough. Replication has to be safe as well.** Three
  things make it different from copying a preference:
  - *Identity.* The uuid is the handle `groups.json` and `linkedInstances` name an instance
    by (D2). A replicated instance keeps it; copy and import create a new instance and
    regenerate it (`InstanceCopyTask.cs:99`, `InstanceImportTask.cs:281`). This settles
    CONFIG.md §1C against D2 in favour of D2.
  - *Concurrent writers.* A world that is open on one machine is corrupted by a sync that
    writes into it. Roamable content is safe while an instance runs on one machine at a time.
  - *Counters.* Playtime is written at the end of every session.

Secrets would work on another machine. They do not roam by policy: the secret store model
owns them, and a plain file is not that model.

Playtime, at the two levels:

- The instance trio is the whole of `instance-state.json`. The file becomes `playtime.json`:
  roamable data, no longer among the non-roaming files.
- The launcher-wide total leaves `launcher-state.json` — the state root is machine-local — for
  `<data-root>/playtime.json`. It accumulates at `BaseInstance.cs:311`; Prism keeps it in a
  file of its own for the same reason (`Application.cpp:943`).
- `Playtime.Migrated` is a one-shot migration flag (`InstanceList.cs:1118`) and stays in the
  state file.
- Known and accepted: under file-level synchronization the playtime files are
  last-writer-wins. When both machines played, one machine's time is lost at the next sync. A
  mergeable record would make it lossless; it is not part of this design.

The icons are a dependency of a roaming instance: `iconKey` in `instance.json` names a file
of `icons/` in the data root.

---

## 6. Target layout

```
<config-root>/                      roamable launcher config
├── flint.json
└── groups.json

<data-root>
├── playtime.json                   launcher-wide playtime total (roamable data)
├── .local/
│   └── flint.json                  non-roaming launcher config
├── accounts.json (0600)            secrets
├── secrets.json (0600)             secrets
├── icons/                          roamable data (D5)
├── skins/                          roamable data (D6)
└── instances/
    ├── .tmp/                       staging, non-roaming
    └── <name>/
        ├── instance.json           data: identity, type, managed pack, linked instances, export
        ├── settings.json           instance config, roamable
        ├── playtime.json           data: lastLaunchTime, lastTimePlayed, totalTimePlayed
        ├── mmc-pack.json
        ├── patches/
        ├── jarmods/
        ├── libraries/              instance-local libraries of a pack
        ├── .minecraft/             owned by the game
        └── .local/
            ├── settings.json       instance config, non-roaming
            └── natives/            extracted at every launch

<store-root>, <cache-root>, <state-root>    non-roaming
```

The roamable set is `<config-root>/*`, `<data-root>/playtime.json`, `icons/`, `skins/`, and
the instance directories without four exclusions: `.local`, `.tmp`, `.minecraft/logs`,
`.minecraft/crash-reports`.

### The format of these files

- **Typed JSON.** Each file is a record type serialized through its source-generated type
  info. No INI, no untyped document, no reflection: the AOT red line, and the rule
  [JSON-MIGRATION.md](../JSON-MIGRATION.md) states for what the launcher consumes, applied to
  what it persists.
- **Indented, through a context of their own.** These files are small and a person edits
  them, so they are written one property per line. `FlintJsonContext` cannot do that without
  indenting the API: it is the wire context. The record types a store persists are therefore
  registered in a source-generated context of their own, which sets `WriteIndented = true` —
  the types of section 6 and the store types that exist already (`launcher-state.json`,
  `secrets.json`, the migration records). `groups.json` keeps its own `GroupJsonContext`;
  only its write mode changes. The new context lives in Core next to the records, as the
  other file-format contexts do, so the stores take their type infos from it instead of
  receiving them from the host. Nothing else differs from the wire context: the camelCase
  naming policy and the converters stay, or the member names of files already written stop
  matching. The context follows the two rules for contexts
  ([JSON-MIGRATION.md](../JSON-MIGRATION.md), section 2.1): namespace-level, one declaration
  per file.
- **No JSONC.** Comments and trailing commas are refused. A file that carries a comment is
  corrupt like any other unreadable file — copied to `.corrupt`, the defaults apply
  (`TypedJsonFile.cs:128`) — and that stays.

---

## 7. What does not change

- The five roots and their injection (C1, E1, G1).
- The secret store model and the place of `accounts.json` (C3, C4, D7).
- The state root and `launcher-state.json` as the runtime-state file, without the playtime
  total (S1, S5).
- The instance addressing chain (D2, D3) and the free directory name (D3).
- The override gates (C7) and the gate folding of the `instance.cfg` import.
- The component manifest: `mmc-pack.json` and `patches/` stay as C5 and D4 keep them.

---

## 8. Migration

A config migration moves values, not files. It has two halves:

- **A source reader** turns a legacy layout into key values. The pre-layering Flint layout
  joins the Prism and MultiMC sources as one more reader of the importer.
- **The ordinary write path of the owning store** takes the values from there: `Update` and
  `Set` of `FlintConfigStore` at the launcher level, `SetMany` of the instance settings
  object at the instance level, and the `Update` of the playtime, state and descriptor stores
  for their members.

No migration code splits, renames or rewrites a file. Each store writes its own file, as it
does for an API write, and the migration inherits what that path already does instead of
reimplementing it:

- **Placement.** The registry routes a key to the store of its type (section 3); the
  migration carries no placement of its own.
- **The rules.** A migrated value is ruled like any write: one that cannot be read is unset,
  one the rules refuse is not imported and is reported
  ([VALIDATION.md](../VALIDATION.md), section 6).
- **Persistence.** The store's atomic save. No step writes two files, so there is no order
  between files to keep.
- **The change faces.** Listeners hear the migrated values as they hear any write.
- **Re-runnability.** A legacy value never replaces a value that is set. In a raw layer the
  unset member is the signal; a playtime store, whose members cannot be absent, takes a
  legacy value only until its file exists, as the time trio does today
  (`LegacyInstanceConversion.cs:82`). A pass interrupted before it is sealed runs again and
  changes nothing.

Two triggers, by whose data it is. **The launcher's own layout evolves automatically at
start**: it is not a decision about foreign data, so it waits for none. **Prism and MultiMC
data is imported on the user's decision**, through the migration endpoints, as today. A pass
that completes is sealed by a record in `state/migration/` through `MigrationDecisionStore`;
an instance directory that carries the new files is its own marker, as today.

| Legacy source | Read as | Written through |
|---|---|---|
| `flint.json` of the pre-layering layout, one resolved file | key values; a member equal to its record default is read as unset | the launcher stores |
| `instance.json` of the pre-layering layout | the descriptor data and the instance config of section 3 | the descriptor store and the instance settings object |
| `instance-state.json` | the playtime trio | the instance playtime store |
| `launcher-state.json`, `playtime.total` | the launcher-wide total | the data-root playtime store |
| Prism INI chain and `playtime.cfg` | as today | as today |
| Prism `instance.cfg` | as today, gate folding included (C7) | as today |

The old `flint.json` and the roamable launcher store share a path: the reader runs before
that store's first save. The resolved-shape file cannot tell a choice from a materialized
default, so its reader takes the safe side and reads a member at its record default as unset
— otherwise a default that depends on the machine would arrive as a choice.

What follows for the code around the files:

- **The import projection merges on absence.** A raw layer makes an unset member observable,
  so "the member is still at its record default" retires as the merge signal.
- **The network configuration spans two files.** The proxy is non-roaming; the retries, the
  timeout and the user agent are roamable. Both stores feed `NetConfigApplier`. A tuple stays
  inside one file, so a listener never sees it half-written.
- **`/settings` groups become views over the stores**, and a write is routed to the store of
  its type. G3 applies: v1 evolves in place.

Moving data is not a config migration: the flint-legacy remount and the Prism import keep
moving directories with the transfer layer (G2).

---

## 9. Open points

- **The Windows data root defaults to `%APPDATA%`** (`FlintPaths.cs:101`, D1). A Windows
  roaming profile carries the non-roaming files and the data with it. Nothing in this design
  depends on the operating system's notion of roaming, and D1 is not revised.
- **Game-owned non-roaming files beyond the two directories.** The exclusion list names the
  ones the launcher reads. What a game version or a mod writes as a cache is not classified.
- **Lossless playtime under file synchronization** is not designed (section 5).
- **A roaming bundle produced by Flint.** The contract is the file set of section 6. Whether
  Flint also exports and imports it as one unit is not decided.
- **The wire shape of `/settings` over the stores**: how a request names the store of a type
  and how the views report where a value comes from.
- **Leftovers of the old layout** after their pass — an `instance-state.json` or a `natives/`
  at the old place: removed, or left in place like the INI chain. Nothing reads them either
  way.
