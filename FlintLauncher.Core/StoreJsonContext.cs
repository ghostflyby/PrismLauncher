// SPDX-License-Identifier: GPL-3.0-only
// SPDX-FileCopyrightText: 2026 FlintLauncher Contributors

using System.Text.Json.Serialization;
using FlintLauncher.Core.Config;
using FlintLauncher.Core.Json;
using FlintLauncher.Core.Migration;
using FlintLauncher.Core.Secrets;
using FlintLauncher.Core.State;
using JdkFind;

namespace FlintLauncher.Core;

/// <summary>The serializer context of the store records (flint.json, instance.json,
/// settings.json + .local/settings.json, playtime.json, launcher-state.json, secrets.json,
/// the migration decision records — the typed-JSON stores of docs/reform/LAYERING.md
/// section 6): one property per line, camelCase members, unset members omitted at write
/// time. The naming policy and the
/// converters are the wire context's, so the member names of files already written keep
/// matching; the wire context itself keeps writing compact with explicit nulls. This is
/// the single registration list of the store roots — the stores' JsonTypeInfo handles
/// come from here.</summary>
[JsonSourceGenerationOptions(WriteIndented = true, PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    Converters = [typeof(AbsolutePathJsonConverter)],
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
// migration decision records — TypedJsonFile root
[JsonSerializable(typeof(MigrationDecisionRecord))]
// launcher-state.json — TypedJsonFile roots
[JsonSerializable(typeof(LauncherState))]
[JsonSerializable(typeof(PlaytimeState))]
[JsonSerializable(typeof(JavaDetectState))]
[JsonSerializable(typeof(JavaDetectEntry))]
[JsonSerializable(typeof(JavaExecutable))]
[JsonSerializable(typeof(UiState))]
// secrets.json — TypedJsonFile root
[JsonSerializable(typeof(SecretsFile))]
// flint.json — TypedJsonFile root: the record domain full set.
// A missing root here is a RUNTIME 500, not a compile error (AOT red line)
[JsonSerializable(typeof(FlintConfigFile))]
[JsonSerializable(typeof(LauncherConfig))]
[JsonSerializable(typeof(ConsoleConfig))]
[JsonSerializable(typeof(GameTimeConfig))]
[JsonSerializable(typeof(WindowConfig))]
[JsonSerializable(typeof(MemoryConfig))]
[JsonSerializable(typeof(PerformanceConfig))]
[JsonSerializable(typeof(NativeLibConfig))]
[JsonSerializable(typeof(CommandsConfig))]
[JsonSerializable(typeof(MinecraftMiscConfig))]
[JsonSerializable(typeof(ModDownloadConfig))]
[JsonSerializable(typeof(JavaConfig))]
[JsonSerializable(typeof(DirsConfig))]
[JsonSerializable(typeof(LanguageConfig))]
[JsonSerializable(typeof(MirrorConfig))]
[JsonSerializable(typeof(ProxyConfig))]
[JsonSerializable(typeof(ApiConfig))]
[JsonSerializable(typeof(ToolsConfig))]
// instance.json — TypedJsonFile roots: the descriptor record the store writes and the
// pre-layering record the instance evolution reads, over the record domain full set. A
// missing root here is a RUNTIME 500, not a compile error (AOT red line)
[JsonSerializable(typeof(InstanceDescriptorFile))]
[JsonSerializable(typeof(LegacyInstanceConfigFile))]
[JsonSerializable(typeof(InstanceIdentityConfig))]
[JsonSerializable(typeof(InstanceLaunchConfig))]
[JsonSerializable(typeof(InstanceJavaConfig))]
[JsonSerializable(typeof(InstanceMemoryConfig))]
[JsonSerializable(typeof(InstanceWindowConfig))]
[JsonSerializable(typeof(InstanceCommandsConfig))]
[JsonSerializable(typeof(InstancePerformanceConfig))]
[JsonSerializable(typeof(InstanceNativeLibConfig))]
[JsonSerializable(typeof(InstanceManagedConfig))]
[JsonSerializable(typeof(InstanceExportConfig))]
[JsonSerializable(typeof(LegacyInstanceExportConfig))]
[JsonSerializable(typeof(InstanceMiscConfig))]
[JsonSerializable(typeof(InstanceConsoleConfig))]
[JsonSerializable(typeof(InstanceGameTimeConfig))]
// settings.json / .local/settings.json — TypedJsonFile roots (the instance config; the
// launch-family records are shared with instance.json above)
[JsonSerializable(typeof(InstanceSettingsFile))]
// playtime.json — TypedJsonFile root (the per-instance time trio)
[JsonSerializable(typeof(InstancePlaytimeFile))]
internal sealed partial class StoreJsonContext : JsonSerializerContext;
