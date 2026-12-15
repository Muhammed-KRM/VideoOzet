using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Moq;
using VideoOzet.Business.DTOs;
using VideoOzet.Business.Interfaces;
using VideoOzet.Business.Services;
using Xunit;

namespace VideoOzet.UnitTests.Business.Services;

public class PlanningBriefAssistantServiceTests
{
    [Fact]
    public async Task SplitRawPromptIntoFieldsAsync_ShouldParseValidLlmJson()
    {
        var mockProvider = new Mock<ISynthesisProvider>();
        mockProvider
            .Setup(p => p.AskStudioQuestionAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync("""
                {
                  "odak": "Adl-i İlahi (İlahi Adalet)",
                  "planlamaBrifi": "1. Kısım: Mutahhari ve Murat Aydoğdu merkezli İslam yorumu.\n2. Kısım: Karma, Taoizm, Pagan ve Batı felsefeleri ile karşılaştırma.",
                  "ekTonTalimati": "Vaaz değil entelektüel belgesel dili, steelman yaklaşımı."
                }
                """);

        var svc = new PlanningBriefAssistantService(mockProvider.Object);
        var result = await svc.SplitRawPromptIntoFieldsAsync("ROL VE GÖREV: Sen senaristisin... \"Adl-i İlahi\" ...");

        result.Odak.Should().Be("Adl-i İlahi (İlahi Adalet)");
        result.PlanlamaBrifi.Should().Contain("Mutahhari").And.Contain("Taoizm");
        result.EkTonTalimati.Should().Contain("steelman");
    }

    [Fact]
    public async Task SplitRawPromptIntoFieldsAsync_ShouldFallbackDeterministically_WhenLlmReturnsMockOrInvalid()
    {
        var mockProvider = new Mock<ISynthesisProvider>();
        mockProvider
            .Setup(p => p.AskStudioQuestionAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync("[Mock Özet]");

        var rawPrompt = """
            ROL VE GÖREV:
            Sen üst düzey bir belgesel senaristi ve YouTube içerik mimarısın.

            ### 1. ANA KONU
            **"ADL-İ İLAHİ (İLAHİ ADALET)"**
            - 1. Kısım: Şehit Murtaza Mutahhari ve Dr. Murat Aydoğdu merkezli İslam yorumu.
            - 2. Kısım: Karma, Taoizm, Antik Mısır Ma'at ve diğer dinlerle sürekli İslam karşılaştırması.

            ### 3. ÜSLUP VE ANLATI KALİTESİ
            Vaaz değil entelektüel belgesel dili kullan; düşünürleri diyalog halinde konuştur.
            """;

        var svc = new PlanningBriefAssistantService(mockProvider.Object);
        var result = await svc.SplitRawPromptIntoFieldsAsync(rawPrompt);

        result.Odak.Should().Be("ADL-İ İLAHİ (İLAHİ ADALET)");
        result.PlanlamaBrifi.Should().Contain("Mutahhari").And.Contain("Taoizm");
        result.PlanlamaBrifi.Should().NotContain("ROL VE GÖREV");
        result.EkTonTalimati.Should().Contain("entelektüel belgesel dili");
    }

    [Fact]
    public async Task ExtractRagSearchQueriesAsync_ShouldStripMetaNoiseAndExtractConceptualQueries_OnFallback()
    {
        var mockProvider = new Mock<ISynthesisProvider>();
        mockProvider
            .Setup(p => p.AskStudioQuestionAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new System.TimeoutException("timeout"));

        var svc = new PlanningBriefAssistantService(mockProvider.Object);
        var brief = """
            - YouTube retention ve %70 ağırlık ile Murtaza Mutahhari Adl-i İlahi kozmik denge
            - Karma Samsara Hinduizm ve Budizm ile İslam karşılaştırması
            - Taoizm Tao Te Ching ve Gök Tengri Türk Mitolojisi
            """;

        var queries = await svc.ExtractRagSearchQueriesAsync("Adl-i İlahi", brief, new[] { "tr", "en" });

        queries.Should().Contain("Adl-i İlahi");
        queries.Should().Contain(q => q.Contains("Murtaza Mutahhari") && !q.Contains("YouTube") && !q.Contains("retention") && !q.Contains("70"));
        queries.Should().Contain(q => q.Contains("Taoizm") && q.Contains("Gök Tengri"));
    }

    [Fact]
    public async Task SuggestEpisodeProductionDirectiveAsync_ShouldReturnTailoredDirectiveFromLlm()
    {
        var mockProvider = new Mock<ISynthesisProvider>();
        mockProvider
            .Setup(p => p.AskStudioQuestionAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync("""
                {
                  "onerilenUretimTalimati": "1) Mutahhari ve Murat Aydoğdu omurgasını koru.\n2) Karma ve Taoizm karşılaştırmalarında İslam ile doğrudan yüzleşme kur.\n3) Her bölüm bağımsız izlenebilir olsun."
                }
                """);

        var svc = new PlanningBriefAssistantService(mockProvider.Object);
        var episodes = new List<SuggestedDirectiveEpisodeSummaryDto>
        {
            new() { BolumNo = 1, CalismaBasligi = "Adaletin Kozmik Dili", HedefSureDk = 25, AnaFikir = "Mutahhari temeli", Konular = new() { "Kozmik Denge", "Şerrin Ademîliği" } },
            new() { BolumNo = 2, CalismaBasligi = "Doğu'dan Batı'ya İlahi Adalet", HedefSureDk = 30, AnaFikir = "Dinler karşılaştırması", Konular = new() { "Karma", "Taoizm", "Ma'at" } }
        };

        var directive = await svc.SuggestEpisodeProductionDirectiveAsync(
            "Adl-i İlahi",
            "İslam ve diğer dinler karşılaştırması",
            "Belgesel dili",
            "Genel",
            episodes);

        directive.Should().Contain("Mutahhari").And.Contain("Taoizm");
    }

    [Fact]
    public async Task SuggestEpisodeProductionDirectiveAsync_ShouldFallbackDeterministically_WhenLlmUnavailable()
    {
        var mockProvider = new Mock<ISynthesisProvider>();
        mockProvider
            .Setup(p => p.AskStudioQuestionAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(string.Empty);

        var svc = new PlanningBriefAssistantService(mockProvider.Object);
        var episodes = new List<SuggestedDirectiveEpisodeSummaryDto>
        {
            new() { BolumNo = 1, CalismaBasligi = "Adaletin Temeli", HedefSureDk = 20, AnaFikir = "Test", Konular = new() { "Kader" } }
        };

        var directive = await svc.SuggestEpisodeProductionDirectiveAsync(
            "Adl-i İlahi",
            "Karşılaştırmalı analiz",
            "Vaaz değil belgesel üslubu",
            "Genel",
            episodes);

        directive.Should().Contain("Adl-i İlahi");
        directive.Should().Contain("Vaaz değil belgesel üslubu");
        directive.Should().Contain("1 bölümlük seri");
    }
}
