using System.Security.Cryptography;
using MezzoRecovery.Agent.TapeOperations;
using Xunit;

namespace MezzoRecovery.Agent.Tests.TapeOperations;

/// <summary>FUN-03: the agent hashes the same bytes the API kept as the header at identification.</summary>
public sealed class HeaderCheckTests
{
    [Fact]
    public void OnlyTheFirst64KiBOfALargeBlockCount()
    {
        var block = new byte[100 * 1024];
        new Random(3).NextBytes(block);
        // The API stores the first 65536 bytes and sends the lowercase hex SHA-256 of them.
        var expected = Convert.ToHexString(SHA256.HashData(block.AsSpan(0, 65536))).ToLowerInvariant();

        Assert.True(TapeRunRunner.HeaderMatches(block, expected));
        block[70_000] ^= 0xff;
        Assert.True(TapeRunRunner.HeaderMatches(block, expected));
        block[10] ^= 0xff;
        Assert.False(TapeRunRunner.HeaderMatches(block, expected));
    }

    [Fact]
    public void ASmallBlockIsHashedWhole()
    {
        byte[] block = [1, 2, 3, 4];
        var expected = Convert.ToHexString(SHA256.HashData(block)).ToLowerInvariant();

        Assert.True(TapeRunRunner.HeaderMatches(block, expected));
        Assert.False(TapeRunRunner.HeaderMatches([1, 2, 3], expected));
    }
}
