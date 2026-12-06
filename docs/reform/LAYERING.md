# Layering and roaming (architecture reform · layering)

The level a config type lives at and its roamability decide its store. Inputs: the decisions
of [CONFIG.md](CONFIG.md), [DATA.md](DATA.md) and [STATE.md](STATE.md), and an audit of the
config and instance stores (`FlintLauncher.Core/Config`, `FlintLauncher.Core/Instances`).

The layer stack, the file format and the instance file split are stated here; CONFIG.md
section 2 and the instance file split of DATA.md D4 point to this document for them. One
decision stands against its own letter until section 9 designs its place: the playtime
member of the state file that STATE.md section 0 and §2 describe. The launcher-wide total is
syncable data and does not belong in a machine-local file, and it stays there for now.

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
| **`groups.json` is config** | Launcher config, roamable, in the config root next to `flint.json`. The split of CONFIG.md C8 holds: the definitions here, the collapsed state in the state file. |
| **Config, data and state are told apart by what losing them costs** | Section 4. Applied to the instance directory: `instance.json` is a data descriptor, the config moves to the settings files. |
| **Data splits by roamability too** | Section 5, with its two limits: the game owns the layout of its directory, and for data "usable elsewhere" is not enough. |
| **Secrets are a third class** | They take part in neither side. |
| **The uuid is syncable** | An instance replicated on two machines keeps its uuid. |
| **Playtime is syncable data** | The playtime of an instance, in a file of its own. The launcher-wide total is syncable data as well, but it is not designed here: section 9. |
| **The write side ignores the Prism and MultiMC layouts** | What Flint writes uses its own names and places. |
| **The game directory is `minecraft/`** | The game takes its directory as a value — the working directory and `--gameDir` (`LaunchProfile.cs:46`) — so its name is the launcher's to choose. Every installer creates `minecraft/`, an old `.minecraft/` found in an instance directory is moved to it, and the launcher resolves one name. Sections 6 and 8. |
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

Why raw layers: a resolved shape makes an unset member unobservable, and a default that
depends on the machine — `MaxMemAlloc` by RAM (`FlintConfigFile.cs:275`), `DownloadsDir` by
the home directory (`FlintConfigFile.cs:405`) — travels as if it were a choice.

---

## 2. Resolution and writes

- A key is read from the file of its placement (section 3) and from no other. Its value is
  the instance value, else the launcher value, else the record default (section 1). The
  launcher store serves the resolved union of its two files; an instance serves the union of
  its settings files over that.
- Every write is routed by the registry, so a key lands in the file of its placement and in
  no other.
- Every store write is one atomic update of one file, and it is awaited: the update returns
  once the write is on the storage device. A store runs the updates of its file one at a
  time, in the order they were given, and its in-memory state — the state last on disk — is
  replaced as a whole when a write lands. The write goes to a temporary file beside the
  target and is moved into place. An edit made outside the store since its last read is read
  before the update function runs; noticing one is best effort — nothing coordinates a writer
  that is not a store. The update function may run more than once when the file changes
  before the result lands, so it derives the next content from its argument alone. No update
  spans two files: a change that touches both is one update per file, the non-roaming
  launcher file before `flint.json`, the machine-bound instance file before `settings.json`.
  A refused or failed update leaves the file and the snapshot as they were, and so does a
  file that disappears or stops reading after it was read: the next update re-creates it from
  the snapshot. A settings body lands file by file — the keys of one file are one update — and
  a refused file stops the body there ([VALIDATION.md](../VALIDATION.md)).
- A store comes from its async factory (`CreateAsync`), which returns it once its files were
  read: every consumer holds a store that serves what is on disk, and the constructor does no
  IO. The read runs on the store's own thread.
- The launcher store raises one change token for both of its files: any key's write
  re-applies the network stack and the directory models.
- The `/settings` groups are views over the stores. GET reads the resolved union — the two
  launcher files and the secret store at the launcher level, the three instance stores at the
  instance level — and PUT routes every key through the registry.
- An instance directory is discovered by its `instance.json`, and a write to the descriptor
  goes through the descriptor store. An instance copy copies the whole directory, then
  rewrites name, icon and uuid (section 5).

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

