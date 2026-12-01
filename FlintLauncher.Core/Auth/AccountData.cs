// SPDX-License-Identifier: GPL-3.0-only
// SPDX-FileCopyrightText: 2026 FlintLauncher Contributors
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
// Port of launcher/minecraft/auth/AccountData.{h,cpp}.
//
// Serialization note (docs/JSON-MIGRATION.md, the accounts.json batch): the wire is the
// typed record set in AccountWire.cs. SaveState()/ResumeStateFromV3() map between the
// ledger (Token/Skin/Cape/MinecraftProfile, the data types below) and those records; the
// C++ per-field lenient reads that were probing QJsonValue tokens are now either record
// semantics (null member = field absent) or mapper validation (the mandatory profile
// attributes, the entitlement fallback). The write shape is ours — standard indented JSON
// via AuthJsonContext; the former Qt sorted-keys byte shape is retired with its byte gate.
//
// Deviations from the C++ original:
//  - Token::extra is a QVariantMap upstream; it stores the Xbox display claims (strings) and,
//    for the MSA token, the whole token-endpoint response flattened to a variant map (which
//    mixes strings and the numeric expires_in). The port stores <see cref="Token.Extra"/> as
//    Dictionary{string,JsonElement} — an owned value bag; the key order on disk is insertion
//    order (the write shape is ours, the QMap sorted-keys note is retired with the byte gate).
//  - QDateTime validity is expressed through nullable DateTimes (Qt uses an invalid QDateTime).
//  - networkError (QNetworkReply::NetworkError) is the HttpStatusCode the auth service answered
//    with, null when no answer arrived.
//  - profileName()'s tr("No Minecraft profile") placeholder is kept as the English literal
//    (the launcher core is not localized).
//  - qWarning()/qDebug() diagnostics are dropped (comment markers where they carried meaning).

using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace FlintLauncher.Core.Auth;

public enum Validity
{
    None,
    Assumed,
    Certain,
}

/// <summary>Port of AccountData::Token.</summary>
public sealed class Token
{
    /// <summary>The token's issue instant ("iat" when saved, epoch seconds). These two are
    /// instants rather than wall-clock readings: DateTimeOffset carries the offset the
    /// source stated, where a DateTime could only tag a Kind and leave the distance from
    /// UTC implicit.</summary>
    public DateTimeOffset? IssueInstant;

    /// <summary>The token's expiry ("exp" when saved, epoch seconds).</summary>
    public DateTimeOffset? NotAfter;

    /// <summary>C++ member token (named Value: NO member — field or property — may carry
    /// the name of its enclosing type Token, CS0542); null when no token was issued.</summary>
    public string? Value { get; set; }

    /// <summary>C++ member refresh_token; null when there is none.</summary>
    public string? RefreshToken;

    /// <summary>QVariantMap extra; values are owned immutable JSON values (strings/numbers/
    /// objects). Storing <see cref="JsonElement"/>s (not nodes) keeps the bag a value bag:
    /// no DeepClone on copy, no shared mutable trees between the auth steps and the ledger.</summary>
    public Dictionary<string, JsonElement> Extra = new();

    public Validity Validity = Validity.None;

    public bool Persistent = true;

    public Token Clone()
    {
        var copy = new Token
        {
            IssueInstant = IssueInstant,
            NotAfter = NotAfter,
            Value = Value,
            RefreshToken = RefreshToken,
            Validity = Validity,
            Persistent = Persistent,
            Extra = new Dictionary<string, JsonElement>(Extra),
        };
        return copy;
    }
}

/// <summary>Port of AccountData::Skin. The texture metadata members are null when the
/// format did not carry them.</summary>
public sealed class Skin
{
    public string? Id;
    public string? Url;
    public string? Variant;

    public byte[] Data = [];
}

/// <summary>Port of AccountData::Cape. The texture metadata members are null when the
/// format did not carry them.</summary>
public sealed class Cape
{
    public string? Id;
    public string? Url;
    public string? Alias;

    public byte[] Data = [];
}

/// <summary>Port of AccountData::MinecraftEntitlement.</summary>
public sealed class MinecraftEntitlement
{
    public bool OwnsMinecraft;

    public bool CanPlayMinecraft;

    public Validity Validity = Validity.None;
}

