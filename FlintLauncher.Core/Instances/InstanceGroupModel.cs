// SPDX-License-Identifier: GPL-3.0-only
// SPDX-FileCopyrightText: 2026 FlintLauncher Contributors
// SPDX-FileCopyrightText: 2023 TheKodeToad <TheKodeToad@proton.me>
// SPDX-FileCopyrightText: 2022 Sefa Eyeoglu <contact@scrumplex.net>
//
// This file incorporates work covered by the following copyright and
// permission notice:
//
//     Copyright 2013-2021 MultiMC Contributors
//
//     Licensed under the Apache License, Version 2.0 (the "License");
//     you may not use this file except in compliance with the License.
//     You may obtain a copy of the License at
//
//         http://www.apache.org/licenses/LICENSE-2.0
//
//     Unless required by applicable law or agreed to in writing, software
//     distributed under the License is distributed on an "AS IS" BASIS,
//     WITHOUT WARRANTIES OR CONDITIONS OF ANY KIND, either express or implied.
//     See the License for the specific language governing permissions and
//     limitations under the License.
//
// The instance group model: the SOLE OWNER of both halves the C++ kept together
// in instgroups.json —
//   config side (syncable): the group definitions, group name → member set, in the
//     canonical groups file (<config-root>/groups.json); members are
//     instance UUID references, with unresolvable legacy members (dirnames of
//     instances that are gone or not yet discovered) kept verbatim and converted whenever
//     a discovery resolves them;
//   state side (machine-local): the collapsed/"hidden" flags, keyed by group NAME (no group
//     IDs — the name is the explicit user identifier and follows a rename), persisted
//     into launcher-state.json's ui section.
//
// Port lineage: this is the group half of InstanceList (C++ InstanceList::groupByGroup /
// m_instanceGroupIndex / on_GroupStateChanged), extracted once the launcher-state.json split made the two
// halves heterogeneous (config syncs, state does not).

using System.Text.Json;
using System.Text.Json.Serialization;
using FlintLauncher.Core.IO;
using FlintLauncher.Core.State;
using TruePath;

namespace FlintLauncher.Core.Instances;

/// <summary>The instgroups.json wire shape. The group-name map is the dictionary modeling
/// of the opaque dynamic-key region; formatVersion keeps its dual-shape input compat
/// (number or numeric string — the file literally writes the string "1") through
/// GroupFormatVersionConverter.</summary>
public sealed record GroupFileJson(
    [property: JsonPropertyName("formatVersion"), JsonConverter(typeof(GroupFormatVersionConverter))]
    int Version,
    [property: JsonPropertyName("groups")] Dictionary<string, GroupBodyJson>? Groups,
    [property: JsonPropertyName("ungrouped")]
    GroupBodyJson? Ungrouped);

public sealed record GroupBodyJson(
    [property: JsonPropertyName("instances")]
    List<string?>? Instances,
    [property: JsonPropertyName("hidden")] bool? Hidden);

/// <summary>Input compat for the dual-shape formatVersion: a JSON number uses TryGetInt32
/// (silent reject on overflow), a numeric string parses, everything else fails.</summary>
public sealed class GroupFormatVersionConverter : JsonConverter<int>
{
    public override int Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.Number)
        {
            if (reader.TryGetInt32(out var number))
            {
                return number;
            }
        }
        else if (reader.TokenType == JsonTokenType.String && int.TryParse(reader.GetString(), out var parsed))
        {
            return parsed;
        }

        throw new JsonException("invalid group file format version");
    }

    public override void Write(Utf8JsonWriter writer, int value, JsonSerializerOptions options) =>
        writer.WriteNumberValue(value);
}

[JsonSourceGenerationOptions(WriteIndented = true, PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(GroupFileJson))]
public sealed partial class GroupJsonContext : JsonSerializerContext;

public sealed class InstanceGroupModel
{
    private static readonly StateFormat<GroupFileJson> Format =
        StateFormat<GroupFileJson>.Json(GroupJsonContext.Default.GroupFileJson);