`MenuBarInsteadOfToolBar` belongs to the interface type. `AutomaticJava` is an instance key:
it has no launcher-level placement and no launcher store carries it.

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
  from it (`FlintConfigFile.cs:275`). The launch pipeline guards it: when 70 % of the larger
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
    `InstanceImportTask.cs:281`).
  - *Concurrent writers.* A world that is open on one machine is corrupted by a sync that
    writes into it. Roamable content is safe while an instance runs on one machine at a time.
  - *Counters.* Playtime is written at the end of every session.

Secrets would work on another machine. They do not roam by policy: the secret store model
owns them, and a plain file is not that model.

Playtime, at the two levels:

- The instance trio is `playtime.json`: roamable data, not among the non-roaming files. It
  keeps `stateVersion` and goes through the evolution gate the state files use
  (`TypedJsonFileVersioning`).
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
        ├── instance.json.pre-layering   a preserved pre-layering source (section 8)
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
  the types of the files in this section, and those of `launcher-state.json`,
  `secrets.json` and the migration records. The download ledger is not among them; it keeps
  its compact form. `groups.json` has a context of its own, `GroupJsonContext`, set to
  indented as well. The store context lives in Core next to the records, as the other
  file-format contexts do, so the stores take their type infos from it instead of receiving
  them from the host. The camelCase naming policy and the converters stay, or the member
  names of files already written stop matching. One option differs besides the indenting,
  and it is the raw layer at the byte level: the context sets
  `DefaultIgnoreCondition.WhenWritingNull`, so an unset member is absent from the bytes
  (section 1) — the wire context has no ignore condition and writes explicit nulls. The
  context follows the two rules for contexts
  ([JSON-MIGRATION.md](../JSON-MIGRATION.md), section 2.1): namespace-level, one declaration
  per file.
- **No JSONC.** Comments and trailing commas are refused. A file that carries a comment is
  corrupt like any other unreadable file — copied to `.corrupt`, the defaults apply
  (`TypedJsonFile.cs:128`).

---

## 7. What this design leaves alone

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
  is one more source of the importer, beside Prism and MultiMC.
- **The ordinary write path of the owning store** takes the values from there: `UpdateAsync`
  and `SetAsync` of `FlintConfigStore` at the launcher level, `SetManyAsync` of the instance
  settings object at the instance level, and the `UpdateAsync` of the playtime, state and
  descriptor stores for their members.

No migration code splits, renames or rewrites a file. Each store writes its own file, as it
does for an API write, and the migration inherits what that path already does instead of
reimplementing it:

- **Placement.** The registry routes a key to the store of its type (section 3); the
  migration carries no placement of its own.
- **The rules.** A migrated value is ruled like any write: one that cannot be read is unset,
  one the rules refuse is not imported and is reported
  ([VALIDATION.md](../VALIDATION.md), section 6).
- **Persistence.** The store's atomic save. No step writes two files itself.
  The one order a pass keeps is between stores; it is stated below the table.
- **The change faces.** Listeners hear the migrated values as they hear any write.
- **Re-runnability.** A legacy value never replaces a value that is set. In a raw layer the
  unset member is the signal; a playtime store, whose members cannot be absent, takes a
  legacy value only until its file exists — the conversion's seed gates on the store's
  file (`LegacyInstanceConversion.cs:98`), and so does the playtime store's own absorb of a
  pre-layering `instance-state.json` (`InstancePlaytimeFile.cs:79`). A pass interrupted
  before it is sealed runs again and completes what the first run left. A source file that
  exists but does not read as its record leaves the pass pending too: the pass has nothing
  to carry over from it, and it does not replace it.

Two triggers, by whose data it is. **The launcher's own layout evolves automatically at
start**: it is not a decision about foreign data, so it waits for none. Its instance half
runs before discovery constructs the instances — an instance built before the pass would
keep the files it was built on. **Prism and MultiMC data is imported on the user's
decision**, through the migration endpoints.

A completed launcher-level pass is sealed by a record in `state/migration/` through
`MigrationDecisionStore`: source `flint-layering`, decision `imported`, mode `projected` — the
values of the `flint-config` record (`FlintMigration.cs:118`). The instance half needs no
record. Its marker is a format version in the descriptor: an instance directory whose
`instance.json` carries none is a pre-layering source, and an instance Flint creates writes
the descriptor at the current version. A new file beside the descriptor cannot be the marker,
because a fresh instance has no `settings.json` until its first write. One file does appear
beside the descriptor without being a marker: an ordinary write over a pre-layering
descriptor copies it beside itself as `instance.json.pre-layering` before it rewrites the
slim shape — the evidence convention of the `.corrupt` copies, since the slim record binds
none of the pre-layering members — and the instance evolution reads the legacy configuration
from that copy when it reaches the directory after such a write, from the descriptor itself
otherwise. Read-and-migrate never deletes the copy.