/// <summary>Port of AccountData::MinecraftProfile. Capes keep the QMap ordering (sorted by
/// id). The members are null while no profile has been fetched.</summary>
public sealed class MinecraftProfile
{
    public string? Id;
    public string? Name;
    public Skin SkinField = new();
    public string? CurrentCape;
    public SortedDictionary<string, Cape> Capes { get; } = new(StringComparer.Ordinal);
    public Validity Validity = Validity.None;
}

public enum AccountType
{
    Msa,
    Offline,
}

public enum AccountState
{
    Unchecked,
    Offline,
    Working,
    Online,
    Disabled,
    Errored,
    Expired,
    Gone,
}

/// <summary>Port of AccountData.</summary>
public sealed class AccountData
{
    /// <summary>Port of saveState(): the per-account wire document ("type", "msa-client-id",
    /// "msa", "utoken", "xrp-mc", "ygg", "profile", "entitlement" members).</summary>
    public AccountJson SaveState()
    {
        var wire = new AccountJson
        {
            Type = Type == AccountType.Msa ? "MSA" : "Offline",
            Ygg = TokenToWire(YggdrasilToken),
            Profile = ProfileToWire(MinecraftProfile),
            Entitlement = EntitlementToWire(MinecraftEntitlement),
        };
        if (Type == AccountType.Msa)
        {
            wire = wire with
            {
                MsaClientId = MsaClientId,
                Msa = TokenToWire(MsaToken),
                Utoken = TokenToWire(UserToken),
                XrpMc = TokenToWire(MojangServicesToken),
            };
        }

        return wire;
    }

    /// <summary>Port of resumeStateFromV3(): false when the type member is unrecognized.
    /// Missing or wrong-kind mandatory members never get here — they fail the wire
    /// deserialization, where AccountList skips the account.</summary>
    public bool ResumeStateFromV3(AccountJson wire)
    {
        switch (wire.Type)
        {
            case "MSA":
                Type = AccountType.Msa;
                break;
            case "Offline":
                Type = AccountType.Offline;
                break;
            default:
                // qWarning() << "Failed to parse account data: type is missing/not recognized.";
                return false;
        }

        if (Type == AccountType.Msa)
        {
            // an absent client id stays absent (the C++ left msaClientID untouched)
            MsaClientId = wire.MsaClientId;
            MsaToken = TokenFromWire(wire.Msa);
            UserToken = TokenFromWire(wire.Utoken);
            MojangServicesToken = TokenFromWire(wire.XrpMc);
        }

        YggdrasilToken = TokenFromWire(wire.Ygg);
        // versions before 7.2 used "offline" as the offline token
        if (YggdrasilToken.Value == "offline")
        {
            YggdrasilToken.Value = "0";
        }

        MinecraftProfile = ProfileFromWire(wire.Profile);
        if (!EntitlementFromWire(wire.Entitlement, MinecraftEntitlement))
        {
            if (MinecraftProfile.Validity != Validity.None)
            {
                MinecraftEntitlement.CanPlayMinecraft = true;
                MinecraftEntitlement.OwnsMinecraft = true;
                MinecraftEntitlement.Validity = Validity.Assumed;
            }
        }

        Validity = MinecraftProfile.Validity;
        return true;
    }

    /// <summary>Yggdrasil access token, as passed to the game; null when none was issued.</summary>
    public string? AccessToken() => YggdrasilToken.Value;

    public string? ProfileId() => MinecraftProfile.Id;

    public string ProfileName() => string.IsNullOrEmpty(MinecraftProfile.Name) ? "No Minecraft profile" : MinecraftProfile.Name;

    public string? LastError() => ErrorString;

    public AccountType Type = AccountType.Msa;

    /// <summary>the MSA client id; null for offline accounts and before it is known.</summary>
    public string? MsaClientId;
    public Token MsaToken = new();
    public Token UserToken = new();
    public Token MojangServicesToken = new();

    public Token YggdrasilToken = new();
    public MinecraftProfile MinecraftProfile = new();
    public MinecraftEntitlement MinecraftEntitlement = new();
    public Validity Validity = Validity.None;

    // runtime only information (not saved with the account); null until assigned / until an error occurred
    public string? InternalId;
    public string? ErrorString;

    /// <summary>networkError: the status the auth service answered with when the account last went
    /// offline (a 5xx), or null when no answer arrived at all (timeout, transport failure).</summary>
    public HttpStatusCode? NetworkError;

