using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Moq;
using VideoOzet.Business.DTOs;
using VideoOzet.Business.Interfaces;
using VideoOzet.Business.Services;
using VideoOzet.Data.Context;
using VideoOzet.Data.Entities;
using VideoOzet.Data.Enums;
using Xunit;

namespace VideoOzet.UnitTests.Business.Services;

public class SourceTopicMapperTests
{
    private static AppDbContext CreateInMemoryDb()
    {
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;
        return new AppDbContext(options);
    }

    [Fact]
    public async Task GetStructuredSourceCardsAsync_ShouldReportProgress_ForCachedAndNewlyExtractedSources()
    {
        using var db = CreateInMemoryDb();
        var egitimId = Guid.NewGuid();
        var video1Id = Guid.NewGuid();
        var video2Id = Guid.NewGuid();

        db.Egitimler.Add(new Egitim { Id = egitimId, Ad = "Test Eğitim" });
        db.Videolar.AddRange(
            new Video
            {
                Id = video1Id,
                EgitimId = egitimId,
                Baslik = "Video 1",
                Sira = 1,
                IslemDurumu = VideoIslemDurumu.Tamamlandi,
                Transcript = new VideoTranscript { VideoId = video1Id, HamMetin = "Adalet ve mizan üzerine kapsamlı bir ders içeriği." }
            },
            new Video
            {
                Id = video2Id,
                EgitimId = egitimId,
                Baslik = "Video 2",
                Sira = 2,
                IslemDurumu = VideoIslemDurumu.Tamamlandi,
                Transcript = new VideoTranscript { VideoId = video2Id, HamMetin = "Karma ve özgür irade karşılaştırması ders notları." }
            });
        await db.SaveChangesAsync();

        var mockChunker = new Mock<ITextChunker>();
        mockChunker.Setup(c => c.ChunkText(It.IsAny<string>(), It.IsAny<int>()))
            .Returns((string t, int _) => new List<string> { t });

        var mockProvider = new Mock<ISynthesisProvider>();
        mockProvider.Setup(p => p.ExtractSourceTopicsAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<int>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync("[{\"Baslik\":\"Ana Kavram\",\"Aciklama\":\"Örnek açıklama\",\"TahminiSureDk\":5}]");

        var mapper = new SourceTopicMapper(db, mockProvider.Object, mockChunker.Object, new Mock<ILogger<SourceTopicMapper>>().Object);

        var snapshots = new List<SourceTopicExtractionProgress>();
        var cards = await mapper.GetStructuredSourceCardsAsync(egitimId, p =>
        {
            snapshots.Add(p);
            return Task.CompletedTask;
        });

        cards.Should().HaveCount(2);
        snapshots.Should().Contain(p => p.ProcessedCount == 1 && p.TotalCount == 2 && p.ExtractedCount == 1);
        snapshots.Should().Contain(p => p.ProcessedCount == 2 && p.TotalCount == 2 && p.ExtractedCount == 2);

        // İkinci çağrıda önbellekten hızlı yüklenmeli
        var secondSnapshots = new List<SourceTopicExtractionProgress>();
        await mapper.GetStructuredSourceCardsAsync(egitimId, p =>
        {
            secondSnapshots.Add(p);
            return Task.CompletedTask;
        });

        secondSnapshots.Should().Contain(p => p.ProcessedCount == 2 && p.CachedCount == 2 && p.FromCache);
        mockProvider.Verify(
            p => p.ExtractSourceTopicsAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<int>(), It.IsAny<int>(), It.IsAny<CancellationToken>()),
            Times.Exactly(2));
    }

    [Fact]
    public async Task GetStructuredSourceCardsAsync_ShouldTripCircuitBreaker_AfterFourConsecutiveLlmFailures()
    {
        using var db = CreateInMemoryDb();
        var egitimId = Guid.NewGuid();
        db.Egitimler.Add(new Egitim { Id = egitimId, Ad = "Hata Test Eğitim" });

        for (int i = 1; i <= 5; i++)
        {
            var vid = Guid.NewGuid();
            db.Videolar.Add(new Video
            {
                Id = vid,
                EgitimId = egitimId,
                Baslik = $"Video {i}",
                Sira = i,
                IslemDurumu = VideoIslemDurumu.Tamamlandi,
                Transcript = new VideoTranscript { VideoId = vid, HamMetin = $"Örnek ders içeriği {i} için uzun metin." }
            });
        }
        await db.SaveChangesAsync();

        var mockChunker = new Mock<ITextChunker>();
        mockChunker.Setup(c => c.ChunkText(It.IsAny<string>(), It.IsAny<int>()))
            .Returns((string t, int _) => new List<string> { t });

        var mockProvider = new Mock<ISynthesisProvider>();
        mockProvider.Setup(p => p.ExtractSourceTopicsAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<int>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("HTTP 503 Service Unavailable"));

        var mapper = new SourceTopicMapper(db, mockProvider.Object, mockChunker.Object, new Mock<ILogger<SourceTopicMapper>>().Object);

        var warnings = new List<string>();
        Func<Task> act = () => mapper.GetStructuredSourceCardsAsync(egitimId, p =>
        {
            if (!string.IsNullOrWhiteSpace(p.WarningMessage))
                warnings.Add(p.WarningMessage);
            return Task.CompletedTask;
        });

        await act.Should().ThrowAsync<InvalidOperationException>()
            .WithMessage("*art arda 4 kaynakta yanıt veremedi*");

        warnings.Should().HaveCount(4);
        mockProvider.Verify(
            p => p.ExtractSourceTopicsAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<int>(), It.IsAny<int>(), It.IsAny<CancellationToken>()),
            Times.Exactly(4));
    }
}
