using System.Security.Cryptography;
using MezzoRecovery.Agent.TapeOperations;
using Xunit;

namespace MezzoRecovery.Agent.Tests.TapeOperations;

/// <summary>FUN-01: each part is signed and sent with the base64 SHA-256 of exactly its bytes.</summary>
public sealed class UploadChecksumTests
{
    [Theory]
    [InlineData(0, 3_000_000)]
    [InlineData(3_000_000, 1_500_001)]
    [InlineData(4_500_000, 1)]
    public async Task APartHashCoversOnlyItsRange(long offset, long length)
    {
        var bytes = new byte[4_500_001];
        new Random(7).NextBytes(bytes);
        var path = Path.GetTempFileName();
        try
        {
            await File.WriteAllBytesAsync(path, bytes);

            var checksum = await TapeMultipartFileUploader.HashPartAsync(path, offset, length, CancellationToken.None);

            Assert.Equal(Convert.ToBase64String(SHA256.HashData(bytes.AsSpan((int)offset, (int)length))), checksum);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task APartPastTheEndOfTheFileFails()
    {
        var path = Path.GetTempFileName();
        try
        {
            await File.WriteAllBytesAsync(path, new byte[10]);

            await Assert.ThrowsAsync<EndOfStreamException>(() =>
                TapeMultipartFileUploader.HashPartAsync(path, 5, 10, CancellationToken.None));
        }
        finally
        {
            File.Delete(path);
        }
    }
}