    public AccountState AccountState = AccountState.Unchecked;

    // ------------------------------------------------------------------ helpers

    internal static JsonNode? Get(JsonObject obj, string key)
    {
        return obj.TryGetPropertyValue(key, out var node) ? node : null;
    }

    // The QJsonValue probing helpers below serve the AUTH PROTOCOL responses (the session
    // server's texture payload — Parsers), not the accounts.json wire; that one is the typed
    // AccountWire set.

    internal static bool IsString(JsonNode? node)
    {
        return node is JsonValue value && value.TryGetValue<string>(out _);
    }

    internal static string GetString(JsonNode? node)
    {
        return node is JsonValue value && value.TryGetValue<string>(out var s) ? s : "";
    }

    // ------------------------------------------------------------- (de)serialization

    /// <summary>The ledger token → wire (the C++ TokenToJsonv3). A non-persistent token
    /// saves nothing, and an empty token (nothing but iat/exp) saves nothing either.</summary>
    internal static TokenJson? TokenToWire(Token t)
    {
        if (!t.Persistent)
        {
            return null;
        }

        var wire = new TokenJson
        {
            Iat = t.IssueInstant?.ToUnixTimeSeconds(),
            Exp = t.NotAfter?.ToUnixTimeSeconds(),
            Token = t.Value,
            RefreshToken = t.RefreshToken,
            Extra = t.Extra.Count != 0 ? new Dictionary<string, JsonElement>(t.Extra) : null,
        };
        return wire.Token is not null || wire.RefreshToken is not null || wire.Extra is not null
            ? wire
            : null;
    }

    /// <summary>The wire token → ledger (the C++ TokenFromJsonv3): iat/exp are epoch
    /// seconds, a non-empty token grants Assumed validity, null extra entries drop.</summary>
    internal static Token TokenFromWire(TokenJson? wire)
    {
        var token = new Token();
        if (wire is null)
        {
            return token;
        }

        if (wire.Iat is { } iat)
        {
            token.IssueInstant = DateTimeOffset.FromUnixTimeSeconds(iat);
        }

        if (wire.Exp is { } exp)
        {
            token.NotAfter = DateTimeOffset.FromUnixTimeSeconds(exp);
        }

        if (wire.Token is { } value)
        {
            token.Value = value;
            token.Validity = Validity.Assumed;
        }

        if (wire.RefreshToken is { } refreshToken)
        {
            token.RefreshToken = refreshToken;
        }

        if (wire.Extra is { } extra)
        {
            foreach (var (key, element) in extra)
            {
                if (element.ValueKind != JsonValueKind.Null)
                {
                    token.Extra[key] = element;
                }
            }
        }

        return token;
    }

    /// <summary>The ledger profile → wire (the C++ ProfileToJsonv3): an id-less profile
    /// saves nothing; capes keep the QMap ordering (sorted by id, the SortedDictionary).</summary>
    internal static ProfileJson? ProfileToWire(MinecraftProfile p)
    {
        if (p.Id is null)
        {
            return null;
        }

        var capes = new List<CapeJson>();
        foreach (var cape in p.Capes.Values)
        {
            capes.Add(new CapeJson
            {
                // the wire requires the texture trio; an absent member saves as the empty
                // string, like the C++ QString write did
                Id = cape.Id ?? "",
                Url = cape.Url ?? "",
                Alias = cape.Alias ?? "",
                Data = cape.Data.Length != 0 ? Convert.ToBase64String(cape.Data) : null,
            });
        }

        return new ProfileJson
        {
            Id = p.Id,
            Name = p.Name ?? "",
            // an empty current-cape id is the legacy sentinel; save it as absent
            Cape = p.CurrentCape is { Length: > 0 } currentCape ? currentCape : null,
            Skin = new SkinJson
            {
                Id = p.SkinField.Id ?? "",
                Url = p.SkinField.Url ?? "",
                Variant = p.SkinField.Variant ?? "",
                Data = p.SkinField.Data.Length != 0 ? Convert.ToBase64String(p.SkinField.Data) : null,
            },
            Capes = capes.ToArray(),
        };
    }

