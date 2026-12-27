#!/usr/bin/env dotnet
#:property TargetFramework=net10.0-windows
#:property UseWPF=true
#:property DisableWinExeOutputInference=true
#:property OutputType=Exe
#:property Version=1.0.0
#:property IncludeSourceRevisionInInformationalVersion=false
#:property PublishAot=false
#:property PublishSingleFile=true
#:property SelfContained=false
#:property DebugType=None
#:property ImplicitUsings=enable
#:property Nullable=enable
#:property TreatWarningsAsErrors=true
#:include ../../src/FastTranslation.Core/ReleaseVersion.cs
#:include ../../src/FastTranslation.Core/UpdateManifest.cs

using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using FastTranslation.Core;
using static SigningFiles;

// 独立安装的 Windows 签名器。只处理发版工具锁定的官方候选，不接受任意文件或私钥路径。
internal static class FTReleaseSigner
{
    public static int Main(string[] args)
    {
        try
        {
            if (args is ["self-test"])
            {
                SigningSelfTest.Run();
                Console.WriteLine("TEST-PASS: temporary key, CurrentUser, canonical v2, DER, negative cases. No production key.");
                return 0;
            }
            if (args is not ["check"] && args is not ["sign", _, _])
            {
                Console.Error.WriteLine("Expected check, self-test or sign <signing.bin> <signature.b64>.");
                return 2;
            }

            string home = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "FastTranslationReleaseSigning");
            RequireFolder(home);
            string pin = ReadText("tools/qa/approved-update-key.sha256", 256).Trim().ToLowerInvariant();
            Require(IsDigest(pin), "Invalid approved public fingerprint.");
            string signerHash = CheckProfile(home, pin);
            if (args.Length == 1)
            {
                using var checkedKey = SigningKey.Open(home, pin);
                Console.WriteLine("KEY-PASS: approved P-256 publisher key. No signature generated.");
                return 0;
            }

            var manifest = CandidatePolicy.Validate(Directory.GetCurrentDirectory(), args[1], args[2], pin, signerHash);
            using var key = SigningKey.Open(home, pin);
            string signature = SignVerified(manifest, key);
            WriteNew(args[2], signature);
            Console.WriteLine("SIGN-PASS: authorized candidate verified and signed.");
            return 0;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // 外部错误可能带路径、进程信息或原始输入，不将其转发到发版日志。
            Console.Error.WriteLine("Signing stopped. Check the local profile, candidate, artifacts and public pin.");
            return 1;
        }
    }

    private static string CheckProfile(string home, string pin)
    {
        string exe = Path.Combine(home, "FTReleaseSigner.exe");
        Require(SamePath(Environment.ProcessPath, exe), "Run the registered local executable.");
        using var config = JsonDocument.Parse(ReadSmall(Path.Combine(home, "signer-v1.json"), 4096),
            new JsonDocumentOptions { AllowDuplicateProperties = false });
        var profile = config.RootElement;
        string sha = HashFile(exe);
        Require(profile.GetProperty("schema").GetString() == "ft-release-signer-v1"
            && SamePath(profile.GetProperty("project").GetString(), Directory.GetCurrentDirectory())
            && pin == profile.GetProperty("pin").GetString() && sha == profile.GetProperty("sha256").GetString(),
            "Signer, project or publisher mismatch.");
        return sha;
    }

    internal static string SignVerified(UpdateManifest manifest, ECDsa key)
    {
        byte[] signature = key.SignData(manifest.GetSigningPayload(), HashAlgorithmName.SHA256,
            DSASignatureFormat.Rfc3279DerSequence);
        var signed = manifest with { Signature = Convert.ToBase64String(signature) };
        Require(signed.VerifySignature(Convert.ToBase64String(key.ExportSubjectPublicKeyInfo())),
            "Client verification failed.");
        return signed.Signature;
    }

    internal static void WriteNew(string path, string signature)
    {
        using var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        file.Write(Encoding.ASCII.GetBytes(signature));
        file.Flush(true);
    }
}

internal static class SigningKey
{
    internal static byte[] ContextBinding(string pin) =>
        Encoding.UTF8.GetBytes("FastTranslation.UpdateSigning.Context.v1|" + pin);

    internal static ECDsa Open(string home, string pin) =>
        Unlock(ReadSmall(Path.Combine(home, "ft-release-p256.pkcs8.dpapi"), 4096),
               ReadSmall(Path.Combine(home, "ft-release-context.v1.dpapi"), 8192), pin);

