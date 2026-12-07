// SPDX-License-Identifier: GPL-3.0-only
// SPDX-FileCopyrightText: 2026 FlintLauncher Contributors
//
// Shared helpers for the mod install/update flow tests (ResourceDownloadTask /
// GetModDependenciesTask / ModUpdateTask): the typed user layer (a real FlintConfigStore,
// seeded with the same values the former in-memory stub registered) and a builder that
// stamps a mc version + mod loader onto the instance's pack profile.

using FlintLauncher.Core.Config;
using FlintLauncher.Core.Instances;
using FlintLauncher.Core.Minecraft;

namespace FlintLauncher.Tests;

/// <summary>Instance + mod folder scaffolding for the install/update flow tests.</summary>
internal sealed class ModInstallTestEnv(string prefix) : IDisposable
{
    private readonly TestTempDir _root = new(prefix);
    private readonly TestGlobalSettings _global = new();

    public string Root => _root.Path;

    public string ModsDir => _root.Child("mods");

    public string IndexDir => _root.Child("mods", ".index");

    public MinecraftInstance CreateInstance(string mcVersion, ModLoaderType loader, string loaderVersion)
    {
        // the typed instance adapter over the env root (instance.json); the fixture's setup is
        // synchronous, so the read completes before the instance is handed out
        var instance = new MinecraftInstance(
            InstanceJsonSettingsObject.CreateAsync(_root.AbsolutePath, _global.Environment)
                .GetAwaiter().GetResult(),
            _root.AbsolutePath);
        _ = instance.Settings; // force the specific-settings load, like the C++ first touch
        var profile = instance.GetPackProfile();
        profile.AppendComponent(new Component(profile, "net.minecraft") { CachedVersion = mcVersion });
        profile.AppendComponent(new Component(profile, LoaderUid(loader)) { CachedVersion = loaderVersion });
        return instance;
    }

    public static string LoaderUid(ModLoaderType loader) => loader switch
    {
        ModLoaderType.Forge => "net.minecraftforge",
        ModLoaderType.NeoForge => "net.neoforged",
        ModLoaderType.Quilt => "org.quiltmc.quilt-loader",
        ModLoaderType.LiteLoader => "com.mumfrey.liteloader",
        _ => "net.fabricmc.fabric-loader",
    };

    public void Dispose() => _root.Dispose();
}
