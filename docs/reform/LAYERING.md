# Layering and roaming (architecture reform · layering)

Status: **decided** (2026-12-04). The layout of section 6 is not implemented: the code still
writes the pre-layering layout described in section 2. Three decisions hold in the code
already — `groups.json` in the config root, the secret class, and a write side that ignores
the Prism and MultiMC layouts.
Inputs: the decisions of [CONFIG.md](CONFIG.md), [DATA.md](DATA.md) and [STATE.md](STATE.md),
and an audit of the config and instance stores (`FlintLauncher.Core/Config`,
`FlintLauncher.Core/Instances`).

This document supersedes the layer stack and the format direction of CONFIG.md §2 and the
instance file split of DATA.md section 0. The playtime member of the state file that STATE.md
section 0 and §2 describe is contested — the launcher-wide total is syncable data — and stays
until section 9 places it. Each of them carries a revision note; their original decision text
stays where it is.

---

## 1. Decisions

| Decision | Content |
|---|---|
| **Levels are the classification** | Config is classified by level only: launcher config and instance config. "Interface" versus "launch" is not a classification — interface preferences are one config type at the launcher level. A classification is logical: each one owns several config types and several stores. |
| **Types span levels** | A config type is a record family with a fixed key set. An overridable type exists at both levels, and the launcher value is the default of the instance value. The other types belong to one level. Section 3 lists every type. |
| **Roamable means usable on another machine** | A config type is roamable when its value holds on a machine other than the one that wrote it. It is a property of the type: there is no middle state such as "roamable with a machine override", and no key of a type is classified on its own. Syncable names the same property, said of a datum instead of a config type. |
| **The override family is the unit of placement** | A family — the keys one instance gate covers, such as memory or java location — lands in one store, at both levels. Resetting a family stays a single commit of one file. Two boolean preferences that are portable by themselves ride with their families: `LowMemWarning` (memory) and `IgnoreJavaCompatibility` (java location). |
| **The store follows level and roamability** | See the table below. One file per cell; types are its top-level sections. A type gets a file of its own when it needs one. |
| **Non-roaming config sits with the data** | The config root is the roamable set and nothing else. Every non-roaming config file the launcher writes sits under a `.local/` directory: `<data-root>/.local/` at the launcher level, `<instance>/.local/` at the instance level. |
| **Resolution** | Per key: instance value, else launcher value, else default. There is no layer between the two levels. |
| **Raw layers** | Every store file carries the values that were set explicitly and nothing else. Defaults live in the record initializers only. |
| **Structured stores are typed JSON** | JSON through a source-generated type info of a record. The record types of the stores in section 6 have a serializer context of their own, and it writes indented. The files carry no comments: JSONC is not adopted. Section 6. |
| **Memory, JVM arguments and commands are non-roaming** | The "machine" column of the CONFIG.md matrix was right for them; section 3 gives the reasons. |
| **`groups.json` is config** | Launcher config, roamable, in the config root next to `flint.json`. The old groups file stays split the way it is: the definitions here, the collapsed state in the state file. |
| **Config, data and state are told apart by what losing them costs** | Section 4. Applied to the instance directory: `instance.json` is a data descriptor, the config moves to the settings files. |
| **Data splits by roamability too** | Section 5, with its two limits: the game owns the layout of its directory, and for data "usable elsewhere" is not enough. |
| **Secrets are a third class** | They take part in neither side. |
| **The uuid is syncable** | An instance replicated on two machines keeps its uuid. |
| **Playtime is syncable data** | The playtime of an instance, in a file of its own. The launcher-wide total is syncable data as well, but it is not designed here: section 9. |
| **The write side ignores the Prism and MultiMC layouts** | What Flint writes uses its own names and places. |
| **The game directory is `minecraft/`** | The game takes its directory as a value — the working directory and `--gameDir` (`LaunchProfile.cs:46`) — so its name is the launcher's to choose. Every installer creates `minecraft/`, an instance takes that name when it enters Flint's layout, and the launcher resolves one name. Section 6. |
| **A migration moves values, not files** | A legacy source is read into key values, and the ordinary write path of the owning store takes them from there. No migration code writes a config, state or descriptor file. Section 8. |
| **The launcher's own format evolves automatically at start** | The import of Prism and MultiMC data stays a user decision. Section 8. |

