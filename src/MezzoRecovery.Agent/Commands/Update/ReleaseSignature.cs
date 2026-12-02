using System.Security.Cryptography;

namespace MezzoRecovery.Agent.Commands.Update;

/// <summary>
/// Checks a release file against its detached signature (SEC-09): ECDSA P-256 over SHA-256, DER encoded,
/// as <c>openssl dgst -sha256 -sign</c> writes it in the deploy job (<c>deploy/sign-release.sh</c>).
/// </summary>
internal static class ReleaseSignature
{
    private const string EmbeddedKeyName = "release-signing.pub.pem";

    /// <summary>
    /// The release public key compiled in from <c>deploy/release-signing.pub.pem</c>, or null when the
    /// build carries no key (the committed placeholder).
    /// </summary>
    public static string? EmbeddedPublicKeyPem()
    {
        using var stream = typeof(ReleaseSignature).Assembly.GetManifestResourceStream(EmbeddedKeyName);
        if (stream is null) return null;
        using var reader = new StreamReader(stream);
        var pem = reader.ReadToEnd();
        return pem.Contains("-----BEGIN PUBLIC KEY-----", StringComparison.Ordinal) ? pem : null;
    }

    /// <summary>True when <paramref name="signature"/> is a valid signature of <paramref name="data"/> by the key in <paramref name="publicKeyPem"/>.</summary>
    public static bool Verify(string publicKeyPem, Stream data, byte[] signature)
    {
        using var ecdsa = ECDsa.Create();
        try
        {
            ecdsa.ImportFromPem(publicKeyPem);
        }
        catch (ArgumentException)
        {
            return false;
        }
        catch (CryptographicException)
        {
            return false;
        }

        if (ecdsa.KeySize != 256) return false;

        try
        {
            return ecdsa.VerifyData(data, signature, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence);
        }
        catch (CryptographicException)
        {
            return false;
        }
    }
}