    private readonly Lock _lock = new();
    private readonly AbsolutePath _canonicalFile;
    private readonly IReadOnlyList<AbsolutePath> _legacyFiles;
    private readonly Func<LauncherStateStore?> _stateProvider;
    private readonly SemaphoreSlim _fileGate = new(1, 1);

    // the group file's store, created on first use: the model is built with its list, and a
    // list constructs synchronously
    private StateStore<GroupFileJson>? _file;

    // the store's state until a file reads: the load tells "nothing parsed yet" by it
    private readonly GroupFileJson _noFile = new(GroupFormatVersion, new Dictionary<string, GroupBodyJson>(), null);

    private volatile Func<string, string?>? _resolver;

    // the assignments of the state they were derived from
    private GroupFileJson? _membersSource;
    private IReadOnlyDictionary<string, string> _members = new Dictionary<string, string>(StringComparer.Ordinal);

    private volatile IReadOnlySet<string> _collapsed = new HashSet<string>(StringComparer.Ordinal);

    /// <summary>The state side's store, resolved per use — the owner stamps it after
    /// construction (InstanceList.LauncherState is a settable property).</summary>
    private LauncherStateStore? State => _stateProvider();

    public InstanceGroupModel(AbsolutePath canonicalFile, IReadOnlyList<AbsolutePath> legacyFiles,
        Func<LauncherStateStore?> stateProvider)
    {
        _canonicalFile = canonicalFile;
        _legacyFiles = legacyFiles;
        _stateProvider = stateProvider;
    }

    private async Task<StateStore<GroupFileJson>> FileAsync(CancellationToken cancellationToken)
    {
        await _fileGate.WaitAsync(cancellationToken);
        try
        {
            // the unset state is not written over a missing file: a write that changes
            // nothing must not create one
            _file ??= await StateStore<GroupFileJson>.CreateAsync(new StateStoreOptions<GroupFileJson>
            {
                Path = _canonicalFile,
                Default = () => _noFile,
                Format = Format,
                MaterializeDefault = false,
            });
        }
        finally
        {
            _fileGate.Release();
        }

        return _file;
    }

    // ------------------------------------------------------------------- read accessors

    /// <summary>The assignments the group file defines, their member references
    /// resolved.</summary>
    private IReadOnlyDictionary<string, string> Members
    {
        get
        {
            lock (_lock)
            {
                var file = Volatile.Read(ref _file)?.Current ?? _noFile;
                if (!ReferenceEquals(file, _membersSource))
                {
                    _members = MembersOf(file);
                    _membersSource = file;
                }

                return _members;
            }
        }
    }

    /// <summary>The group of a member reference ("" when ungrouped/unknown). The key is the
    /// instance UUID (the only persistent reference form); a member that could not be
    /// resolved at load/commit time keeps its raw string (a legacy dirname) until a
    /// discovery resolves it.</summary>
    public string GroupOf(string member) =>
        Members.GetValueOrDefault(member, "");

    /// <summary>The group of an instance addressed by either reference form: the uuid first
    /// (the persistent form), then the raw member string (a not-yet-converted dirname, e.g.
    /// written by a staged commit before the instance was discovered).</summary>
    public string GroupOfInstance(string uuid, string dirname)
    {
        var members = Members;
        var group = members.GetValueOrDefault(uuid, "");
        return group.Length != 0 ? group : members.GetValueOrDefault(dirname, "");
    }

    /// <summary>The non-empty groups that currently have members (sorted, like QMap keys).</summary>
    public List<string> GroupNames() =>
        Members.Values.Where(static group => group.Length != 0)
            .Distinct(StringComparer.Ordinal)
            .OrderBy(static group => group, StringComparer.Ordinal)
            .ToList();

    public bool IsCollapsed(string group) => _collapsed.Contains(group);

    // ------------------------------------------------------------------ the update