| Level | Roamable | Non-roaming |
|---|---|---|
| launcher | `<config-root>/flint.json`, `<config-root>/groups.json` | `<data-root>/.local/flint.json` |
| instance | `<instance>/settings.json` | `<instance>/.local/settings.json` |

Why `.local/` is a directory and not a file at the data root: directory watching is recursive
(`DirectoryWatch.cs:168`), and a file is watched through its directory. The data root holds
the icons, the skins and the instances, and on the platform defaults other roots sit inside it
as well (`FlintPaths.cs`) — on macOS `config/`, `store/` and `state/` — so a file at its top
level would put all of that under a watcher. The instance tree is watched already: discovery
registers the `instances` directory recursively (`InstanceList.cs:836`), so an instance's
`.local/` costs nothing.

Why raw layers: today `flint.json` stores the resolved shape, every member written even at
its default (`FlintConfigStore.cs:117`). An unset member is then unobservable, and a default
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
- The launcher owns more files in an instance root than the config: `natives/`, extracted
  before every launch (`ExtractNatives.cs:42`) and deleted after it (`ExtractNatives.cs:61`),
  and the instance-local `libraries/` (`MinecraftInstance.cs:335`). `ModsCacheLocation` names
  a `mods.cache` (`MinecraftInstance.cs:298`) that nothing reads or writes; it is not part of
  the layout.
- Every `JsonSerializer` call site passes a source-generated type info: no store writes INI
  or an untyped document. Most file formats Flint writes have a context of their own in Core,
  and these write indented: `accounts.json` (`AccountWire.cs:147`), the skins index
  (`SkinModel.cs:64`), `mmc-pack.json` (`PackProfile.cs:1201`) and the patches
  (`VersionFormatJson.cs:504`). Two do not: the download ledger `metacache.json`, kept
  compact in a context of its own (`HttpMetaCache.cs:82`), and the stores registered in
  `FlintJsonContext` — it is the wire context and writes compact
  (`WriteIndented = false`, `FlintJsonContext.cs:22`). `groups.json` has a context of its own
  that kept the compact default (`InstanceGroupModel.cs:92`).
- The game directory has two names. Flint creates `minecraft/` and resolves that name unless
  only `.minecraft/` exists (`MinecraftInstance.cs:316`), the layout of an instance imported
  from Prism or MultiMC. One installer writes into `.minecraft/` as well
  (`FtbPackInstallTask.cs:304`).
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
override. "Launcher only" and "instance only" mark a type of one level. The rows a type has
in the launcher and in the instance table together are its key set; the Levels column says at
which level a key exists. The section names are not normative; the placement is.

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
  from it (`FlintConfigFile.cs:276`). The launch pipeline guards it: when 70 % of the larger
  of the minimum and the maximum allocation exceeds the available RAM, it warns or asks for
  confirmation (`EnsureAvailableMemory.cs:61`).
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
| game time | `ShowGameTime`, `RecordGameTime`; `CountGameTime`, which belongs to no gate family |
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

The instance gates keep the upstream semantics. The fourteen `Override*` keys are gates: derived
from the members of their family in the instance store, and stored in no file. Writing
`false` to a gate clears its family.

---

## 4. Config, data and state

| Class | Losing it costs | Home |
|---|---|---|
| config | a preference — the default takes over | the stores of section 1 |
| data | content that cannot be rebuilt: identity, provenance, user files | the data root, the instance directory |
| state | nothing — the runtime produces it again | the state root, `.local/` |
| secret | — | the secret store model (CONFIG.md section 0 and DATA.md section 0) |

`instance.json` is the data descriptor of an instance: what the instance is. `settings.json`
and `.local/settings.json` say how it is launched and shown.

---

## 5. Data by roamability

| Area | Roamable | Non-roaming | Secret |
|---|---|---|---|
| data root | `icons/`, `skins/`; the launcher-wide playtime total, once section 9 places it | `.local/`, `instances/.tmp/` | `accounts.json`, `secrets.json` |
| instance root, owned by the launcher | `instance.json`, `settings.json`, `playtime.json`, `mmc-pack.json`, `patches/`, `jarmods/`, `libraries/` | `.local/` (`settings.json`, `natives/`) | — |
| `minecraft/`, owned by the game | everything it writes except the non-roaming column; saves, mods, `config`, resource packs, `servers.dat`, `options.txt` and screenshots are examples | `logs/`, `crash-reports/` and the caches the game and the mods write | — |
| store root | — | all of it: `java/` because it is bound to the operating system and the architecture, `assets/` and `libraries/` by choice — portable, but large and rebuilt | — |
| cache root, state root | — | everything | — |

