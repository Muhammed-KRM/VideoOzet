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

    [Fact]
    public async Task SuggestEpisodeEditAsync_ShouldReturnStructuredChangesAndPreserveUntouchedScenesAndSourceCodes()
    {
        var mockProvider = new Mock<ISynthesisProvider>();
        mockProvider
            .Setup(p => p.AskStudioQuestionAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync("""
                {
                  "oneriOzeti": "Gençlerin sosyal medya baskısı vurgusu Sahne 2'nin içine doğal bir geçişle eklendi.",
                  "degisiklikler": [
                    {
                      "alan": "Sahne 2",
                      "islem": "Ekleme",
                      "aciklama": "Sosyal medya ve FOMO psikolojisi örneği eklendi.",
                      "oncekiOzet": "İnsan beyninin sıfırlama dürtüsü açıklanır.",
                      "yeniOzet": "İnsan beyninin sıfırlama dürtüsü ile sosyal medyanın dayattığı FOMO baskısı açıklanır."
                    }
                  ],
                  "onerilenBolum": {
                    "calismaBasligi": "Yılbaşı ve İnsan",
                    "hedefSureDk": 20,
                    "kanca": "Mevcut kanca",
                    "anaFikir": "Mevcut ana fikir",
                    "konular": ["Kozmos", "Psikoloji ve Sosyal Medya Baskısı"],
                    "sahneIskeleti": [
                      {
                        "sahneNo": 1,
                        "baslik": "Kozmos ve Takvim",
                        "tahminiSureDk": 10,
                        "aciklamaVeArgumanlar": "Dokunulmamış sahne metni"
                      },
                      {
                        "sahneNo": 2,
                        "baslik": "Zaman Psikolojisi",
                        "tahminiSureDk": 10,
                        "aciklamaVeArgumanlar": "İnsan beyninin sıfırlama dürtüsü ile sosyal medyanın dayattığı FOMO baskısı açıklanır."
                      }
                    ]
                  }
                }
                """);

        var svc = new PlanningBriefAssistantService(mockProvider.Object);
        var req = new SuggestEpisodeEditRequestDto
        {
            Talimat = "Sahne 2'ye sosyal medya baskısı ve FOMO hissi vurgusu ekleyelim",
            MevcutBolum = new EpisodeEditSnapshotDto
            {
                CalismaBasligi = "Yılbaşı ve İnsan",
                HedefSureDk = 20,
                Kanca = "Mevcut kanca",
                AnaFikir = "Mevcut ana fikir",
                Konular = new() { "Kozmos", "Psikoloji" },
                SahneIskeleti = new()
                {
                    new SeriesSceneOutlineItemDto(1, "Kozmos ve Takvim", 10, "Dokunulmamış sahne metni", new() { "video_1.mp4" }),
                    new SeriesSceneOutlineItemDto(2, "Zaman Psikolojisi", 10, "İnsan beyninin sıfırlama dürtüsü açıklanır.", new() { "pdf_2.pdf" })
                }
            }
        };

        var result = await svc.SuggestEpisodeEditAsync("Yılbaşı", "Belgesel üslubu", req);

        result.OneriOzeti.Should().Contain("Sahne 2");
        result.Degisiklikler.Should().ContainSingle(d => d.Alan == "Sahne 2" && d.Islem == "Ekleme");
        result.OnerilenBolum.SahneIskeleti.Should().HaveCount(2);
        result.OnerilenBolum.SahneIskeleti[0].AtananKaynakKodlari.Should().Contain("video_1.mp4");
        result.OnerilenBolum.SahneIskeleti[1].AtananKaynakKodlari.Should().Contain("pdf_2.pdf");
    }

    [Fact]
    public async Task SuggestEpisodeEditAsync_ShouldSupportIterativeRefinementWithPreviousProposal()
    {
        string capturedPrompt = string.Empty;
        var mockProvider = new Mock<ISynthesisProvider>();
        mockProvider
            .Setup(p => p.AskStudioQuestionAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Callback<string, CancellationToken>((p, _) => capturedPrompt = p)
            .ReturnsAsync("""
                {
                  "oneriOzeti": "Önerilen Sahne 2 metni sadeleştirilip 1 cümleye indirildi.",
                  "degisiklikler": [],
                  "onerilenBolum": {
                    "calismaBasligi": "Yılbaşı ve İnsan",
                    "hedefSureDk": 20,
                    "kanca": "Mevcut kanca",
                    "anaFikir": "Mevcut ana fikir",
                    "konular": ["Kozmos"],
                    "sahneIskeleti": [
                      {
                        "sahneNo": 1,
                        "baslik": "Zaman Psikolojisi",
                        "tahminiSureDk": 20,
                        "aciklamaVeArgumanlar": "Sosyal medya baskısı sadeleştirilmiş vurgu."
                      }
                    ]
                  }
                }
                """);

        var svc = new PlanningBriefAssistantService(mockProvider.Object);
        var req = new SuggestEpisodeEditRequestDto
        {
            Talimat = "Daha kısa tutalım",
            OncekiOneriOzeti = "Önceki uzun öneri özeti",
            MevcutBolum = new EpisodeEditSnapshotDto
            {
                CalismaBasligi = "Yılbaşı ve İnsan",
                HedefSureDk = 20,
                Kanca = "Mevcut kanca",
                AnaFikir = "Mevcut ana fikir",
                Konular = new() { "Kozmos" },
                SahneIskeleti = new()
                {
                    new SeriesSceneOutlineItemDto(1, "Zaman Psikolojisi", 20, "İlk metin", new() { "k1" })
                }
            },
            OncekiOnerilenBolum = new EpisodeEditSnapshotDto
            {
                CalismaBasligi = "Yılbaşı ve İnsan",
                HedefSureDk = 20,
                Kanca = "Mevcut kanca",
                AnaFikir = "Mevcut ana fikir",
                Konular = new() { "Kozmos" },
                SahneIskeleti = new()
                {
                    new SeriesSceneOutlineItemDto(1, "Zaman Psikolojisi", 20, "Önceki önerilen uzun metin", new() { "k1" })
                }
            }
        };

        var result = await svc.SuggestEpisodeEditAsync("Yılbaşı", null, req);

        capturedPrompt.Should().Contain("Önceki uzun öneri özeti");
        capturedPrompt.Should().Contain("Önceki önerilen uzun metin");
        result.Degisiklikler.Should().NotBeEmpty("LLM boş degisiklikler döndürse bile deterministik fark üretilmeli");
        result.OnerilenBolum.SahneIskeleti[0].AtananKaynakKodlari.Should().Contain("k1");
    }

    [Fact]
    public async Task SuggestEpisodeEditAsync_ShouldApplyFastPatchFormat_WithoutTouchingUnchangedScenes()
    {
        var mockProvider = new Mock<ISynthesisProvider>();
        mockProvider
            .Setup(p => p.AskStudioQuestionAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync("""
                {
                  "oneriOzeti": "Sadece Sahne 2 içine FOMO vurgusu eklendi; Sahne 1 korundu.",
                  "degisiklikler": [
                    {
                      "alan": "Sahne 2",
                      "islem": "Ekleme",
                      "aciklama": "FOMO vurgusu eklendi",
                      "oncekiOzet": "Eski Sahne 2 metni.",
                      "yeniOzet": "Eski Sahne 2 metni ve FOMO vurgusu."
                    }
                  ],
                  "yama": {
                    "calismaBasligi": null,
                    "hedefSureDk": null,
                    "kanca": null,
                    "anaFikir": null,
                    "eklenecekKonular": ["Sosyal Medya ve FOMO"],
                    "degisenSahneler": [
                      {
                        "sahneNo": 2,
                        "baslik": "Zaman Psikolojisi",
                        "tahminiSureDk": 6,
                        "aciklamaVeArgumanlar": "Eski Sahne 2 metni ve FOMO vurgusu."
                      }
                    ],
                    "silinecekSahneNolari": []
                  }
                }
                """);

        var svc = new PlanningBriefAssistantService(mockProvider.Object);
        var req = new SuggestEpisodeEditRequestDto
        {
            Talimat = "Sahne 2'ye FOMO vurgusu ekle",
            MevcutBolum = new EpisodeEditSnapshotDto
            {
                CalismaBasligi = "Başlık 1",
                HedefSureDk = 11,
                Kanca = "Kanca 1",
                AnaFikir = "Ana Fikir 1",
                Konular = new() { "Kozmos" },
                SahneIskeleti = new()
                {
                    new SeriesSceneOutlineItemDto(1, "Sahne 1 Başlık", 5, "Dokunulmayan sahne", new() { "v1.mp4" }),
                    new SeriesSceneOutlineItemDto(2, "Zaman Psikolojisi", 6, "Eski Sahne 2 metni.", new() { "d1.pdf" })
                }
            }
        };

        var result = await svc.SuggestEpisodeEditAsync("Yılbaşı", null, req);

        result.OnerilenBolum.CalismaBasligi.Should().Be("Başlık 1");
        result.OnerilenBolum.Kanca.Should().Be("Kanca 1");
        result.OnerilenBolum.Konular.Should().Contain(new[] { "Kozmos", "Sosyal Medya ve FOMO" });
        result.OnerilenBolum.SahneIskeleti.Should().HaveCount(2);
        result.OnerilenBolum.SahneIskeleti[0].AciklamaVeArgumanlar.Should().Be("Dokunulmayan sahne");
        result.OnerilenBolum.SahneIskeleti[0].AtananKaynakKodlari.Should().Contain("v1.mp4");
        result.OnerilenBolum.SahneIskeleti[1].AciklamaVeArgumanlar.Should().Be("Eski Sahne 2 metni ve FOMO vurgusu.");
        result.OnerilenBolum.SahneIskeleti[1].AtananKaynakKodlari.Should().Contain("d1.pdf");
    }
}
