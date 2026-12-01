using FastTranslation.Core;
using Xunit;

using System.Security.Cryptography;

namespace FastTranslation.Core.Tests;

public class UpdateManifestTests
{
    [Fact]
    public void A_manifest_requires_the_embedded_key_and_a_matching_signature()
    {
        Assert.True(UpdateManifest.TryParse(Json(), out var manifest, out var error), error);
        using var signer = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var key = Convert.ToBase64String(signer.ExportSubjectPublicKeyInfo());
        Assert.False(manifest.VerifySignature(key));
        var signed = manifest with
        {
            Signature = Convert.ToBase64String(signer.SignData(manifest.GetSigningPayload(),
                HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence)),
        };

        Assert.True(signed.VerifySignature(key));
        Assert.False(signed.VerifySignature(null));
        Assert.False((signed with { Notes = "revised release notes" }).VerifySignature(key));
    }

    [Fact]
    public void Signature_RejectsOtherKeysCurvesAndTrailingSpkiData()
    {
        Assert.True(UpdateManifest.TryParse(Json(), out var manifest, out var error), error);
        using var signer = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var wrong = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var otherCurve = ECDsa.Create(ECCurve.NamedCurves.nistP384);
        var spki = signer.ExportSubjectPublicKeyInfo();
        var key = Convert.ToBase64String(spki);
        var signed = manifest with
        {
            Signature = Convert.ToBase64String(signer.SignData(manifest.GetSigningPayload(),
                HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence)),
        };

        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(spki)), UpdateManifest.GetPublisherKeyFingerprint(key));
        Assert.False(signed.VerifySignature(Convert.ToBase64String(wrong.ExportSubjectPublicKeyInfo())));
        Assert.False(signed.VerifySignature(Convert.ToBase64String(otherCurve.ExportSubjectPublicKeyInfo())));
        Assert.Null(UpdateManifest.GetPublisherKeyFingerprint(Convert.ToBase64String(otherCurve.ExportSubjectPublicKeyInfo())));
        Assert.Null(UpdateManifest.GetPublisherKeyFingerprint(Convert.ToBase64String([.. spki, 0])));
    }

    private const string Sha = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";

    private static string Json(
        string version = "1.1.0",
        string url = "https://example.com/FastTranslation-1.1.0-Setup.exe",
        string sha = Sha,
        string size = "53070995")
        => $$"""
            {"schema":"fasttranslation.update.v2","payload":{"version":"{{version}}","url":"{{url}}","sha256":"{{sha}}","size":{{size}},"notes":"中文说明"},"signature":""}
            """;

    [Fact]
    public void Parse_ReadsAWellFormedManifest()
    {
        Assert.True(UpdateManifest.TryParse(Json(), out var manifest, out var error), error);

        Assert.NotNull(manifest);
        Assert.Equal(ReleaseVersion.Parse("1.1.0"), manifest!.Version);
        Assert.Equal("https://example.com/FastTranslation-1.1.0-Setup.exe", manifest.DownloadUrl);
        Assert.Equal(Sha, manifest.Sha256);
        Assert.Equal(53070995, manifest.SizeBytes);
        Assert.Equal("中文说明", manifest.Notes);
    }

    [Fact]
    public void Parse_NormalizesUppercaseHash()
    {
        Assert.True(UpdateManifest.TryParse(Json(sha: Sha.ToUpperInvariant()), out var manifest, out var error), error);
        Assert.Equal(Sha, manifest!.Sha256);
    }

    [Theory]
    [InlineData("")]
    [InlineData("not json")]
    [InlineData("[1,2,3]")]
    [InlineData("{}")]
    public void Parse_RejectsNonManifest(string json)
    {
        Assert.False(UpdateManifest.TryParse(json, out var manifest, out var error));
        Assert.Null(manifest);
        Assert.NotEmpty(error);
    }

    [Fact]
    public void Parse_RejectsLegacyMixedAndDuplicateEnvelopes()
    {
        var valid = Json();
        Assert.False(UpdateManifest.TryParse("""{"version":"1.1.0","url":"https://example.com/x.exe","sha256":"0000000000000000000000000000000000000000000000000000000000000000","size":42}""",
            out _, out _));
        Assert.False(UpdateManifest.TryParse(valid.Insert(1, "\"version\":\"1.1.0\","), out _, out _));
        Assert.False(UpdateManifest.TryParse(valid.Insert(1, "\"schema\":\"fasttranslation.update.v2\","), out _, out _));
        Assert.False(UpdateManifest.TryParse(valid.Replace("fasttranslation.update.v2", "fasttranslation.update.v1"), out _, out _));
        Assert.False(UpdateManifest.TryParse(valid.Replace(",\"signature\":\"\"", ""), out _, out _));
        Assert.False(UpdateManifest.TryParse(valid.Replace("\"notes\":", "\"size\":42,\"notes\":"), out _, out _));
    }

    [Theory]
    // 字段 version
    [InlineData("version")]
    [InlineData("url")]
    [InlineData("sha256")]
    [InlineData("size")]
    public void Parse_RejectsMissingField(string field)
    {
        var json = Json();
        var start = json.IndexOf("\"" + field + "\"", StringComparison.Ordinal);
        Assert.True(start > 0);
        var end = json.IndexOf(',', start);
        if (end < 0) end = json.IndexOf('}', start);
        var broken = json.Remove(start, end - start + (json[end] == ',' ? 1 : 0));
        Assert.False(UpdateManifest.TryParse(broken, out _, out var error));
        Assert.NotEmpty(error);
    }

    [Theory]
    [InlineData("http://example.com/x.exe")]
    [InlineData("ftp://example.com/x.exe")]
    [InlineData("https://example.com/payload.zip")]
    [InlineData("/FastTranslation-1.1.0-Setup.exe")]
    [InlineData("not a url")]
    public void Parse_RejectsUnsafeUrls(string url)
    {
        Assert.False(UpdateManifest.TryParse(Json(url: url), out _, out var error));
        Assert.NotEmpty(error);
    }

    [Theory]
    [InlineData("abc")]
    [InlineData("0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcde")]
    [InlineData("zz23456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef")]
    public void Parse_RejectsBadHash(string sha)
    {
        Assert.False(UpdateManifest.TryParse(Json(sha: sha), out _, out var error));
        Assert.NotEmpty(error);
    }

    [Theory]
    [InlineData("0")]
    [InlineData("-5")]
    [InlineData("\"big\"")]
    public void Parse_RejectsBadSize(string size)
    {
        Assert.False(UpdateManifest.TryParse(Json(size: size), out _, out var error));
        Assert.NotEmpty(error);
    }
}