Two limits on this split:

- **The game owns the layout of its directory.** A save has to sit in `saves/` under it. The
  name of the directory is the launcher's (section 1); what is inside is not. That part of
  the split is an exclusion list, not a directory. Only the files the launcher owns are
  separated physically.
- **For data, "usable elsewhere" is not enough. Replication has to be safe as well.** Three
  things make it different from copying a preference:
  - *Identity.* The uuid is the handle `groups.json` and `linkedInstances` name an instance
    by (DATA.md section 0, the addressing decision). A replicated instance keeps it; copy and
    import create a new instance and regenerate it (`InstanceCopyTask.cs:99`,
    `InstanceImportTask.cs:281`). This settles the contradiction between CONFIG.md §1C and
    that decision in favour of the latter.
  - *Concurrent writers.* A world that is open on one machine is corrupted by a sync that
    writes into it. Roamable content is safe while an instance runs on one machine at a time.
  - *Counters.* Playtime is written at the end of every session.

Secrets would work on another machine. They do not roam by policy: the secret store model
owns them, and a plain file is not that model.

Playtime, at the two levels:

- The instance trio is the whole of `instance-state.json`. The file becomes `playtime.json`:
  roamable data, no longer among the non-roaming files. It keeps `stateVersion` and goes
  through the evolution gate the state files use (`TypedJsonFileVersioning`).
- The launcher-wide total is syncable data as well, so it cannot stay in
  `launcher-state.json` — the state root is machine-local. It is not placed here: where it
  lives, where the flag of its one-shot seed lives, and what the seed does on a machine that
  received the total by synchronization need a design of their own (section 9).
- Known and accepted: under file-level synchronization `playtime.json` is last-writer-wins.
  When both machines played, one machine's time is lost at the next sync. A mergeable record
  would make it lossless; it is not part of this design.

The icons are a dependency of a roaming instance: `iconKey` in `instance.json` names a file
of the icons directory — `icons/` under the data root, unless `IconsDir` points elsewhere.

---

## 6. Target layout

```
<config-root>/                      roamable launcher config
├── flint.json
└── groups.json

<data-root>
├── .local/
│   └── flint.json                  non-roaming launcher config
├── accounts.json (0600)            secrets
├── secrets.json (0600)             secrets
├── icons/                          roamable data: the icon library; elsewhere when IconsDir says so
├── skins/                          roamable data: the local skin library; elsewhere when SkinsDir says so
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
        ├── minecraft/              owned by the game
        └── .local/
            ├── settings.json       instance config, non-roaming
            └── natives/            extracted before every launch, deleted after it

<store-root>, <cache-root>, <state-root>    non-roaming
```

The roamable set is `<config-root>/*`, the icons and skins directories, and `instances/`
without `.tmp`. An instance directory roams without three exclusions: `.local`, and `logs`
and `crash-reports` under `minecraft/`. The tree does not place the launcher-wide playtime
total (section 9).

### The format of these files

- **Typed JSON.** Each file is a record type serialized through its source-generated type
  info. No INI, no untyped document, no reflection: the AOT red line, and the rule
  [JSON-MIGRATION.md](../JSON-MIGRATION.md) states for what the launcher consumes, applied to
  what it persists.
- **Indented, through a context of their own.** These files are small and a person edits
  them, so they are written one property per line. `FlintJsonContext` cannot do that without
  indenting the API: it is the wire context. The record types of the stores are therefore
  registered in a source-generated context of their own, which sets `WriteIndented = true` —
  the types of the files in this section and the store types that exist already
  (`launcher-state.json`, `secrets.json`, the migration records). The download ledger is not
  among them; it keeps its compact form. `groups.json` keeps its own `GroupJsonContext`;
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

- The five roots and their injection (GLOBAL.md section 0, the first decision).
- The secret store model and the place of `accounts.json` (CONFIG.md section 0 and DATA.md
  section 0).
