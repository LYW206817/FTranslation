using System.Diagnostics;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Security.Cryptography;
using System.Text.Json;
using FastTranslation.Core;

try
{
    switch (args)
    {
        case ["check-build-key", var buildPin]:
            CheckKey(Environment.GetEnvironmentVariable("FT_UPDATE_BUILD_SPKI"), ReadApprovedFingerprint(buildPin));
            break;

        case ["check-package-key", var app, var packagePin]:
            _ = GetOfficialEmbeddedKey(app, packagePin);
            break;

        case ["payload", var draft, var payloadOutput]:
            File.WriteAllBytes(payloadOutput, ReadManifest(draft).GetSigningPayload());
            break;

        case ["attach", var unsignedDraft, var signaturePath, var signedOutput]:
            var unsigned = ReadManifest(unsignedDraft);
            var signature = File.ReadAllText(signaturePath).Trim();
            if (Convert.FromBase64String(signature).Length == 0)
                throw new InvalidDataException("A detached Base64 signature is required.");
            File.WriteAllText(signedOutput, JsonSerializer.Serialize(new
            {
                schema = UpdateManifest.Schema,
                payload = new
                {
                    version = unsigned.Version.ToString(),
                    url = unsigned.DownloadUrl,
                    sha256 = unsigned.Sha256,
                    size = unsigned.SizeBytes,
                    notes = unsigned.Notes,
                },
                signature,
            }));
            break;

        case ["precheck", var assembly, var pin, var setup, var firstManifest, var secondManifest, var firstTarget, var secondTarget]:
            if (!UpdateChannel.ManifestUrls.SequenceEqual([firstTarget, secondTarget], StringComparer.Ordinal))
                throw new InvalidDataException("Only the two exact approved v2 destinations are allowed.");
            var manifestBytes = File.ReadAllBytes(firstManifest);
            if (!manifestBytes.AsSpan().SequenceEqual(File.ReadAllBytes(secondManifest)))
                throw new InvalidDataException("The two v2 manifest files differ.");
            var published = ReadSignedManifest(firstManifest, assembly, pin);
            var expectedFile = SetupFileName(published.Version);
            var version = published.Version.ToString();
            var embeddedAppVersion = FileVersionInfo.GetVersionInfo(assembly).ProductVersion?.Split('+', 2)[0];
            if (Path.GetFileName(setup) != expectedFile || embeddedAppVersion != version
                || FileVersionInfo.GetVersionInfo(setup).ProductVersion?.Trim() != version)
                throw new InvalidDataException("Setup and staged app versions must match the signed manifest.");
            using (var stream = File.OpenRead(setup))
            {
                if (stream.Length != published.SizeBytes || Convert.ToHexStringLower(SHA256.HashData(stream)) != published.Sha256)
                    throw new InvalidDataException("Final Setup size or SHA-256 does not match the signed manifest.");
            }
            Console.WriteLine("PRECHECK-PASS. DistributionReady=false. Isolated guest validation and publication approval are separate.");
            break;

        case ["check-published", var expectedManifest, var expectedAssembly, var expectedPin]:
            _ = ReadSignedManifest(expectedManifest, expectedAssembly, expectedPin);
            var expectedBytes = File.ReadAllBytes(expectedManifest);
            using (var http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false })
            {
                Timeout = TimeSpan.FromSeconds(20),
                MaxResponseContentBufferSize = UpdateManifest.MaxManifestChars * 4,
            })
            {
                foreach (var endpoint in UpdateChannel.ManifestUrls)
                {
                    var bytes = await http.GetByteArrayAsync(endpoint);
                    if (!bytes.AsSpan().SequenceEqual(expectedBytes))
                        throw new InvalidDataException($"Published v2 manifest differs from the verified file: {endpoint}");
                    Console.WriteLine($"Verified v2 source: {endpoint}");
                }
            }
            break;

        default:
            Console.Error.WriteLine("Commands: check-build-key, check-package-key, payload, attach, precheck, check-published. See the release playbook.");
            return 2;
    }

    return 0;
}
catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException
    or FormatException or BadImageFormatException or HttpRequestException or OperationCanceledException)
{
    Console.Error.WriteLine(ex.Message);
    return 1;
}

