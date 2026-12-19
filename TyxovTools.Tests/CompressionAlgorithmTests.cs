using TyxovTools.Models;
using Xunit;

namespace TyxovTools.Tests;

public class CompressionAlgorithmTests
{
    // FILE_PROVIDER_COMPRESSION_* values from wofapi.h — authoritative mapping.
    [Theory]
    [InlineData(0u, CompressionAlgorithm.Xpress4K)]
    [InlineData(1u, CompressionAlgorithm.Lzx)]
    [InlineData(2u, CompressionAlgorithm.Xpress8K)]
    [InlineData(3u, CompressionAlgorithm.Xpress16K)]
    public void TryFromProviderValue_MapsKnownValues(uint providerValue, CompressionAlgorithm expected)
    {
        Assert.True(CompressionAlgorithms.TryFromProviderValue(providerValue, out var actual));
        Assert.Equal(expected, actual);
    }

    [Theory]
    [InlineData(4u)]
    [InlineData(99u)]
    public void TryFromProviderValue_RejectsUnknownValues(uint providerValue)
    {
        Assert.False(CompressionAlgorithms.TryFromProviderValue(providerValue, out _));
    }

    [Fact]
    public void EnumValues_MatchWofProviderValues()
    {
        // Guard against silently renumbering the enum, which would break detection.
        Assert.Equal(0, (int)CompressionAlgorithm.Xpress4K);
        Assert.Equal(1, (int)CompressionAlgorithm.Lzx);
        Assert.Equal(2, (int)CompressionAlgorithm.Xpress8K);
        Assert.Equal(3, (int)CompressionAlgorithm.Xpress16K);
    }

    [Fact]
    public void All_ContainsExactlyFourDistinctAlgorithms()
    {
        Assert.Equal(4, CompressionAlgorithms.All.Count);
        Assert.Equal(4, CompressionAlgorithms.All.Distinct().Count());
    }

    [Fact]
    public void Recommended_IsAValidAlgorithm()
    {
        Assert.Contains(CompressionAlgorithms.Recommended, CompressionAlgorithms.All);
    }

    [Theory]
    [InlineData(CompressionAlgorithm.Xpress4K,  "XPRESS4K")]
    [InlineData(CompressionAlgorithm.Xpress8K,  "XPRESS8K")]
    [InlineData(CompressionAlgorithm.Xpress16K, "XPRESS16K")]
    [InlineData(CompressionAlgorithm.Lzx,       "LZX")]
    public void CompactArg_MatchesCompactExeTokens(CompressionAlgorithm algorithm, string expected)
    {
        Assert.Equal(expected, algorithm.CompactArg());
    }

    [Fact]
    public void EveryAlgorithm_HasDisplayNameAndDescription()
    {
        foreach (var algorithm in CompressionAlgorithms.All)
        {
            Assert.False(string.IsNullOrWhiteSpace(algorithm.DisplayName()));
            Assert.False(string.IsNullOrWhiteSpace(algorithm.Description()));
        }
    }
}