    /// <summary>Atomic update of the group file. <paramref name="mutate"/> receives the
    /// assignments the file carries — an outside edit since the last read is read first —
    /// member references resolved, and returns the assignments that replace them beside what
    /// the caller wants back. It may run more than once when the file changes before the
    /// result lands.</summary>
    /// <typeparam name="TResult">What the function reports.</typeparam>
    /// <param name="mutate">Maps the member → group assignments to the ones that replace
    /// them and its result.</param>
    /// <param name="cancellationToken">Cancels the update before it runs.</param>
    /// <returns>The result of the run that landed, once the write is on disk.</returns>
    /// <exception cref="IOException">The file changed and does not read as its record, or it
    /// could not be written; nothing was written.</exception>
    public async Task<TResult> UpdateAsync<TResult>(
        Func<IReadOnlyDictionary<string, string>, (IReadOnlyDictionary<string, string> Next, TResult Result)> mutate,
        CancellationToken cancellationToken = default)
    {
        var store = await FileAsync(cancellationToken);
        TResult result = default!;
        await store.UpdateAsync(file =>
        {
            var members = MembersOf(file);
            var (updated, reported) = mutate(members);
            result = reported;
            return SameMembers(updated, members) ? file : ToFile(updated);
        }, cancellationToken);
        return result;
    }

    /// <summary>The assignments a state defines; a file without a "groups" object defines
    /// none.</summary>
    private IReadOnlyDictionary<string, string> MembersOf(GroupFileJson file) =>
        file.Groups is { } groups ? Read(groups, _resolver).Members : [];

    private static bool SameMembers(IReadOnlyDictionary<string, string> left, IReadOnlyDictionary<string, string> right) =>
        left.Count == right.Count &&
        left.All(pair => right.TryGetValue(pair.Key, out var group) && group == pair.Value);

    // ------------------------------------------------------------------ member mutation

    /// <summary>Assign a member to a group ("" = ungroup). Returns true when the assignments
    /// changed.</summary>
    public async Task<bool> SetMemberGroupAsync(string member, string name, CancellationToken cancellationToken = default)
    {
        var previous = await UpdateAsync(
            members => (With(members, member, name), members.GetValueOrDefault(member, "")), cancellationToken);
        await UncollapseWhenEmptyAsync(previous, cancellationToken);
        return previous != name;
    }

    /// <summary>Drop a member (its instance is going away). Returns true when the assignments
    /// changed.</summary>
    public async Task<bool> RemoveMemberAsync(string member, CancellationToken cancellationToken = default)
    {
        var (previous, removed) = await UpdateAsync(members =>
            (Without(members, member), (members.GetValueOrDefault(member, ""), members.ContainsKey(member))),
            cancellationToken);
        if (removed)
        {
            await UncollapseWhenEmptyAsync(previous, cancellationToken);
        }

        return removed;
    }

    // ------------------------------------------------------- group rename / delete

    /// <summary>Rename a group: its members move, and the collapse state follows the NAME
    /// (no group IDs). Returns the members that moved, in no particular order.</summary>
    public async Task<IReadOnlyList<string>> RenameGroupAsync(string src, string dst,
        CancellationToken cancellationToken = default)
    {
        var affected = await UpdateAsync(members => (members.ToDictionary(
            pair => pair.Key, pair => pair.Value == src ? dst : pair.Value, StringComparer.Ordinal),
            MembersIn(members, src)), cancellationToken);
        if (_collapsed.Contains(src))
        {
            await SetCollapsedAsync(src, false, cancellationToken);
            await SetCollapsedAsync(dst, true, cancellationToken);
        }

        return affected;
    }

