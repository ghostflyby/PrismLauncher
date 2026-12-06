// SPDX-License-Identifier: GPL-3.0-only
// SPDX-FileCopyrightText: 2026 FlintLauncher Contributors
// SPDX-FileCopyrightText: 2022-2026 Prism Launcher Contributors
//
// Port of launcher/minecraft/gameoptions/GameOptions.{h,cpp}: the model behind the instance
// "Game Options" page — a flat <key>:<value> view of an instance's minecraft/options.txt.
//
// Format semantics kept byte-compatible with the C++:
//  - Lines are split on '\n' only (a trailing '\r' stays part of the value, exactly like
//    QFile::readLine() + chop(1)).
//  - The key/value separator is the FIRST ':' on the line; keys cannot contain ':', values can.
//    Lines without a ':' are skipped. Neither key nor value is unescaped/trimmed.
//  - A "version:<int>" line is pulled out of the item list into Version (a failed parse or a
//    missing line leaves it 0). On save it is written back FIRST, before every item.

using System.Collections;
using System.Globalization;
using System.Security;
using System.Text;
using TruePath;

namespace FlintLauncher.Core.Minecraft.GameOptions;

public sealed record GameOptionItem(string Key, string Value);

public sealed class GameOptions : IReadOnlyList<GameOptionItem>
{
    // what the file carries: the items and the "version" line
    private sealed record Payload(IReadOnlyList<GameOptionItem> Items, int Version);

    private static readonly StateFormat<Payload> Format = new()
    {
        Read = async path =>
        {
            string content;
            try
            {
                content = await File.ReadAllTextAsync(path.Value);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException
                                      or NotSupportedException or SecurityException)
            {
                return null;
            }

            var items = new List<GameOptionItem>();
            return new Payload(items, Parse(content, items));
        },
        Write = (path, payload) =>
            File.WriteAllBytesAsync(path.Value, Render(payload.Items, payload.Version)),
    };

    private readonly StateStore<Payload> _store;

    private GameOptions(AbsolutePath path, StateStore<Payload> store)
    {
        Path = path;
        _store = store;
    }

    /// <summary>Reads the options file and returns the options over it; a missing file
    /// leaves them empty and <see cref="IsLoaded"/> false.</summary>
    public static async Task<GameOptions> CreateAsync(AbsolutePath path)
    {
        var store = await StateStore<Payload>.CreateAsync(new StateStoreOptions<Payload>
        {
            Path = path,
            Default = () => new Payload([], 0),
            Format = Format,
            MaterializeDefault = false,
        });
        return new GameOptions(path, store);
    }

    /// <summary>The options.txt path (m_path).</summary>
    public AbsolutePath Path { get; }

    /// <summary>Port of isLoaded(): whether the file was there at the store's last
    /// read.</summary>
    public bool IsLoaded => _store.Exists;

    /// <summary>The "version" line value; 0 when absent (m_version).</summary>
    public int Version => _store.Current.Version;

    /// <summary>The loaded key/value pairs (contents), version line excluded.</summary>
    public IReadOnlyList<GameOptionItem> Contents => _store.Current.Items;

    public int Count => Contents.Count;

    public GameOptionItem this[int index] => Contents[index];

    public IEnumerator<GameOptionItem> GetEnumerator() => Contents.GetEnumerator();

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

    /// <summary>Port of reload(): re-reads the file; the previous content is kept when the
    /// file is missing or cannot be opened.</summary>
    /// <returns>Whether the content was replaced.</returns>
    public Task<bool> ReloadAsync(CancellationToken cancellationToken = default) =>
        _store.ReloadAsync(cancellationToken);

    /// <summary>Atomic update of the file. <paramref name="transform"/> receives the items the
    /// file carries — an outside edit since the last read is read first — and returns the
    /// items that replace them; the version line is written as loaded. The function may run
    /// more than once when the file changes before the result lands.</summary>
    /// <returns>The items that landed, once the write is on disk.</returns>
    /// <exception cref="IOException">The file kept changing under the update, or it could not
    /// be written; nothing was written.</exception>
    public async Task<IReadOnlyList<GameOptionItem>> UpdateAsync(
        Func<IReadOnlyList<GameOptionItem>, IReadOnlyList<GameOptionItem>> transform,
        CancellationToken cancellationToken = default) =>
        (await _store.UpdateAsync(payload => payload with { Items = transform(payload.Items).ToList() },
            cancellationToken)).Items;

    // ---- additive item helpers (pure: the list an update's function maps)

    /// <summary>Finds the first item with the given key.</summary>
    public GameOptionItem? Find(string key) => Contents.FirstOrDefault(item => item.Key == key);

    /// <summary>The items with <paramref name="key"/> carrying <paramref name="value"/>: the
    /// first item of the key is replaced in place, and an absent key is appended.</summary>
    public static IReadOnlyList<GameOptionItem> With(IEnumerable<GameOptionItem> items, string key, string value)
    {
        var next = items.ToList();
        var index = next.FindIndex(item => item.Key == key);
        if (index >= 0)
        {
            next[index] = new GameOptionItem(key, value);
        }
        else
        {
            next.Add(new GameOptionItem(key, value));
        }

        return next;
    }

    // ---------------------------------------------------------------- implementation

    private static int Parse(string content, List<GameOptionItem> contents)
    {
        var version = 0;
        // QFile::readLine() splits on '\n' and chops only that character: split with
        // StringSplitOptions.None so empty lines still flow through (and get skipped by the
        // ':' lookup), and keep any '\r' inside the value.
        var lines = content.Split('\n');
        foreach (var line in lines)
        {
            var separatorIndex = line.IndexOf(':');
            if (separatorIndex == -1)
            {
                continue;
            }

            var key = line[..separatorIndex];
            var value = line[(separatorIndex + 1)..];
            if (key == "version")
            {
                version = ParseInt(value);
                continue;
            }

            contents.Add(new GameOptionItem(key, value));
        }

        return version;
    }

    /// <summary>QString::toInt() semantics: base 10, optional leading whitespace/sign, no
    /// trailing anything; failure (including overflow) yields 0.</summary>
    private static int ParseInt(string value)
    {
        if (int.TryParse(value, NumberStyles.AllowLeadingWhite | NumberStyles.AllowLeadingSign,
                CultureInfo.InvariantCulture, out var result))
        {
            return result;
        }

        return 0;
    }

    /// <summary>The file's content for <paramref name="items"/>: the "version" line first
    /// when the version is not zero, then every item as "key:value\n", in UTF-8.</summary>
    private static byte[] Render(IReadOnlyList<GameOptionItem> items, int version)
    {
        var text = new StringBuilder();
        if (version != 0)
        {
            text.Append("version:").Append(version.ToString(CultureInfo.InvariantCulture)).Append('\n');
        }

        foreach (var item in items)
        {
            text.Append(item.Key).Append(':').Append(item.Value).Append('\n');
        }

        return Encoding.UTF8.GetBytes(text.ToString());
    }
}