    internal static ECDsa Unlock(byte[] keyFile, byte[] contextFile, string pin)
    {
        byte[] context = ProtectedData.Unprotect(contextFile, ContextBinding(pin), DataProtectionScope.CurrentUser);
        byte[]? pkcs8 = null;
        var key = ECDsa.Create();
        try
        {
            pkcs8 = ProtectedData.Unprotect(keyFile, context, DataProtectionScope.CurrentUser);
            key.ImportPkcs8PrivateKey(pkcs8, out int bytesRead);
            string publicKey = Convert.ToBase64String(key.ExportSubjectPublicKeyInfo());
            Require(bytesRead == pkcs8.Length && UpdateManifest.GetPublisherKeyFingerprint(publicKey) == pin,
                "The key is not the approved P-256 publisher.");
            return key;
        }
        catch
        {
            key.Dispose();
            throw;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(context);
            if (pkcs8 is not null) CryptographicOperations.ZeroMemory(pkcs8);
        }
    }
}

internal static class CandidatePolicy
{
    private const string PackageOrigin = "https://pkg.ftranslation.cn/dl/";

    internal static UpdateManifest Validate(string project, string input, string output, string pin, string signerHash)
    {
        string folder = Path.GetDirectoryName(Path.GetFullPath(input))!;
        string publish = Path.Combine(project, "publish");
        RequireFolder(publish);
        RequireFolder(folder);
        Require(SamePath(Directory.GetParent(folder)?.FullName, publish)
            && SamePath(input, Path.Combine(folder, "signing.bin"))
            && SamePath(output, Path.Combine(folder, "signature.b64")) && !File.Exists(output),
            "Unexpected signing paths.");
        byte[] data = ReadSmall(input, UpdateManifest.MaxManifestChars * 4);
        using var snapshot = JsonDocument.Parse(ReadSmall(Path.Combine(folder, "state.json"), 128 * 1024),
            new JsonDocumentOptions { AllowDuplicateProperties = false });
        var state = snapshot.RootElement;
        string version = state.GetProperty("version").GetString()!;
        Require(ReleaseVersion.TryParse(version, out var release) && release.ToString() == version
            && release.Revision == 0 && SamePath(folder, Path.Combine(publish, $"release-{version}")),
            "Invalid candidate location or version.");
        var draft = ReadText(Path.Combine(folder, "draft.json"), UpdateManifest.MaxManifestChars * 4);
        var manifest = Authorize(state, release, pin, signerHash, draft, data);
        VerifyFiles(folder, Path.Combine(publish, "dist"), manifest, state.GetProperty("payload").GetString()!);
        return manifest;
    }

    internal static UpdateManifest Authorize(JsonElement state, ReleaseVersion release, string pin,
        string signerHash, string draft, byte[] data)
    {
        var signer = state.GetProperty("signing");
        Require(state.GetProperty("sign_started").GetBoolean() && state.GetProperty("site_checked").GetBoolean()
            && !state.TryGetProperty("manifest", out _) && state.GetProperty("pin").GetString() == pin
            && signer.GetProperty("mode").GetString() == "windows" && signer.GetProperty("sha256").GetString() == signerHash,
            "Signing was not authorized for this candidate.");
        Require(ReleaseVersion.TryParse(state.GetProperty("previous").GetString(), out var previous)
            && release.IsNewerThan(previous) && release.ToString() == state.GetProperty("version").GetString(),
            "Version is not a new candidate.");
        var package = state.GetProperty("package");
        var expected = new UpdateManifest(release, $"{PackageOrigin}FastTranslation-{release}-Setup.exe",
            package.GetProperty("sha256").GetString()!, package.GetProperty("size").GetInt64(),
            state.GetProperty("notes").GetString()!);
        Require(UpdateManifest.TryParse(draft, out var parsed, out _) && parsed == expected
            && data.AsSpan().SequenceEqual(expected.GetSigningPayload()), "Invalid draft or non-canonical payload.");
        return expected;
    }

