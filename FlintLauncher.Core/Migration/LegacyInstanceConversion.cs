// SPDX-License-Identifier: GPL-3.0-only
// SPDX-FileCopyrightText: 2026 FlintLauncher Contributors

using FlintLauncher.Core.Config;
using FlintLauncher.Core.Settings;
using FlintLauncher.Core.Validation;
using Microsoft.Extensions.Logging;
using TruePath;
using TruePath.SystemIo;

namespace FlintLauncher.Core.Migration;

/// <summary>The eager instance.cfg → instance.json / settings.json / playtime.json
/// conversion (the config members land in settings.json + .local/settings.json by their
/// placement, docs/reform/LAYERING.md section 3). The game directory settles by a rename
/// wherever an old one is found — .minecraft/ becomes minecraft/ (section 8).</summary>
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
    public static async Task<Result> ConvertAsync(IEnumerable<AbsolutePath> roots, InstanceEnvironment environment)
    {
        var converted = 0;
        var failed = 0;
        var rejected = new List<RejectedLegacyValue>();
        foreach (var dir in Pending(roots))
        {
            try
            {
                if (await ConvertOneAsync(dir, environment, rejected))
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
    /// gate-folded cfg payload through the descriptor store (its write path is where the
    /// rules reach persistence) and is stamped with the current descriptor format version,
    /// the cfg's config members land in the settings files through the settings store, the
    /// runtime time trio lands in playtime.json through the playtime store, the game
    /// directory settles by a rename (docs/reform/LAYERING.md section 8), and the cfg stays
    /// untouched. The stores commit in the order every instance pass keeps — playtime,
    /// settings, descriptor last (instance.json is the discovery marker and the
    /// pre-layering layout's config carrier, docs/reform/LAYERING.md section 8). A value
    /// the rules refuse is not imported and lands in <paramref name="rejected" />. Returns
    /// false when the directory is not pending.</summary>
    public static async Task<bool> ConvertOneAsync(AbsolutePath instanceDir, InstanceEnvironment environment,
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

        // the rename lands FIRST: a failure aborts the conversion before any store file is
        // written, the directory stays pending, and the next pass retries it whole
        SettleGameDirectory(instanceDir, environment.LoggerFactory);

        // the trio's seed lands FIRST: a failure after the config half would leave the
        // directory no longer pending, and the trio has no other seed — this order keeps the
        // retry self-healing. The seed rides the playtime store's ordinary write path (a
        // migration never writes a store file itself) and takes the trio only while the
        // store's file is still absent, so a retry never clobbers the seed it laid before.
        var playtime = new InstancePlaytimeStore(instanceDir, environment);
        await playtime.Loaded;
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

            await playtime.UpdateAsync(_ => state);
        }

        var settings = new InstanceSettingsStore(instanceDir, environment);
        await settings.Loaded;
        var imported = InstanceIniImporter.Import(ini);
        var (layer, refused) = LegacyImportPruning.SettingsLayer(
            imported.Settings, ini, instanceDir.Value,
            candidate => settings.Validate(candidate).Failures);
        foreach (var value in refused)
        {
            rejected?.Add(value);
        }

        var (roamable, local) = settings.Split(layer);
        await settings.UpdateAsync(InstancePlacement.Local, _ => local);
        await settings.UpdateAsync(InstancePlacement.Roamable, _ => roamable);

        var descriptor = new InstanceDescriptorStore(instanceDir, environment);
        // the cfg-only directory has no instance.json yet, so this materializing write
        // stamps the current descriptor version on its own (stamp-on-first-write) — an
        // explicit stamp after it would only re-save the identical bytes
        await descriptor.UpdateAsync(_ => imported.Descriptor);

        return true;
    }

    /// <summary>The game directory settles by a rename, not by a store, wherever an old
    /// one is found (docs/reform/LAYERING.md section 8): an instance directory that carries
    /// .minecraft/ gives it the name minecraft/. An empty minecraft/ — a shell another tool
    /// created under the name — gives way; one that holds anything is the game directory
    /// already: nothing moves, the .minecraft/ copy is left in place, and the duplication
    /// is reported (joining two game directories would be a merge, file against file).
    /// The conversion and the start evolution let a failed move out: the directory stays
    /// pending. Discovery reports it, keeps the instance on the old directory
    /// (<see cref="GameRootOf" />), and retries at the next load.</summary>
    /// <exception cref="IOException">The move did not land; the old directory keeps its
    /// content where it is.</exception>
    internal static void SettleGameDirectory(AbsolutePath instanceDir, ILoggerFactory loggerFactory)
    {
        var dotMinecraft = instanceDir / ".minecraft";
        if (!dotMinecraft.ExistsDirectory())
        {
            return;
        }

        var minecraft = instanceDir / "minecraft";
        if (!IsVacant(minecraft))
        {
            // the category is this static class's name (a static type cannot be a type
            // argument), so the report reads like the rest of the pass's logs
            loggerFactory.CreateLogger(typeof(LegacyInstanceConversion).FullName!).LogWarning(
                "{InstanceDir} carries both minecraft and .minecraft; minecraft stays the game directory and .minecraft is left in place",
                instanceDir.Value);
            return;
        }

        // non-recursive on purpose: the shell was empty a moment ago, and one that received
        // an entry since refuses — which is the failed move it is
        if (minecraft.ExistsDirectory())
        {
            Directory.Delete(minecraft.Value);
        }

        Directory.Move(dotMinecraft.Value, minecraft.Value);
    }

    /// <summary>The game directory of an instance directory as it lies: minecraft/ —
    /// unless the name is vacant while .minecraft/ is a directory, which is then where the
    /// game lies (a move that did not land). A read: nothing settles here.</summary>
    internal static AbsolutePath GameRootOf(AbsolutePath instanceDir)
    {
        var dotMinecraft = instanceDir / ".minecraft";
        return dotMinecraft.ExistsDirectory() && IsVacant(instanceDir / "minecraft")
            ? dotMinecraft
            : instanceDir / "minecraft";
    }

    /// <summary>Whether nothing was created under a directory's name: it is absent, or it
    /// is a directory without a single entry. A directory that cannot be listed is not
    /// vacant — the answer never throws on the game root's many readers.</summary>
    private static bool IsVacant(AbsolutePath dir)
    {
        try
        {
            return !dir.ExistsDirectory() ||
                   !Directory.EnumerateFileSystemEntries(dir.Value).Any();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return false;
        }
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