static UpdateManifest ReadManifest(string path)
{
    using var reader = File.OpenText(path);
    if (!UpdateManifest.TryParse(reader.ReadToEnd(), out var manifest, out var error))
        throw new InvalidDataException(error);
    return manifest;
}

static UpdateManifest ReadSignedManifest(string path, string assembly, string pin)
{
    var manifest = ReadManifest(path);
    var key = GetOfficialEmbeddedKey(assembly, pin);
    if (!manifest.VerifySignature(key))
        throw new InvalidDataException("The v2 manifest signature failed against the approved embedded key.");
    // 1.5.14 起允许国内 CDN 的精确包名。保留原入口以核对历史签名清单和回退文件。
    var fileName = SetupFileName(manifest.Version);
    var usesPackageCdn = manifest.Version.CompareTo(new ReleaseVersion(1, 5, 14, 0)) >= 0
        && manifest.DownloadUrl == "https://pkg.ftranslation.cn/dl/" + fileName;
    string[] setupOrigins = manifest.Version.CompareTo(new ReleaseVersion(1, 5, 10, 0)) >= 0
        ? new[] { "https://download.ftransaction.cn/", "https://ftranslation.cn/dl/" }
        : new[] { "https://ft-download.oss-cn-hangzhou.aliyuncs.com/" };
    if (!usesPackageCdn && !System.Array.Exists(setupOrigins, origin => manifest.DownloadUrl == origin + fileName))
        throw new InvalidDataException("The signed URL must be the exact immutable Setup URL for this release's approved origin.");
    return manifest;
}

static string SetupFileName(ReleaseVersion version) => $"FastTranslation-{version}-Setup.exe";

static string ReadApprovedFingerprint(string path)
{
    if (!File.Exists(path))
        throw new InvalidDataException("Official packaging is disabled until the independently approved update SPKI fingerprint is recorded.");
    var fingerprint = File.ReadAllText(path).Trim();
    if (fingerprint.Length != 64 || !fingerprint.All(char.IsAsciiHexDigit))
        throw new InvalidDataException("The approved fingerprint must be a hexadecimal SHA-256 digest of the SPKI DER bytes.");
    return fingerprint;
}

static void CheckKey(string? key, string approved)
{
    var fingerprint = UpdateManifest.GetPublisherKeyFingerprint(key);
    if (fingerprint is null || !fingerprint.Equals(approved, StringComparison.OrdinalIgnoreCase))
        throw new InvalidDataException("The update key must be the approved complete named NIST P-256 SPKI.");
}

static string GetOfficialEmbeddedKey(string path, string pin)
{
    var approved = ReadApprovedFingerprint(pin);
    using var stream = File.OpenRead(path);
    using var pe = new PEReader(stream);
    var metadata = pe.GetMetadataReader();

    var keys = new List<string?>();
    var buildKinds = new List<string?>();
    foreach (var handle in metadata.GetAssemblyDefinition().GetCustomAttributes())
    {
        var attribute = metadata.GetCustomAttribute(handle);
        if (attribute.Constructor.Kind != HandleKind.MemberReference) continue;

        var constructor = metadata.GetMemberReference((MemberReferenceHandle)attribute.Constructor);
        if (constructor.Parent.Kind != HandleKind.TypeReference) continue;
        var type = metadata.GetTypeReference((TypeReferenceHandle)constructor.Parent);
        if (!metadata.StringComparer.Equals(type.Namespace, "System.Reflection")
            || !metadata.StringComparer.Equals(type.Name, "AssemblyMetadataAttribute")) continue;

        var value = metadata.GetBlobReader(attribute.Value);
        if (value.ReadUInt16() != 1) continue;
        switch (value.ReadSerializedString())
        {
            case "UpdateManifestPublicKey":
                keys.Add(value.ReadSerializedString());
                break;
            case "UpdateChannelBuild":
                buildKinds.Add(value.ReadSerializedString());
                break;
        }
    }

    if (keys is not [string key] || buildKinds is not ["Official"])
        throw new InvalidDataException("The staged app DLL must have one embedded update key and an official build marker.");
    CheckKey(key, approved);
    return key;
}