- The state root and `launcher-state.json` as the runtime-state file (STATE.md section 0).
- The instance addressing chain and the free directory name (DATA.md section 0).
- The override gates and the gate folding of the `instance.cfg` import (CONFIG.md section 0).
- The component manifest: `mmc-pack.json` and `patches/` stay where CONFIG.md section 0 and
  DATA.md section 0 keep them.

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
- **Persistence.** The store's atomic save. No step writes two files itself. The one order a
  pass keeps is between stores; it is stated below the table.
- **The change faces.** Listeners hear the migrated values as they hear any write.
- **Re-runnability.** A legacy value never replaces a value that is set. In a raw layer the
  unset member is the signal; a playtime store, whose members cannot be absent, takes a
  legacy value only until its file exists, as the time trio does today
  (`LegacyInstanceConversion.cs:82`). A pass interrupted before it is sealed runs again and
  completes what the first run left.

Two triggers, by whose data it is. **The launcher's own layout evolves automatically at
start**: it is not a decision about foreign data, so it waits for none. **Prism and MultiMC
data is imported on the user's decision**, through the migration endpoints, as today.

A completed launcher-level pass is sealed by a record in `state/migration/` through
`MigrationDecisionStore`: source `flint-layering`, decision `imported`, mode `projected` — the
values the `flint-config` record already uses (`FlintMigration.cs:96`). The instance half
needs no record. Its marker is a format version in the descriptor: an instance directory
whose `instance.json` carries none is a pre-layering source, and an instance Flint creates
writes the descriptor at the current version. A new file beside the descriptor cannot be the
marker, because a fresh instance has no `settings.json` until its first write.

| Legacy source | Read as | Written through |
|---|---|---|
| `flint.json` of the pre-layering layout, one resolved file | key values; a member equal to its record default is read as unset | the launcher stores |
| `instance.json` of the pre-layering layout | the descriptor data and the instance config of section 3 | the descriptor store and the instance settings object |
| `instance-state.json` | the playtime trio | the instance playtime store |
| Prism INI chain and `playtime.cfg` | as today | as today |
| Prism `instance.cfg` | as today, gate folding included (CONFIG.md section 0) | as today |

Two stores share the path of their own legacy source: the roamable launcher store writes
`flint.json`, the descriptor store writes `instance.json`. Each store saves on its own, so a
pass keeps one order. The source is read into memory first, and the store that shares its
path is saved after every other store that source feeds. Saved first, it would replace the
source before the non-roaming launcher values or the instance config were written, and a pass
interrupted there could not recover them.

The resolved-shape `flint.json` cannot tell a choice from a materialized default, so its
reader takes the safe side and reads a member at its record default as unset — otherwise a
default that depends on the machine would arrive as a choice.

What follows for the code around the files:

- **The import projection merges on absence.** A raw layer makes an unset member observable,
  so "the member is still at its record default" retires as the merge signal.
- **The network configuration spans two files.** The proxy is non-roaming; the retries, the
  timeout and the user agent are roamable. Both stores feed `NetConfigApplier`. A tuple stays
  inside one file, so a listener never sees it half-written.
- **`/settings` groups become views over the stores**, and a write is routed to the store of
  its type. The API evolves in place in v1 (GLOBAL.md section 0).

Moving data is not a config migration: the flint-legacy remount and the Prism import keep
moving directories with the transfer layer (GLOBAL.md section 0, the migration engine). The
name of the game directory is settled the same way, by a rename and not by a store: an
instance that enters Flint's layout gives its `.minecraft/` the name `minecraft/`, and so
does the evolution at start for an instance that carries only `.minecraft/`. An instance that
carries both is left alone — its `minecraft/` is already the game directory — and is reported.

---

## 9. Open points

- **The launcher-wide playtime total.** It is syncable data, but where it lives, where the
  flag of its one-shot seed lives, and what the seed does on a machine that received the total
  by synchronization are not designed. What that design starts from: the total accumulates at
  `BaseInstance.cs:311`; `MigrateTotalPlayTime` (`InstanceList.cs:1118`) adds the instance
  totals while the flag is unset; Prism keeps the total in a file of its own
  (`Application.cpp:943`). Until it is designed the total stays in `launcher-state.json`.
- **The Windows data root defaults to `%APPDATA%`** (`FlintPaths.cs:101`). A Windows roaming
  profile carries the non-roaming files and the data with it. Nothing in this design depends
  on the operating system's notion of roaming, and the data root decision (DATA.md section 0)
  is not revised.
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
