using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using Moq;
using VideoOzet.Business.DTOs.Academic;
using VideoOzet.Business.DTOs.Video;
using VideoOzet.Business.DTOs.YouTube;
using VideoOzet.Business.Interfaces;
using VideoOzet.Business.Services;
using VideoOzet.Data.Enums;
using Xunit;

namespace VideoOzet.UnitTests.Business.Services;

public class AiSourceScoutServiceTests
{
    private sealed class StubHttpHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _responder;

        public StubHttpHandler(Func<HttpRequestMessage, HttpResponseMessage> responder)
        {
            _responder = responder;
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(_responder(request));
    }

    private static (
        AiSourceScoutService Service,
        Mock<ISynthesisProvider> SynthesisMock,
        Mock<IAcademicResearchService> AcademicMock,
        Mock<IYouTubeSearchService> YoutubeMock,
        Mock<IVideoService> VideoMock) CreateSut(Func<HttpRequestMessage, HttpResponseMessage>? httpResponder = null)
    {
        var handler = new StubHttpHandler(httpResponder ?? (_ => new HttpResponseMessage(HttpStatusCode.NotFound)));
        var httpFactory = new Mock<IHttpClientFactory>();
        httpFactory.Setup(f => f.CreateClient(It.IsAny<string>())).Returns(() => new HttpClient(handler));

        var synthesisMock = new Mock<ISynthesisProvider>();
        var academicMock = new Mock<IAcademicResearchService>();
        var youtubeMock = new Mock<IYouTubeSearchService>();
        var videoMock = new Mock<IVideoService>();

        academicMock.Setup(a => a.SearchAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
                It.IsAny<int?>(), It.IsAny<bool>(), It.IsAny<string>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string q, string src, string lang, int? _, bool _, string _, int _, CancellationToken _) =>
                new AcademicSearchResponseDto { Query = q, Source = src, TotalCount = 0, Items = new() });

        youtubeMock.Setup(y => y.SearchAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new YouTubeSearchResponseDto { Items = new() });

        var service = new AiSourceScoutService(
            synthesisMock.Object,
            academicMock.Object,
            youtubeMock.Object,
            videoMock.Object,
            httpFactory.Object,
            new Mock<ILogger<AiSourceScoutService>>().Object);