    /// <summary>The wire profile → ledger (the C++ ProfileFromJsonv3): the mandatory
    /// id/name/skin trio (enforced by the wire), optional textures data (lenient base64),
    /// the cape list and the current-cape reference check. A null profile or an empty
    /// mandated id/name yields the empty profile.</summary>
    internal static MinecraftProfile ProfileFromWire(ProfileJson? wire)
    {
        var profile = new MinecraftProfile();
        if (wire is null)
        {
            return profile;
        }

        if (string.IsNullOrEmpty(wire.Id) || string.IsNullOrEmpty(wire.Name))
        {
            // qWarning() << "mandatory profile attributes are missing or of unexpected type";
            return new MinecraftProfile();
        }

        var skin = wire.Skin;
        profile.Name = wire.Name;
        profile.Id = wire.Id;
        profile.SkinField.Id = skin.Id;
        profile.SkinField.Url = RewriteTextureUrl(skin.Url);
        profile.SkinField.Variant = skin.Variant;
        if (skin.Data is { } skinData)
        {
            profile.SkinField.Data = FromBase64(skinData);
        }

        foreach (var capeWire in wire.Capes ?? [])
        {
            if (capeWire is null)
            {
                // qWarning() << "cape is not an object";
                return new MinecraftProfile();
            }

            var cape = new Cape
            {
                Id = capeWire.Id,
                Url = RewriteTextureUrl(capeWire.Url),
                Alias = capeWire.Alias,
            };
            if (capeWire.Data is { } capeData)
            {
                cape.Data = FromBase64(capeData);
            }

            profile.Capes[cape.Id] = cape;
        }

        // current cape only sticks when it names a cape of the list
        if (wire.Cape is { } currentCape && profile.Capes.ContainsKey(currentCape))
        {
            profile.CurrentCape = currentCape;
        }

        profile.Validity = Validity.Assumed;
        return profile;
    }

    /// <summary>The wire entitlement → ledger (the C++ EntitlementFromJsonv3): false when
    /// the object is absent; both booleans are required by the wire shape.</summary>
    internal static bool EntitlementFromWire(EntitlementJson? wire, MinecraftEntitlement outEntitlement)
    {
        if (wire is null)
        {
            return false;
        }

        outEntitlement.CanPlayMinecraft = wire.CanPlayMinecraft;
        outEntitlement.OwnsMinecraft = wire.OwnsMinecraft;
        outEntitlement.Validity = Validity.Assumed;
        return true;
    }

    /// <summary>The ledger entitlement → wire (the C++ EntitlementToJsonv3): a None-validity
    /// entitlement saves nothing.</summary>
    internal static EntitlementJson? EntitlementToWire(MinecraftEntitlement p)
    {
        return p.Validity == Validity.None
            ? null
            : new EntitlementJson { OwnsMinecraft = p.OwnsMinecraft, CanPlayMinecraft = p.CanPlayMinecraft };
    }

    /// <summary>The http->https textures rewrite, shared by profile parsing and resume.</summary>
    internal static string RewriteTextureUrl(string url)
    {
        return url.Replace("http://textures.minecraft.net", "https://textures.minecraft.net");
    }

    /// <summary>QByteArray::fromBase64 (default lenient mode: whitespace/invalid chars skipped).</summary>
    internal static byte[] FromBase64(string str)
    {
        var sb = new StringBuilder(str.Length);
        foreach (var c in str)
        {
            if (c is >= 'A' and <= 'Z' or >= 'a' and <= 'z' or >= '0' and <= '9' or '+' or '/' or '=')
            {
                sb.Append(c);
            }
        }

        return Convert.FromBase64String(sb.ToString());
    }

    // -------------------------------------------------------- element-bag helpers

    /// <summary>Reads a string out of the extra bag (QJsonValue::toString("") semantics;
    /// a default-initialized element reads as "").</summary>
    internal static string GetString(JsonElement element)
    {
        return element.ValueKind == JsonValueKind.String ? element.GetString() ?? "" : "";
    }

    /// <summary>An extra-bag string value built without touching the reflection serializer
    /// (written through the raw UTF-8 writer, parsed back through the source-gen context).</summary>
    internal static JsonElement StringElement(string value)
    {
        var buffer = new System.Buffers.ArrayBufferWriter<byte>(Encoding.UTF8.GetMaxByteCount(value.Length) + 16);
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStringValue(value);
        }

        return JsonSerializer.Deserialize(buffer.WrittenSpan, AuthJsonContext.Default.JsonElement);
    }
}
