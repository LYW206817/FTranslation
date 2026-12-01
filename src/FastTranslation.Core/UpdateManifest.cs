using System.Diagnostics.CodeAnalysis;
using System.Formats.Asn1;
using System.Security.Cryptography;
using System.Text.Json;

namespace FastTranslation.Core;

/// <summary>
/// 公共更新通道下发的更新清单。所有字段都在这里校验，因为格式错误或恶意的清单绝不能
/// 流到下载器；格式校验通过后仍须单独验证发布者签名。
/// </summary>
public sealed record UpdateManifest(
    ReleaseVersion Version,
    string DownloadUrl,
    string Sha256,
    long SizeBytes,
    string Notes)
{
    public const string Schema = "fasttranslation.update.v2";
    private const string EcPublicKeyOid = "1.2.840.10045.2.1";
    private const string NistP256Oid = "1.2.840.10045.3.1.7";

    public const int MaxManifestChars = 64 * 1024;
    public const int MaxNotesLength = 2000;
    public string Signature { get; init; } = string.Empty;

    /// <summary>发布工具与客户端使用同一组已规范化字段生成签名数据。</summary>
    public byte[] GetSigningPayload() => JsonSerializer.SerializeToUtf8Bytes(new
    {
        format = Schema,
        version = Version.ToString(),
        url = DownloadUrl,
        sha256 = Sha256,
        size = SizeBytes,
        notes = Notes,
    });

    /// <summary>只有嵌入构建的发布公钥能授权自更新，空公钥降级为手动下载。</summary>
    public bool VerifySignature(string? publicKey)
    {
        if (string.IsNullOrWhiteSpace(Signature) || !IsHttpsExecutable(DownloadUrl))
        {
            return false;
        }

        try
        {
            using var verifier = ECDsa.Create();
            return TryImportPublisherKey(verifier, publicKey, out _)
                && verifier.VerifyData(GetSigningPayload(), Convert.FromBase64String(Signature),
                    HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence);
        }
        catch (Exception ex) when (ex is FormatException or CryptographicException)
        {
            // 发布字段损坏时仍允许通过固定入口手动更新。
            return false;
        }
    }

    public static string? GetPublisherKeyFingerprint(string? publicKey)
    {
        using var verifier = ECDsa.Create();
        return TryImportPublisherKey(verifier, publicKey, out var spki)
            ? Convert.ToHexStringLower(SHA256.HashData(spki)) : null;
    }

    private static bool TryImportPublisherKey(ECDsa verifier, string? publicKey, out byte[] spki)
    {
        spki = [];
        if (string.IsNullOrWhiteSpace(publicKey)) return false;

        try
        {
            spki = Convert.FromBase64String(publicKey);
            // 检查原 SPKI 算法参数，避免将提供程序规范化后的显式参数视作命名曲线。
            var reader = new AsnReader(spki, AsnEncodingRules.DER);
            var key = reader.ReadSequence();
            var algorithm = key.ReadSequence();
            if (algorithm.ReadObjectIdentifier() != EcPublicKeyOid
                || algorithm.ReadObjectIdentifier() != NistP256Oid || algorithm.HasData)
            {
                return false;
            }

            verifier.ImportSubjectPublicKeyInfo(spki, out var read);
            return read == spki.Length && verifier.KeySize == 256;
        }
        catch (Exception ex) when (ex is FormatException or AsnContentException or CryptographicException)
        {
            return false;
        }
    }

    public static bool TryParse(string? json, [NotNullWhen(true)] out UpdateManifest? manifest, out string error)
    {
        manifest = null;

        if (string.IsNullOrWhiteSpace(json)) { error = "manifest is empty"; return false; }
        if (json.Length > MaxManifestChars) { error = $"manifest is larger than {MaxManifestChars} chars"; return false; }

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(json, new JsonDocumentOptions { AllowDuplicateProperties = false });
        }
        catch (JsonException ex)
        {
            error = $"manifest is not valid JSON ({ex.Message})";
            return false;
        }

        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object || root.EnumerateObject().Count() != 3
                || !root.TryGetProperty("schema", out var schema) || schema.ValueKind != JsonValueKind.String
                || schema.GetString() != Schema
                || !root.TryGetProperty("payload", out var payload) || payload.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("signature", out var signature) || signature.ValueKind != JsonValueKind.String)
            {
                error = "manifest must use the pure v2 schema, payload and signature envelope";
                return false;
            }

            if (payload.EnumerateObject().Any(property => property.Name is not ("version" or "url" or "sha256" or "size" or "notes")))
            {
                error = "manifest payload contains an unknown field";
                return false;
            }

            if (!TryReadString(payload, "version", out var versionText, out error)) return false;
            if (!ReleaseVersion.TryParse(versionText, out var version))
            {
                error = $"version '{versionText}' is not major.minor[.patch[.revision]]";
                return false;
            }

            if (!TryReadString(payload, "url", out var url, out error)) return false;
            if (!IsHttpsExecutable(url))
            {
                error = $"url '{url}' must be an absolute HTTPS URL that points at a .exe";
                return false;
            }

            if (!TryReadString(payload, "sha256", out var sha256, out error)) return false;
            sha256 = sha256.Trim().ToLowerInvariant();
            if (sha256.Length != 64 || !IsHex(sha256))
            {
                error = "sha256 must be 64 hex characters";
                return false;
            }

            if (!payload.TryGetProperty("size", out var sizeElement) ||
                sizeElement.ValueKind != JsonValueKind.Number ||
                !sizeElement.TryGetInt64(out var size) ||
                size <= 0)
            {
                error = "'size' must be a positive byte count";
                return false;
            }

            var notes = string.Empty;
            if (payload.TryGetProperty("notes", out var notesElement))
            {
                if (notesElement.ValueKind != JsonValueKind.String || notesElement.GetString()!.Length > MaxNotesLength)
                {
                    error = $"'notes' must be a string of at most {MaxNotesLength} characters";
                    return false;
                }

                notes = notesElement.GetString()!.Trim();
            }

            manifest = new UpdateManifest(version, url, sha256, size, notes)
            {
                Signature = signature.GetString()!.Trim(),
            };
            error = string.Empty;
            return true;
        }
    }

    private static bool TryReadString(JsonElement root, string name, out string value, out string error)
    {
        value = string.Empty;
        if (!root.TryGetProperty(name, out var element) || element.ValueKind != JsonValueKind.String)
        {
            error = $"'{name}' is missing or not a string";
            return false;
        }
        value = (element.GetString() ?? string.Empty).Trim();
        if (value.Length == 0)
        {
            error = $"'{name}' is empty";
            return false;
        }
        error = string.Empty;
        return true;
    }

    private static bool IsHttpsExecutable(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps
        && uri.AbsolutePath.EndsWith(".exe", StringComparison.OrdinalIgnoreCase);

    private static bool IsHex(string value)
    {
        foreach (var c in value)
        {
            if (!char.IsAsciiHexDigit(c)) return false;
        }
        return true;
    }
}