| Legacy source | Read as | Written through |
|---|---|---|
| `flint.json` of the pre-layering layout, one resolved file | key values; a member equal to its record default is read as unset | the launcher stores |
| `instance.json` of the pre-layering layout | the descriptor data and the instance config of section 3 | the descriptor store and the instance settings object |
| `instance-state.json` | the playtime trio | the instance playtime store |
| Prism INI chain and `playtime.cfg` | as the Prism import (CONFIG.md section 0) | as the Prism import |
| Prism `instance.cfg` | as the Prism import, gate folding included (CONFIG.md section 0) | as the Prism import |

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
  and the unset member is the merge signal — not "the member is still at its record default".
- **The network configuration spans two files.** The proxy is non-roaming; the retries, the
  timeout and the user agent are roamable. Both files feed `NetConfigApplier` through the
  store's resolved union, and the store's one change token (section 2) re-applies it. A
  tuple stays inside one file, so a listener never sees it half-written.
- **`/settings` groups are views over the stores**, and a write is routed to the store of
  its type (section 2). The API is v1, evolved in place (GLOBAL.md section 0).

Moving data is not a config migration: the flint-legacy remount and the Prism import keep
moving directories with the transfer layer (GLOBAL.md section 0, the migration engine). The
name of the game directory is settled the same way, by a rename and not by a store. An old
`.minecraft/` is moved wherever an instance directory is found to carry one: by the
conversion and by the evolution at start, where a failed move leaves the directory pending,
and by discovery, before the instance is constructed — a directory the passes closed is not
stranded. The name `minecraft/` has to be free for it. An empty `minecraft/` gives way; one
that holds anything is the game directory already, and then nothing moves: the `.minecraft/`
copy is left in place and the duplication is reported, because joining two game directories
would be a merge. Until a move lands the game root stays on the directory that carries the
game; discovery reports the failed move and retries it at the next load.

---

## 9. Open points

- **The launcher-wide playtime total.** It is syncable data, but where it lives, where the
  flag of its one-shot seed lives, and what the seed does on a machine that received the total
  by synchronization are not designed. What that design starts from: the total accumulates at
  `BaseInstance.cs:311`; `MigrateTotalPlayTime` (`InstanceList.cs:1112`) adds the instance
  totals while the flag is unset; Prism keeps the total in a file of its own
  (`playtime.cfg`, `Application.cpp:946`). Until it is designed the total stays in
  `launcher-state.json`.
- **The Windows data root defaults to `%APPDATA%`** (`FlintPaths.cs:101`). A Windows roaming
  profile carries the non-roaming files and the data with it. Nothing in this design depends
  on the operating system's notion of roaming, and the data root decision (DATA.md section 0)
  is not revised.
- **Game-owned non-roaming files beyond the two directories.** The exclusion list names the
  ones the launcher reads. What a game version or a mod writes as a cache is not classified.
- **Lossless playtime under file synchronization** is not designed (section 5).
- **A roaming bundle produced by Flint.** The contract is the file set of section 6. Whether
  Flint also exports and imports it as one unit is not decided.
- **How the `/settings` views report where a value comes from.** The wire shape itself is
  settled: GET reads the resolved union across the files (the instance side across its
  three stores), and a PUT routes each key through the registry to the store of its
  placement. The groups keep their v1 key sets but for `AutomaticJava`: it is an instance key
  (section 3), so a launcher Java PUT that carries it is refused as an unknown setting, and
  the key serves from the instance settings endpoints. What the views do not say is which
  layer a served value came from.
- **Leftovers of the old layout** after their pass — an `instance-state.json`, a `natives/`
  at the old place, the INI chain behind its projection, the `instance.json.pre-layering`
  evidence copy beside a rewritten descriptor, and a `.minecraft/` left beside a
  `minecraft/` that holds anything (section 8): left in place. Only the
  `instance-state.json` of these is still read — the playtime store absorbs it for as long
  as `playtime.json` is absent (section 8), so deleting `playtime.json` revives the trio
  from it; the rest nothing reads. Whether a pass may remove them one day is not decided.
