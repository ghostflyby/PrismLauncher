// SPDX-License-Identifier: GPL-3.0-only
// SPDX-FileCopyrightText: 2026 FlintLauncher Contributors
//
// The instance-side INI import (read-compat + gate folding): a
// Prism/PolyMC/MultiMC instance.cfg is parsed into the typed instance layer. Flint never
// writes the INI back — the import is the READ half of the dual-track format determination:
//
//   instance directory carries instance.json  -> Flint format (typed reads, JSON writes)
//   otherwise                                 -> instance.cfg is READ-ONLY; the eager
//                                                conversion pass (LegacyInstanceConversion)
//                                                commits the payload below through the
//                                                stores — instance.json for the descriptor
//                                                members, the settings files by placement
//                                                for the config.
//
// gate folding: a layered value imports ONLY when its gate (OverrideMemory & co) is
// present AND true — a gate set to false, or absent (the registered default is false), means
// the C++ OverrideSetting resolved through to the global setting, so the value is treated as
// unset and dropped into inheritance. Gate values are collected ONLY from the Override* keys
// themselves (InstanceConfigKeys.GateIniSpellings) over a FULL file scan: QSettings writes
// instance.cfg keys in ordinal order, so member keys (JavaPath, MaxMemAlloc, …) always sort
// BEFORE their Override* gate — the position must never decide the gate, and a member value
// ("8192" → AsBool=false) must never BE the gate.
//
// The import applies each key through the registry, so the placement column routes the
// value as it lands: the settings families into the settings candidate, the descriptor
// data into the descriptor candidate (docs/reform/LAYERING.md section 3) — the conversion
// carries no placement of its own (docs/reform/LAYERING.md section 8).
//
// The passthrough pair (ConsoleMaxLines/ConsoleOverflowStop) and the java probe quintet are
// non-layered: instance values are dropped — the console pair stays global-only and
// the probe cache is launcher-state.json's path-keyed map.

using FlintLauncher.Core.Settings;
using TruePath;

namespace FlintLauncher.Core.Config;

public static class InstanceIniImporter
{
    /// <summary>The legacy instance.cfg name (read side only — Flint never writes it).</summary>
    public const string LegacyFileName = "instance.cfg";

    /// <summary>Import one instance.cfg into the typed instance layer, split by the
    /// registry's placement. A missing/unreadable file yields empty payloads (the record
    /// defaults take over through the fold).</summary>
    public static InstanceIniImport Import(AbsolutePath iniPath)
    {
        var ini = new IniFile();
        return ini.LoadFile(iniPath) ? Import(ini) : new InstanceIniImport(new InstanceSettingsFile(), new InstanceDescriptorFile());
    }

    /// <summary>The same import over an already-parsed file (the conversion pass parses once
    /// and reads the time trio out of the same document).</summary>
    public static InstanceIniImport Import(IniFile ini)
    {
        var settings = new InstanceSettingsFile();
        var descriptor = new InstanceDescriptorFile();

        // pass 1: collect the gate values — from the Override* keys ONLY, scanning the whole
        // file (INI keys are unique, so a full scan has no first/last ambiguity; the key
        // position relative to its family's value keys is irrelevant by construction).
        // Synonym gate spellings (OverrideCommands/OverrideLaunchCmd both map to the
        // OverrideCommands family) are settled LAST-WINS by file order here, while the C++
        // retrieveValue walks configKeys() primary-first (INISettingsObject.cpp:123 —
        // BaseInstance.cpp:110 declares OverrideCommands first). Only a hand-edited cfg
        // carrying both spellings with conflicting values can tell the difference: the C++
        // write path never produces one (changeSetting writes the primary and removes the
        // synonyms), so Prism-produced data stays unambiguous.
        var gates = new Dictionary<string, bool>(StringComparer.Ordinal);
        foreach (var key in ini.Keys)
        {
            if (InstanceConfigKeys.GateIniSpellings.TryGetValue(key, out var family))
            {
                gates[family] = Variant.AsBool(Variant.FromIniValue(ini.GetValueOrDefault(key) ?? IniValue.Invalid));
            }
        }

        // pass 2: fold the known keys; a layered value survives only behind an explicit
        // gate=true (gate=false AND gate-absent both mean "resolved through to global")
        foreach (var key in ini.Keys)
        {
            if (key == QSettingsIniCodec.ConfigVersionKey)
            {
                continue;
            }

            if (InstanceConfigKeys.Resolve(key) is not { } entry)
            {
                continue; // unknown INI keys stay unread in the cfg (GUI geometry, themes, …)
            }

            if (entry.GateKey is { } family &&
                (!gates.TryGetValue(family, out var enabled) || !enabled))
            {
                continue; // the instance value is treated as unset — inherit
            }

            var value = ini.GetValueOrDefault(key);
            if (value is null || value.ValueKind == IniValue.Kind.Invalid)
            {
                continue;
            }

            // the placement routes the value: a passthrough key has no apply closure, so
            // its instance-side value is not stored anywhere
            if (entry.ApplySettings is { } applySettings)
            {
                settings = applySettings(settings, Variant.FromIniValue(value));
            }
            else if (entry.ApplyDescriptor is { } applyDescriptor)
            {
                descriptor = applyDescriptor(descriptor, Variant.FromIniValue(value));
            }
        }

        return new InstanceIniImport(settings, descriptor);
    }
}

/// <summary>The imported instance layer, already sorted into the two store candidates by
/// the registry's placement (docs/reform/LAYERING.md section 3).</summary>
public sealed record InstanceIniImport(InstanceSettingsFile Settings, InstanceDescriptorFile Descriptor);