    private static void VerifyFiles(string folder, string installerFolder, UpdateManifest manifest, string inventoryHash)
    {
        string version = manifest.Version.ToString();
        string appFolder = Path.Combine(folder, "app");
        RequireFolder(appFolder);
        RequireFolder(installerFolder);
        string app = Path.Combine(appFolder, "FastTranslation.dll");
        string package = Path.Combine(installerFolder, $"FastTranslation-{version}-Setup.exe");
        byte[] inventory = ReadSmall(Path.Combine(folder, "payload-files.json"), 8 * 1024 * 1024);
        Require(Hex(SHA256.HashData(inventory)) == inventoryHash, "Payload inventory changed.");
        using var document = JsonDocument.Parse(inventory);
        Require(HashFile(app) == document.RootElement.GetProperty("FastTranslation.dll").GetString()
            && FileVersionInfo.GetVersionInfo(app).ProductVersion?.Split('+', 2)[0] == version, "Wrong app.");
        Require(HashFile(package) == manifest.Sha256 && new FileInfo(package).Length == manifest.SizeBytes
            && FileVersionInfo.GetVersionInfo(package).ProductVersion?.Trim() == version, "Wrong Setup.");
    }
}

internal static class SigningFiles
{
    internal static void Require(bool condition, string reason)
    {
        if (!condition) throw new InvalidDataException(reason);
    }

    internal static string Hex(byte[] data) => Convert.ToHexStringLower(data);
    internal static bool IsDigest(string pin) => pin.Length == 64 && pin.All(char.IsAsciiHexDigit);
    internal static bool SamePath(string? actual, string expected) => actual is not null && Path.IsPathFullyQualified(actual)
        && Path.GetFullPath(actual).Equals(expected, StringComparison.OrdinalIgnoreCase);

    internal static void RequireFolder(string folder) =>
        Require(Directory.Exists(folder) && !File.GetAttributes(folder).HasFlag(FileAttributes.ReparsePoint),
            "Unexpected folder.");

    private static FileStream OpenFile(string path)
    {
        Require(!File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint), "Unexpected file.");
        return new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
    }

    internal static string HashFile(string path)
    {
        using var file = OpenFile(path);
        return Hex(SHA256.HashData(file));
    }

    internal static string ReadText(string path, int limit) =>
        new UTF8Encoding(false, true).GetString(ReadSmall(path, limit)).TrimStart('\uFEFF');

    internal static byte[] ReadSmall(string path, int limit)
    {
        using var file = OpenFile(path);
        Require(file.Length > 0 && file.Length <= limit, "Unexpected data length.");
        byte[] data = new byte[(int)file.Length];
        file.ReadExactly(data);
        return data;
    }
}

// 测试入口不接收路径。临时私钥只在进程中，测试文件放进独立临时目录。
internal static class SigningSelfTest
{
    internal static void Run()
    {
        using var temporary = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        string spki = Convert.ToBase64String(temporary.ExportSubjectPublicKeyInfo());
        string pin = UpdateManifest.GetPublisherKeyFingerprint(spki)!;
        byte[] secret = temporary.ExportPkcs8PrivateKey();
        byte[] context = RandomNumberGenerator.GetBytes(32);
        try
        {
            byte[] protectedKey = ProtectedData.Protect(secret, context, DataProtectionScope.CurrentUser);
            byte[] binding = ProtectContext(context, pin);
            using var key = SigningKey.Unlock(protectedKey, binding, pin);
            string otherPin = new('0', 64);
            Reject(() => SigningKey.Unlock(protectedKey, binding, otherPin).Dispose());
            Reject(() => SigningKey.Unlock(protectedKey, ProtectContext(context, otherPin), otherPin).Dispose());
            Reject(() => SigningKey.Unlock(protectedKey, ProtectContext(new byte[32], pin), pin).Dispose());
            ExerciseManifest(key, spki, pin);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(context);
            CryptographicOperations.ZeroMemory(secret);
        }
    }

    private static byte[] ProtectContext(byte[] context, string pin) =>
        ProtectedData.Protect(context, SigningKey.ContextBinding(pin), DataProtectionScope.CurrentUser);

