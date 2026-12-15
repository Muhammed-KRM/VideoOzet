using FluentAssertions;
using System.Collections.Generic;
using System.Linq;
using VideoOzet.Business.Infrastructure.AI;
using VideoOzet.Business.Interfaces;
using VideoOzet.Data.Enums;
using Xunit;

namespace VideoOzet.UnitTests.Business.Infrastructure.AI;

public class TextChunkerTests
{
    private readonly TextChunker _chunker;

    public TextChunkerTests()
    {
        _chunker = new TextChunker();
    }

    [Fact]
    public void ChunkText_ShouldReturnEmptyList_WhenTextIsNullOrWhitespace()
    {
        // Act
        var resultNull = _chunker.ChunkText(null);
        var resultEmpty = _chunker.ChunkText("   ");

        // Assert
        resultNull.Should().BeEmpty();
        resultEmpty.Should().BeEmpty();
    }

    [Fact]
    public void ChunkText_ShouldSplitText_WhenTextExceedsMaxTokens()
    {
        // Arrange
        // Create a string with exactly 10 words.
        var text = "bir iki uc dort bes alti yedi sekiz dokuz on";
        var maxTokens = 5;

        // Act
        var result = _chunker.ChunkText(text, maxTokens);

        // Assert
        result.Should().HaveCount(2);
        result[0].Should().Be("bir iki uc dort bes");
        result[1].Should().Be("alti yedi sekiz dokuz on");
    }

    [Fact]
    public void ChunkText_ShouldNotSplitText_WhenTextIsUnderMaxTokens()
    {
        // Arrange
        var text = "bir iki uc";
        var maxTokens = 5;

        // Act
        var result = _chunker.ChunkText(text, maxTokens);

        // Assert
        result.Should().HaveCount(1);
        result[0].Should().Be("bir iki uc");
    }

    [Fact]
    public void ContextualChunkDocument_ShouldSplitSpacelessOrCjkText_WithinMaxCharLimit()
    {
        var chunker = new ContextualTextChunker();
        var cjkText = string.Concat(Enumerable.Repeat("マックスウェーバーの宗教社会学における正統と異端の考察。", 650)); // ~20.800 chars, no spaces

        var chunks = chunker.ChunkDocument(cjkText, new ContextualChunkOptions(
            KaynakBaslik: "Arakawa",
            KaynakTuru: "DOKÜMAN",
            Dil: "ja",
            KullanimTuru: KaynakKullanimTuru.DogrudanReferans,
            TargetWords: 500,
            OverlapWords: 75));

        chunks.Should().HaveCountGreaterThan(3);
        chunks.Should().OnlyContain(c => c.RawText.Length <= 4000);
    }

    [Fact]
    public void ContextualChunkDocument_ShouldChunkNormalMultiSentenceDocument()
    {
        var chunker = new ContextualTextChunker();
        var sentence = "Bu cümle bağlamsal metin parçalayıcısının normal cümle sınırlarında bölme davranışını doğrulamak için yazılmıştır. ";
        var longDoc = string.Concat(Enumerable.Repeat(sentence, 120)); // ~1680 words

        var chunks = chunker.ChunkDocument(longDoc, new ContextualChunkOptions(
            KaynakBaslik: "Test Doc",
            KaynakTuru: "DOKÜMAN",
            Dil: "tr",
            KullanimTuru: KaynakKullanimTuru.DogrudanReferans,
            TargetWords: 500,
            OverlapWords: 75));

        chunks.Should().HaveCountGreaterThan(2);
        chunks.Should().OnlyContain(c => c.RawText.Length <= 4200 && c.ContextualizedText.Contains("Test Doc"));
    }
}