    /// <summary>Delete a group: its members become ungrouped and its collapse flag goes.
    /// Returns the members that were ungrouped.</summary>
    public async Task<IReadOnlyList<string>> DeleteGroupAsync(string name, CancellationToken cancellationToken = default)
    {
        var affected = await UpdateAsync(members => (members.Where(pair => pair.Value != name)
            .ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal), MembersIn(members, name)),
            cancellationToken);
        await SetCollapsedAsync(name, false, cancellationToken);
        return affected;
    }

    private static List<string> MembersIn(IReadOnlyDictionary<string, string> members, string group) =>
        members.Where(pair => pair.Value == group).Select(pair => pair.Key).ToList();

    // -------------------------------------------------------------- collapse (state side)

    /// <summary>Port of the on_GroupStateChanged slot: the collapse state is
    /// launcher-state.json's, the group file carries definitions only. The set is persisted
    /// before it is adopted: a failed write leaves the previous set, so a retry runs again
    /// instead of finding the state "already changed".</summary>
    public async Task SetCollapsedAsync(string group, bool collapsed, CancellationToken cancellationToken = default)
    {
        var current = _collapsed;
        if (current.Contains(group) == collapsed)
        {
            return;
        }

        var next = new HashSet<string>(current, StringComparer.Ordinal);
        if (collapsed)
        {
            next.Add(group);
        }
        else
        {
            next.Remove(group);
        }

        await PersistCollapsedAsync(next, cancellationToken);
        lock (_lock)
        {
            _collapsed = next;
        }
    }

    /// <summary>Persist the collapse set into launcher-state.json (empty string = the
    /// ungrouped pseudo-group, represented by UiState.UngroupedHidden).</summary>
    private Task PersistCollapsedAsync(IReadOnlySet<string> collapsed, CancellationToken cancellationToken) =>
        State?.UpdateAsync(state => state with { Ui = UiOf(collapsed) }, cancellationToken)
        ?? Task.CompletedTask;

    // ------------------------------------------------------------------------ load/save

    /// <summary>Load the group definitions (retried until a file was actually parsed — the
    /// upstream semantics: a missing file may still appear, e.g. a Prism import landing
    /// instgroups.json mid-session). Returns true when a group file was read and parsed.
    /// The collapse state comes from launcher-state.json first (the owner); a legacy/Prism
    /// group file may still carry "hidden" keys — those seed in as a one-shot read-compat
    /// promote-and-strip. Member references are converted to UUIDs through
    /// <paramref name="uuidResolver"/> (import conversion: legacy files and Prism
    /// imports carry dirnames); a reference that resolves to nothing is kept verbatim.</summary>
    public async Task<bool> LoadAsync(Func<string, string?> uuidResolver, CancellationToken cancellationToken = default)
    {
        _resolver = uuidResolver;

        // the collapse state seeds from launcher-state.json on EVERY attempt (it is
        // the owner; idempotent) — with or without a group file to read
        var collapsed = new HashSet<string>(_collapsed, StringComparer.Ordinal);
        if (State is { } state)
        {
            foreach (var group in state.Current.Ui.HiddenGroups)
            {
                if (group.Length != 0)
                {
                    collapsed.Add(group);
                }
            }

            if (state.Current.Ui.UngroupedHidden)
            {
                // empty string represents ungrouped "group"
                collapsed.Add("");
            }
        }

        lock (_lock)
        {
            _collapsed = collapsed;
        }

        var store = await FileAsync(cancellationToken);

        // a file that was missing may have appeared since the last read
        await store.ReloadAsync(cancellationToken);
        GroupFileJson file;
        var migratingLegacyGroups = false;
        if (!ReferenceEquals(store.Current, _noFile))
        {
            file = store.Current;
        }
        else
        {
            // there, but not the record: the next attempt reads it again
            if (store.Exists)
            {
                return false;
            }

            // canonical file first; when absent, the legacy anchors (the data-root
            // instgroups.json — the Prism import target — then the primary-instance-dir copy
            // upstream used before there was a launcher data dir)
            if (await ReadLegacyFileAsync() is not { } legacy)
            {
                return false;
            }

            migratingLegacyGroups = true;
            file = legacy;
        }

        if (file.Groups is not { } definitions)
        {
            // qWarning: invalid group file. Root entry should be an object carrying 'groups'.
            return false;
        }

        var (members, fileHidden, _) = Read(definitions, uuidResolver);
        var stateSeededHidden = false;
        var fileCarriedHidden = fileHidden.Count != 0;
        foreach (var group in fileHidden)
        {
            if (collapsed.Add(group))
            {
                stateSeededHidden = true;
            }
        }

        if (file.Ungrouped?.Hidden == true)
        {
            fileCarriedHidden = true;
            if (collapsed.Add(""))
            {
                // empty string represents ungrouped "group"
                stateSeededHidden = true;
            }
        }

        lock (_lock)
        {
            _collapsed = collapsed;
        }

        if (stateSeededHidden)
        {
            // newly-learned file flags promote into launcher-state.json
            await PersistCollapsedAsync(_collapsed, cancellationToken);
        }

        if (migratingLegacyGroups)
        {
            // the definitions move to the canonical file, without their flags
            await store.UpdateAsync(_ => ToFile(members), cancellationToken);
        }
        else if (fileCarriedHidden && State is not null)
        {
            // one-shot completion: the state side owns the collapse flags now, so the file
            // must stop carrying them — also when a flag only duplicated the state, the
            // leftover of a pre-fix resurrect cycle that would keep re-seeding otherwise.
            try
            {
                await store.UpdateAsync(WithoutHidden, cancellationToken);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                // best-effort: the next load seeds the flags again
            }
        }

        return true;
    }

    /// <summary>The first legacy anchor that is there, as it parses (null when none is
    /// there, or the first one does not).</summary>
    private async Task<GroupFileJson?> ReadLegacyFileAsync()
    {
        foreach (var legacy in _legacyFiles)
        {
            if (await DurableFile.ReadAsync(legacy) is not { } bytes)
            {
                continue;
            }

            try
            {
                return JsonSerializer.Deserialize(bytes, GroupJsonContext.Default.GroupFileJson);
            }
            catch (JsonException)
            {
                // qCritical: failed to parse instance group file
                return null;
            }
        }

        return null;
    }

    /// <summary>Re-resolve members kept verbatim at load (dirnames of instances not yet
    /// discovered — the promise the load-time comment makes). Called after every discovery
    /// round; a conversion keeps the member's group, and the file is rewritten once when
    /// something actually resolved. Returns whether a member resolved.</summary>
    public async Task<bool> ConvertUnresolvedMembersAsync(Func<string, string?> uuidResolver,
        CancellationToken cancellationToken = default)
    {
        _resolver = uuidResolver;
        var store = await FileAsync(cancellationToken);
        var resolved = false;
        await store.UpdateAsync(file =>
        {
            resolved = false;
            if (file.Groups is not { } groups)
            {
                return file;
            }

            var (members, _, converted) = Read(groups, uuidResolver);
            resolved = converted;
            return converted ? ToFile(members) : file;
        }, cancellationToken);
        return resolved;
    }

    /// <summary>The group file format version (g_GROUP_FILE_FORMAT_VERSION). Upstream
    /// literally wrote the STRING "1"; the typed write emits the number 1 — the read
    /// converter accepts both shapes.</summary>
    public const int GroupFormatVersion = 1;

    /// <summary>The group file as an update writes it: one entry per non-empty group, its
    /// members sorted, and no collapse flag — those live in launcher-state.json. Members are
    /// uuid references; unresolvable legacy members (dirnames kept verbatim at load)
    /// round-trip as they are.</summary>
    private static GroupFileJson ToFile(IReadOnlyDictionary<string, string> members)
    {
        // sorted containers for deterministic QMap-ordered output
        var reverseGroupMap = new SortedDictionary<string, SortedSet<string>>(StringComparer.Ordinal);
        foreach (var (member, group) in members)
        {
            if (group.Length == 0)
            {
                continue;
            }

            if (!reverseGroupMap.TryGetValue(group, out var set))
            {
                set = new SortedSet<string>(StringComparer.Ordinal);
                reverseGroupMap[group] = set;
            }

            set.Add(member);
        }

        var groups = new Dictionary<string, GroupBodyJson>(reverseGroupMap.Count, StringComparer.Ordinal);
        foreach (var (name, list) in reverseGroupMap)
        {
            groups[name] = new GroupBodyJson([.. list], null);
        }

        return new GroupFileJson(GroupFormatVersion, groups, null);
    }

    /// <summary>The file's own content without its collapse flags; an "ungrouped" entry
    /// that is empty without its flag is dropped.</summary>
    private static GroupFileJson WithoutHidden(GroupFileJson file)
    {
        GroupBodyJson? ungrouped = null;
        if (file.Ungrouped is { } body)
        {
            body = body with { Hidden = null };
            if (body.Instances is { Count: > 0 })
            {
                ungrouped = body;
            }
            // else: the stripped body is empty — dropped from the file (the former DOM
            // strip removed the empty "ungrouped" object)
        }

        return new GroupFileJson(
            file.Version,
            file.Groups?.ToDictionary(
                group => group.Key,
                group => group.Value with { Hidden = null }, StringComparer.Ordinal),
            ungrouped);
    }

    /// <summary>The assignments a file's groups define, the group names whose collapse flag
    /// the file still carries, and whether a member reference was converted. A member
    /// reference becomes the instance's uuid through <paramref name="resolver"/> when one
    /// resolves; one that resolves to nothing is kept verbatim.</summary>
    private static (Dictionary<string, string> Members, HashSet<string> Hidden, bool Converted) Read(
        Dictionary<string, GroupBodyJson> groups, Func<string, string?>? resolver)
    {
        var members = new Dictionary<string, string>(StringComparer.Ordinal);
        var hidden = new HashSet<string>(StringComparer.Ordinal);
        var converted = false;
        foreach (var (groupName, groupValue) in groups)
        {
            if (groupName.Length == 0)
            {
                // qWarning: redundant empty group found
                continue;
            }

            if (groupValue is null)
            {
                // qWarning: group 'X' in the group list should be an object
                continue;
            }

            if (groupValue.Instances is not { } instances)
            {
                // qWarning: group 'X' is invalid, it should contain an array called 'instances'
                continue;
            }

            // QJsonValue::toBool(false): only a real JSON true counts
            if (groupValue.Hidden == true)
            {
                hidden.Add(groupName);
            }

            foreach (var value in instances)
            {
                // QJsonValue::toString() yields "" for non-strings
                var member = value ?? "";
                // import conversion: a dirname member becomes the instance's uuid when the
                // current discovery can resolve it; unknown members persist verbatim (the
                // conversion retries on the next load)
                if (resolver?.Invoke(member) is { Length: > 0 } uuid && uuid != member)
                {
                    member = uuid;
                    converted = true;
                }

                members[member] = groupName;
            }
        }

        return (members, hidden, converted);
    }

    private static IReadOnlyDictionary<string, string> With(
        IReadOnlyDictionary<string, string> members, string member, string group)
    {
        var next = new Dictionary<string, string>(members, StringComparer.Ordinal) { [member] = group };
        return next;
    }

    private static IReadOnlyDictionary<string, string> Without(IReadOnlyDictionary<string, string> members,
        string member)
    {
        var next = new Dictionary<string, string>(members, StringComparer.Ordinal);
        next.Remove(member);
        return next;
    }

    // a group that lost its last member is not there to collapse any more
    private Task UncollapseWhenEmptyAsync(string group, CancellationToken cancellationToken) =>
        group.Length != 0 && !Members.Values.Contains(group)
            ? SetCollapsedAsync(group, false, cancellationToken)
            : Task.CompletedTask;

    /// <summary>The UI state carrying a collapse set (empty string = the ungrouped
    /// pseudo-group, UiState.UngroupedHidden).</summary>
    private static UiState UiOf(IReadOnlySet<string> collapsed) => new()
    {
        HiddenGroups = collapsed.Where(static group => group.Length != 0)
            .OrderBy(static group => group, StringComparer.Ordinal)
            .ToList(),
        UngroupedHidden = collapsed.Contains(""),
    };
}