        return (service, synthesisMock, academicMock, youtubeMock, videoMock);
    }

    [Fact]
    public async Task ScoutSourcesAsync_ShouldRunDualTrackAndCurator_FilterHallucinatedIds_AndCategorize2x2()
    {
        var (svc, synthesisMock, academicMock, youtubeMock, _) = CreateSut();

        // 1) Planner LLM
        synthesisMock.Setup(s => s.AskStudioQuestionAsync(
                It.Is<string>(p => p.Contains("articlesGeneralTr")),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync("""
                {
                  "englishTopic": "conscience",
                  "articlesGeneralTr": ["vicdan psikoloji"],
                  "articlesGeneralEn": ["conscience philosophy"],
                  "articlesIslamicTr": ["vicdan islam düşüncesi"],
                  "articlesIslamicEn": ["conscience islamic philosophy"],
                  "videosGeneralTr": ["vicdan felsefesi"],
                  "videosGeneralEn": ["psychology of conscience"],
                  "videosIslamicTr": ["islamda vicdan"],
                  "videosIslamicEn": ["conscience in islam"]
                }
                """);

        // 2) Independent Scholarly Scout LLM
        synthesisMock.Setup(s => s.AskStudioQuestionAsync(
                It.Is<string>(p => p.Contains("Kanal 2")),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync("""
                {
                  "summary": "Vicdan hem nöropsikolojide hem İslâm ahlak felsefesinde temel bir kavramdır.",
                  "keyThinkers": ["Gazzâlî (Klasik)", "Said Nursî (Yakın Dönem)", "Immanuel Kant (Klasik)"],
                  "recommendedArticles": [
                    {
                      "title": "Modern Psikolojide Vicdan Gelişimi",
                      "author": "Prof. Dr. Ayşe Kaya",
                      "perspective": "general_scientific",
                      "era": "Guncel",
                      "language": "tr",
                      "searchQuery": "Modern Psikolojide Vicdan Gelişimi",
                      "reason": "Ampirik psikoloji literatürünü özetler."
                    }
                  ],
                  "recommendedVideoTopics": []
                }
                """);

        // 3) Curator AI LLM (parses actual assigned IDs from prompt and includes fabricated A999 which MUST be ignored)
        synthesisMock.Setup(s => s.AskStudioQuestionAsync(
                It.Is<string>(p => p.Contains("Aşama 3")),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync((string prompt, CancellationToken _) =>
            {
                string FindId(string titleFragment, string fallback)
                {
                    foreach (var line in prompt.Split('\n'))
                    {
                        if (!line.Contains(titleFragment, StringComparison.Ordinal))
                            continue;
                        var m = System.Text.RegularExpressions.Regex.Match(line, @"^\-\s*([AV]\d+)\s*\|");
                        if (m.Success)
                            return m.Groups[1].Value;
                    }
                    return fallback;
                }

                var genArticleId = FindId("Modern Psikolojide Vicdan Gelişimi", "A1");
                var islArticleId = FindId("Gazzâlî Düşüncesinde Kalp ve Vicdan", "A2");
                var genVideoId = FindId("Kant ve Vicdan", "V1");
                var islVideoId = FindId("Said Nursî ve İslâm'da Vicdan Mekanizması", "V2");

                return $$"""
                    {
                      "researchSummary": "Küratör sentezi: Vicdan klasik İslâm düşüncesi ve modern bilim perspektiflerinden ele alınmıştır.",
                      "keyThinkers": ["Gazzâlî (Klasik)", "Immanuel Kant (Klasik)"],
                      "selections": [
                        { "id": "{{genArticleId}}", "perspective": "general_scientific", "era": "Guncel", "origin": "both_verified", "reason": "Psikoloji açısından açık PDF kaynak." },
                        { "id": "{{islArticleId}}", "perspective": "islamic_thought", "era": "Klasik", "origin": "tool_search", "reason": "Gazzâlî ekseninde klasik analiz." },
                        { "id": "{{genVideoId}}", "perspective": "general_scientific", "era": "Guncel", "origin": "tool_search", "reason": "Felsefe dersi anlatımı." },
                        { "id": "{{islVideoId}}", "perspective": "islamic_thought", "era": "YakinDonem", "origin": "tool_search", "reason": "Said Nursî ve İslâm düşüncesinde vicdan." },
                        { "id": "A999", "perspective": "general_scientific", "era": "Guncel", "origin": "ai_knowledge", "reason": "Halüsinasyon test ID'si." }
                      ]
                    }
                    """;
            });

        academicMock.Setup(a => a.SearchAsync(
                "vicdan psikoloji", "openalex", "tr",
                It.IsAny<int?>(), It.IsAny<bool>(), It.IsAny<string>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AcademicSearchResponseDto
            {
                Query = "vicdan psikoloji",
                Source = "openalex",
                TotalCount = 1,
                Items = new List<AcademicSearchResultDto>
                {
                    new()
                    {
                        Id = "W1",
                        Source = "openalex",
                        Title = "Modern Psikolojide Vicdan Gelişimi",
                        Authors = new List<string> { "Prof. Dr. Ayşe Kaya" },
                        Year = 2024,
                        Language = "tr",
                        PdfUrl = "https://dergipark.org.tr/vicdan.pdf",
                        HasFullTextPdf = true
                    }
                }
            });

        academicMock.Setup(a => a.SearchAsync(
                "vicdan islam düşüncesi", "openalex", "tr",
                It.IsAny<int?>(), It.IsAny<bool>(), It.IsAny<string>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AcademicSearchResponseDto
            {
                Query = "vicdan islam düşüncesi",
                Source = "openalex",
                TotalCount = 1,
                Items = new List<AcademicSearchResultDto>
                {
                    new()
                    {
                        Id = "W2",
                        Source = "openalex",
                        Title = "Gazzâlî Düşüncesinde Kalp ve Vicdan",
                        Authors = new List<string> { "Doç. Dr. Mehmet Demir" },
                        Year = 2021,
                        Language = "tr",
                        LandingPageUrl = "https://dergipark.org.tr/gazali-vicdan"
                    }
                }
            });

        youtubeMock.Setup(y => y.SearchAsync("vicdan felsefesi", It.IsAny<int>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new YouTubeSearchResponseDto
            {
                Items = new List<YouTubeSearchItemDto>
                {
                    new() { VideoId = "vid_gen_1", Baslik = "Kant ve Vicdan", KanalAdi = "Felsefe Kanalı", SureMetni = "18:20", KaynakUrl = "https://www.youtube.com/watch?v=vid_gen_1" }
                }
            });

        youtubeMock.Setup(y => y.SearchAsync("islamda vicdan", It.IsAny<int>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new YouTubeSearchResponseDto
            {
                Items = new List<YouTubeSearchItemDto>
                {
                    new() { VideoId = "vid_isl_1", Baslik = "Said Nursî ve İslâm'da Vicdan Mekanizması", KanalAdi = "Kelam Akademi", SureMetni = "24:10", KaynakUrl = "https://www.youtube.com/watch?v=vid_isl_1" }
                }
            });

        var res = await svc.ScoutSourcesAsync(new SourceScoutRequestDto { Topic = "Vicdan" });

        res.UsedLlmForPlanning.Should().BeTrue();
        res.UsedLlmForIndependentScout.Should().BeTrue();
        res.UsedLlmForCuration.Should().BeTrue();
        res.ArticlesGeneral.Should().ContainSingle(x => x.Title == "Modern Psikolojide Vicdan Gelişimi" && x.DiscoveryOrigin == "both_verified");
        res.ArticlesIslamic.Should().ContainSingle(x => x.Title == "Gazzâlî Düşüncesinde Kalp ve Vicdan" && x.Era == "Klasik");
        res.VideosGeneral.Should().ContainSingle(x => x.VideoId == "vid_gen_1");
        res.VideosIslamic.Should().ContainSingle(x => x.VideoId == "vid_isl_1");
        res.ArticlesGeneral.Should().NotContain(x => x.Id == "A999");
    }

    [Fact]
    public async Task ScoutSourcesAsync_WhenLlmUnavailable_ShouldGracefullyFallbackToDeterministicToolSearch()
    {
        var (svc, synthesisMock, academicMock, _, _) = CreateSut();

        synthesisMock.Setup(s => s.AskStudioQuestionAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("Connection refused"));

        academicMock.Setup(a => a.SearchAsync(
                It.IsAny<string>(), "openalex", "tr",
                It.IsAny<int?>(), It.IsAny<bool>(), It.IsAny<string>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AcademicSearchResponseDto
            {
                Query = "nedensellik",
                Source = "openalex",
                TotalCount = 1,
                Items = new List<AcademicSearchResultDto>
                {
                    new()
                    {
                        Id = "W_DET",
                        Source = "openalex",
                        Title = "Gazzâlî'de Nedensellik Eleştirisi",
                        Language = "tr",
                        LandingPageUrl = "https://example.org/gazali"
                    }
                }
            });

        var res = await svc.ScoutSourcesAsync(new SourceScoutRequestDto { Topic = "Nedensellik" });

        res.UsedLlmForPlanning.Should().BeFalse();
        res.UsedLlmForCuration.Should().BeFalse();
        res.Warnings.Should().NotBeEmpty();
        res.ArticlesIslamic.Should().ContainSingle(x => x.Title.Contains("Gazzâlî") && x.Era == "Klasik");
    }

    [Fact]
    public async Task ImportSelectedSourcesAsync_ShouldDispatchAcademicWebAndVideosAndAggregateOutcome()
    {
        var egitimId = Guid.NewGuid();
        var (svc, _, academicMock, _, videoMock) = CreateSut();

        academicMock.Setup(a => a.ImportPapersAsync(egitimId, It.IsAny<AcademicImportRequestDto>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AcademicImportOutcomeDto
            {
                ImportedCount = 1,
                Imported = new List<AcademicImportedEntryDto> { new() { Title = "Makale A" } }
            });

        academicMock.Setup(a => a.ImportWebArticlesOrDoisAsync(egitimId, It.IsAny<WebArticleImportRequestDto>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AcademicImportOutcomeDto
            {
                ImportedCount = 1,
                Imported = new List<AcademicImportedEntryDto> { new() { Title = "TDV Vicdan" } }
            });

        videoMock.Setup(v => v.ImportRemoteVideosAsync(egitimId, It.IsAny<ImportRemoteVideosRequestDto>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ImportRemoteVideosResponseDto
            {
                EklenenVideolar = new List<VideoListDto> { new() { Baslik = "Video 1" } },
                AtlananDuplicateIdler = new List<string> { "dup1" }
            });

        var outcome = await svc.ImportSelectedSourcesAsync(egitimId, new ScoutBulkImportRequestDto
        {
            Articles = new List<AcademicImportItemDto> { new() { Title = "Makale A" } },
            WebUrls = new List<string> { "https://islamansiklopedisi.org.tr/vicdan" },
            Videos = new List<RemoteImportItemRequestDto> { new() { KaynakUrl = "https://www.youtube.com/watch?v=abc", DisKaynakId = "abc" } },
            KullanimTuru = KaynakKullanimTuru.SadeceArgumanVeMantik,
            IndekslemeTuru = IndekslemeTuru.HamKaynak
        });

        outcome.ImportedArticlesCount.Should().Be(2);
        outcome.ImportedVideosCount.Should().Be(1);
        outcome.SkippedDuplicateVideosCount.Should().Be(1);
        outcome.FailedCount.Should().Be(0);
        outcome.ImportedTitles.Should().Contain(new[] { "Makale A", "TDV Vicdan", "Video 1" });
    }

    [Fact]
    public async Task ScoutSourcesAsync_WhenBothLanguagesEnabled_ShouldPrioritizeTurkishQuotaAroundTwoThirdsEvenWhenEnglishHasHigherViews()
    {
        var (svc, synthesisMock, _, youtubeMock, _) = CreateSut();

        synthesisMock.Setup(s => s.AskStudioQuestionAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("LLM offline"));

        var trVideos = new List<YouTubeSearchItemDto>();
        for (int i = 1; i <= 10; i++)
        {
            trVideos.Add(new YouTubeSearchItemDto
            {
                VideoId = $"tr_vid_{i}",
                Baslik = $"İslâm Düşüncesinde Vicdan Dersi {i}",
                KanalAdi = "Türkçe İlahiyat Kanalı",
                SureSaniye = 1200,
                GoruntulenmeSayisi = 5000 + i,
                KaynakUrl = $"https://www.youtube.com/watch?v=tr_vid_{i}"
            });
        }

        var enVideos = new List<YouTubeSearchItemDto>();
        for (int i = 1; i <= 10; i++)
        {
            enVideos.Add(new YouTubeSearchItemDto
            {
                VideoId = $"en_vid_{i}",
                Baslik = $"Conscience in Islamic Philosophy Lecture {i}",
                KanalAdi = "English Academic Channel",
                SureSaniye = 1500,
                GoruntulenmeSayisi = 5_000_000 + i,
                KaynakUrl = $"https://www.youtube.com/watch?v=en_vid_{i}"
            });
        }

        youtubeMock.Setup(y => y.SearchAsync(
                It.Is<string>(q => q == "Vicdan İslam"),
                It.IsAny<int>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new YouTubeSearchResponseDto { Items = trVideos });

        youtubeMock.Setup(y => y.SearchAsync(
                It.Is<string>(q => q.Contains("Islamic philosophy lecture", StringComparison.Ordinal)),
                It.IsAny<int>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new YouTubeSearchResponseDto { Items = enVideos });

        var res = await svc.ScoutSourcesAsync(new SourceScoutRequestDto
        {
            Topic = "Vicdan",
            IncludeGeneralScientific = false,
            IncludeIslamicThought = true,
            IncludeArticles = false,
            IncludeVideos = true,
            IncludeTurkish = true,
            IncludeForeign = true,
            MaxItemsPerBucket = 16
        });

        res.VideosIslamic.Should().HaveCount(16);
        res.VideosIslamic.Count(v => v.Language == "tr").Should().Be(9);
        res.VideosIslamic.Count(v => v.Language != "tr").Should().Be(7);
    }
}
