using System.Security.Cryptography;
using System.Text;
using MezzoRecovery.Agent.Commands.Update;
using Xunit;

namespace MezzoRecovery.Agent.Tests.Commands;

/// <summary>
/// The release signature check of <c>mra update</c> (SEC-09). The fixtures were made with the openssl
/// command line, as the deploy job signs, from a throwaway test key that signs nothing else.
/// </summary>
public sealed class ReleaseSignatureTests
{
    private const string TestPublicKey = """
        -----BEGIN PUBLIC KEY-----
        MFkwEwYHKoZIzj0CAQYIKoZIzj0DAQcDQgAEqYkbFxI5wWxAFN+i+KNMIHPnR31s
        bA8zaMGgUixhQcBSbVdrgL4N1Km+u58WuJnAwqvWLQQhQWwdJaS59vm1BQ==
        -----END PUBLIC KEY-----
        """;

    private const string OtherPublicKey = """
        -----BEGIN PUBLIC KEY-----
        MFkwEwYHKoZIzj0CAQYIKoZIzj0DAQcDQgAEnHmwvqta2HwxXqrBCMlTQgrh9Bc2
        Xl1S1bYhXpUroLCtgKWtsb2vD0kw5YigIObIB+mzblazetjPovcm7qua3Q==
        -----END PUBLIC KEY-----
        """;

    private static readonly byte[] Payload = Encoding.ASCII.GetBytes("mra signature test payload\n");

    // openssl dgst -sha256 -sign test.key -out payload.bin.sig payload.bin
    private static readonly byte[] PayloadSignature = Convert.FromBase64String(
        "MEUCIE+9TfHjXUU0qmpEApo/iLBFCILvxEFy1+PlToxAeMBtAiEAzOOPKlpCCrF4aNun5Mhd0LUaJ6AiER3aAkbYJCVOUvU=");

    // The same payload signed with the other key.
    private static readonly byte[] OtherKeySignature = Convert.FromBase64String(
        "MEYCIQDzXtZM8XQ0L3UVY4Qaid+0Qxw8m58Eyhw661LfOQdKdgIhAKbtI1z86hxzysYv3jbLd1xadfjJCtBIpmapoquQ23Ad");

    private static bool Verify(string key, byte[] data, byte[] signature) =>
        ReleaseSignature.Verify(key, new MemoryStream(data), signature);

    [Fact]
    public void AnOpensslSignatureOfTheFileVerifies() =>
        Assert.True(Verify(TestPublicKey, Payload, PayloadSignature));

    [Fact]
    public void AChangedFileFails()
    {
        var tampered = Payload.Append((byte)'x').ToArray();
        Assert.False(Verify(TestPublicKey, tampered, PayloadSignature));
    }

    [Fact]
    public void ASignatureByAnotherKeyFails() =>
        Assert.False(Verify(TestPublicKey, Payload, OtherKeySignature));

    [Fact]
    public void TheRightSignatureWithAnotherKeyFails() =>
        Assert.False(Verify(OtherPublicKey, Payload, PayloadSignature));

    [Theory]
    [InlineData("")]
    [InlineData("not a signature")]
    public void AMalformedSignatureFails(string signature) =>
        Assert.False(Verify(TestPublicKey, Payload, Encoding.ASCII.GetBytes(signature)));

    [Fact]
    public void AKeyThatIsNotPemFails() =>
        Assert.False(Verify("Placeholder. Replace this file with the release signing public key (PEM).", Payload, PayloadSignature));

    [Fact]
    public void AKeyOfAnotherSizeFails()
    {
        using var p384 = ECDsa.Create(ECCurve.NamedCurves.nistP384);
        var signature = p384.SignData(Payload, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence);
        Assert.False(Verify(p384.ExportSubjectPublicKeyInfoPem(), Payload, signature));
    }

    [Fact]
    public void TheEmbeddedKeyIsAPublicKeyOrAbsent()
    {
        Assert.Contains("release-signing.pub.pem", typeof(ReleaseSignature).Assembly.GetManifestResourceNames());

        // The committed placeholder gives null; a real key must import.
        if (ReleaseSignature.EmbeddedPublicKeyPem() is { } pem)
        {
            using var ecdsa = ECDsa.Create();
            ecdsa.ImportFromPem(pem);
            Assert.Equal(256, ecdsa.KeySize);
        }
    }
}
