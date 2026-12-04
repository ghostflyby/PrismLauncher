// SPDX-License-Identifier: GPL-3.0-only
// SPDX-FileCopyrightText: 2026 FlintLauncher Contributors

using FlintLauncher.Core.Config;
using FlintLauncher.Core.Settings;
using FlintLauncher.Core.Validation;
using TruePath;
using TruePath.SystemIo;

namespace FlintLauncher.Core.Migration;

/// <summary>The eager instance.cfg → instance.json / playtime.json conversion.</summary>
public static class LegacyInstanceConversion
{
    /// <summary>What the pass did: how many instance directories converted, how many failed
    /// (an IO failure on one directory never stops the walk — the next pass retries it), and
    /// the legacy values the configuration rules refused.</summary>
    // the counts surface with the migration API/UI; the headless port only composes them
    // ReSharper disable NotAccessedPositionalProperty.Global
    public sealed record Result(int Converted, int Failed, IReadOnlyList<RejectedLegacyValue> Rejected)
    // ReSharper restore NotAccessedPositionalProperty.Global
    {
        public static readonly Result None = new(0, 0, []);
    }

    /// <summary>The instance directories that still carry only the legacy cfg (an instance
    /// directory is one carrying instance.json; a cfg-only directory is migration material,
    /// invisible to discovery until this pass converts it).</summary>
    public static IReadOnlyList<AbsolutePath> Pending(IEnumerable<AbsolutePath> roots) =>
        [.. InstanceDirs(roots).Where(IsPending)];

    /// <summary>Convert every pending instance directory under the roots. Idempotent; a
    /// failing directory counts and the walk continues.</summary>
    public static Result Convert(IEnumerable<AbsolutePath> roots, InstanceEnvironment environment)
    {
        var converted = 0;
        var failed = 0;
        var rejected = new List<RejectedLegacyValue>();
        foreach (var dir in Pending(roots))
        {
            try
            {
                if (ConvertOne(dir, environment, rejected))
                {
                    converted++;
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException
                                          or System.Security.SecurityException or NotSupportedException
                                          or ArgumentException or ValidationFailedException)
            {
                failed++;
            }
        }

        return new Result(converted, failed, rejected);
    }

    /// <summary>Convert one instance directory: instance.json materializes from the
    /// gate-folded cfg payload through the instance store (its write path is where the rules
    /// reach persistence), the runtime time trio lands in playtime.json through the playtime
    /// store, and the cfg stays untouched. A value the rules refuse is not imported and lands
    /// in <paramref name="rejected"/>. Returns false when the directory is not pending.</summary>
    public static bool ConvertOne(AbsolutePath instanceDir, InstanceEnvironment environment,
        ICollection<RejectedLegacyValue>? rejected = null)
    {
        if (!IsPending(instanceDir))
        {
            return false;
        }

        var ini = new IniFile();
        if (!ini.LoadFile(instanceDir / InstanceIniImporter.LegacyFileName))
        {
            return false;
        }

        // the trio's seed lands FIRST: a failure after the config half would leave the
        // directory no longer pending, and the trio has no other seed — this order keeps the
        // retry self-healing. The seed rides the playtime store's ordinary write path (a
        // migration never writes a store file itself) and takes the trio only while the
        // store's file is still absent, so a retry never clobbers the seed it laid before.
        var playtime = new InstancePlaytimeStore(instanceDir, environment);
        if (!playtime.Exists)
        {
            var state = new InstancePlaytimeFile();
            if (ReadTime(ini, "lastLaunchTime") is { } lastLaunchTime)
            {
                state = state with { LastLaunchTime = lastLaunchTime };
            }

            if (ReadTime(ini, "lastTimePlayed") is { } lastTimePlayed)
            {
                state = state with { LastTimePlayed = lastTimePlayed };
            }

            if (ReadTime(ini, "totalTimePlayed") is { } totalTimePlayed)
            {
                state = state with { TotalTimePlayed = totalTimePlayed };
            }

            playtime.Update(_ => state);
        }

        var store = new InstanceConfigStore(instanceDir, environment);
        var (layer, refused) = LegacyImportPruning.InstanceLayer(
            InstanceIniImporter.Import(ini), ini, instanceDir.Value,
            candidate => store.Validate(candidate).Failures);
        foreach (var value in refused)
        {
            rejected?.Add(value);
        }

        store.Update(_ => layer);

        return true;
    }

    private static bool IsPending(AbsolutePath dir) =>
        !(dir / "instance.json").ExistsFile() &&
        (dir / InstanceIniImporter.LegacyFileName).ExistsFile();

    private static IEnumerable<AbsolutePath> InstanceDirs(IEnumerable<AbsolutePath> roots)
    {
        foreach (var root in roots)
        {
            if (!root.ExistsDirectory())
            {
                continue;
            }

            foreach (var entry in Directory.EnumerateDirectories(root.Value))
            {
                yield return new AbsolutePath(entry);
            }
        }
    }

    /// <summary>A time the cfg carries as a readable number, or null when it does not — the
    /// member then keeps its default (a failed read never lands as a coerced 0).</summary>
    private static long? ReadTime(IniFile ini, string key) =>
        ini.TryGetValue(key, out var value) && value.ValueKind != IniValue.Kind.Invalid
            ? Variant.ReadLong(Variant.FromIniValue(value))
            : null;
}