    private static void ExerciseManifest(ECDsa key, string spki, string pin)
    {
        var release = new ReleaseVersion(1, 0, 0, 0);
        string fixture = Environment.ProcessPath!;
        var package = new { sha256 = HashFile(fixture), size = new FileInfo(fixture).Length };
        var inventory = JsonSerializer.SerializeToUtf8Bytes(
            new Dictionary<string, string> { ["FastTranslation.dll"] = package.sha256 });
        var signing = new { mode = "windows", sha256 = new string('b', 64) };
        var expected = new UpdateManifest(release, "https://pkg.ftranslation.cn/dl/FastTranslation-1.0.0-Setup.exe",
            package.sha256, package.size, "测试更新\nTest “v2”");
        var state = JsonSerializer.SerializeToElement(new
        {
            version = release.ToString(), previous = "0.0.1", notes = expected.Notes, pin, package, signing,
            sign_started = true, site_checked = true, payload = Hex(SHA256.HashData(inventory)),
        });
        var data = expected.GetSigningPayload();
        string draft = Draft(expected);
        var candidate = CandidatePolicy.Authorize(state, release, pin, signing.sha256, draft, data);
        Reject(() => CandidatePolicy.Authorize(state, release, pin, signing.sha256, draft, [.. data, 10]));
        Reject(() => CandidatePolicy.Authorize(state, release, pin, new string('1', 64), draft, data));
        foreach (var wrong in new[] { expected with { DownloadUrl = "https://example.org/bad.exe" },
            expected with { Sha256 = new string('0', 64) }, expected with { SizeBytes = 42 },
            expected with { Notes = "other" }, expected with { Version = new ReleaseVersion(0, 0, 1, 0) } })
        {
            Reject(() => CandidatePolicy.Authorize(state, release, pin, signing.sha256, Draft(wrong),
                wrong.GetSigningPayload()));
        }
        var signed = candidate with { Signature = FTReleaseSigner.SignVerified(candidate, key) };
        Require(signed.VerifySignature(spki), "Temporary signature not accepted by client.");
        Require(!(signed with { SizeBytes = 42 }).VerifySignature(spki), "Tampered result accepted.");
        ExerciseFiles(state, candidate, inventory, fixture, signed.Signature);
    }

    private static void ExerciseFiles(JsonElement state, UpdateManifest candidate, byte[] inventory,
        string fixture, string signature)
    {
        string pin = state.GetProperty("pin").GetString()!;
        string sha = state.GetProperty("signing").GetProperty("sha256").GetString()!;
        const string TestPrefix = "ft-signer-test-";
        string project = Directory.CreateTempSubdirectory(TestPrefix).FullName;
        try
        {
            string work = Path.Combine(project, "publish", $"release-{candidate.Version}");
            string dist = Path.Combine(project, "publish", "dist");
            string pkg = Path.Combine(dist, $"FastTranslation-{candidate.Version}-Setup.exe");
            Directory.CreateDirectory(dist);
            Directory.CreateDirectory(Path.Combine(work, "app"));
            File.Copy(fixture, pkg);
            File.Copy(fixture, Path.Combine(work, "app", "FastTranslation.dll"));
            File.WriteAllBytes(Path.Combine(work, "payload-files.json"), inventory);
            File.WriteAllText(Path.Combine(work, "state.json"), state.GetRawText());
            File.WriteAllText(Path.Combine(work, "draft.json"), Draft(candidate));
            string input = Path.Combine(work, "signing.bin");
            string output = Path.Combine(work, "signature.b64");
            File.WriteAllBytes(input, candidate.GetSigningPayload());
            Require(CandidatePolicy.Validate(project, input, output, pin, sha) == candidate, "Fixture mismatch.");
            Reject(() => CandidatePolicy.Validate(project, input, output + ".other", pin, sha));
            File.AppendAllText(pkg, "changed");
            Reject(() => CandidatePolicy.Validate(project, input, output, pin, sha));
            FTReleaseSigner.WriteNew(output, signature);
            Reject(() => CandidatePolicy.Validate(project, input, output, pin, sha));
            Require(File.ReadAllText(output) == signature, "Output signature differs.");
        }
        finally
        {
            RequireFolder(project);
            Require(SamePath(Directory.GetParent(project)?.FullName, Path.TrimEndingDirectorySeparator(Path.GetTempPath()))
                && Path.GetFileName(project).StartsWith(TestPrefix, StringComparison.Ordinal), "Unsafe test directory.");
            Directory.Delete(project, recursive: true);
        }
    }

    private static string Draft(UpdateManifest manifest) => JsonSerializer.Serialize(new
    {
        schema = UpdateManifest.Schema, signature = "",
        payload = new { version = manifest.Version.ToString(), url = manifest.DownloadUrl, sha256 = manifest.Sha256,
            size = manifest.SizeBytes, notes = manifest.Notes },
    });

    private static void Reject(Action action)
    {
        try { action(); }
        catch (Exception ex) when (ex is InvalidDataException or CryptographicException) { return; }
        throw new InvalidOperationException("An invalid test case unexpectedly succeeded.");
    }
}
