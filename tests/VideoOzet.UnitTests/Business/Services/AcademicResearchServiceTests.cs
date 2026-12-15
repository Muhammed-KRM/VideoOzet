using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using Moq;
using VideoOzet.Business.DTOs.Academic;
using VideoOzet.Business.Exceptions;
using VideoOzet.Business.Interfaces;
using VideoOzet.Business.Services;
using VideoOzet.Data.Enums;
using Xunit;

namespace VideoOzet.UnitTests.Business.Services;

public class AcademicResearchServiceTests
{
    private sealed class MultiRouteHttpHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _responder;

        public MultiRouteHttpHandler(Func<HttpRequestMessage, HttpResponseMessage> responder)
        {
            _responder = responder;
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(_responder(request));
    }

    private static (AcademicResearchService Service, Mock<IDokumanService> DokumanMock) CreateSut(
        Func<HttpRequestMessage, HttpResponseMessage>? responder = null)
    {
        var handler = new MultiRouteHttpHandler(responder ?? (_ => new HttpResponseMessage(HttpStatusCode.NotFound)));
        var httpClientFactory = new Mock<IHttpClientFactory>();
        httpClientFactory.Setup(f => f.CreateClient(It.IsAny<string>()))
            .Returns(() => new HttpClient(handler));

        var dokumanMock = new Mock<IDokumanService>();
        dokumanMock.Setup(d => d.UploadDokumanAsync(
                It.IsAny<Guid>(),
                It.IsAny<string>(),
                It.IsAny<string>(),
                It.IsAny<Stream>(),
                It.IsAny<KaynakKullanimTuru>(),
                It.IsAny<IndekslemeTuru>()))
            .ReturnsAsync(() => Guid.NewGuid());

        var service = new AcademicResearchService(
            httpClientFactory.Object,
            dokumanMock.Object,
            new Mock<ILogger<AcademicResearchService>>().Object);

        return (service, dokumanMock);
    }

    [Fact]
    public void ReconstructOpenAlexAbstract_ShouldRebuildWordOrderCorrectly()
    {
        const string json = """{"Özgür":[0],"irade":[1,4],"ve":[2],"ahlaki":[3],"tartışması":[5]}""";
        using var doc = JsonDocument.Parse(json);

        var abstractText = AcademicResearchService.ReconstructOpenAlexAbstract(doc.RootElement);

        abstractText.Should().Be("Özgür irade ve ahlaki irade tartışması");
    }

    [Fact]
    public void ExtractCitationPdfUrl_ShouldExtractFromDergiParkMetaTag_RegardlessOfAttributeOrder()
    {
        const string html = """
            <html><head>
            <meta content="https://dergipark.org.tr/tr/download/article-file/123456" name="citation_pdf_url" />
            </head><body></body></html>
            """;

        var pdfUrl = AcademicResearchService.ExtractCitationPdfUrl(html, "https://dergipark.org.tr/tr/pub/felsefe/1");

        pdfUrl.Should().Be("https://dergipark.org.tr/tr/download/article-file/123456");
    }

    [Fact]
    public void ExtractReadableTextFromHtml_ShouldStripNavScriptsAndKeepArticleBody()
    {
        const string html = """
            <html>
            <head><title>Özgür İrade Üzerine - Felsefe Dergisi</title></head>
            <body>
              <nav><a href="/">Ana Sayfa</a><a href="/about">Hakkında</a></nav>
              <script>console.log("tracking noise");</script>
              <article>
                <h1>Özgür İrade Üzerine</h1>
                <p>Spinoza belirlenimcilik içinde özgürlüğü zorunluluğun kavranması olarak görür.</p>
                <p>Modern nörobilim ise Libet deneyleriyle bilinçli karar öncesini tartışır.</p>
              </article>
              <footer>Telif hakkı 2026</footer>
            </body>
            </html>
            """;

        var text = AcademicResearchService.ExtractReadableTextFromHtml(html, out var title);

        title.Should().Be("Özgür İrade Üzerine - Felsefe Dergisi");
        text.Should().Contain("Spinoza belirlenimcilik içinde");
        text.Should().Contain("Libet deneyleriyle");
        text.Should().NotContain("tracking noise");
        text.Should().NotContain("Ana Sayfa");
        text.Should().NotContain("Telif hakkı");
    }

    [Theory]
    [InlineData("10.1038/s41586-020-2649-2", "10.1038/s41586-020-2649-2")]
    [InlineData("https://doi.org/10.1007/s11098-021-01655-z", "10.1007/s11098-021-01655-z")]
    [InlineData("doi: 10.1093/mind/fzz001.", "10.1093/mind/fzz001")]
    [InlineData("https://example.com/makale", null)]
    public void TryExtractDoi_ShouldParseVariousFormats(string input, string? expected)
    {
        AcademicResearchService.TryExtractDoi(input).Should().Be(expected);
    }

    [Theory]
    [InlineData("http://localhost:5000/test.pdf")]
    [InlineData("http://127.0.0.1:8080/a")]
    [InlineData("http://192.168.1.1/admin")]
    [InlineData("http://10.0.0.5/internal")]
    [InlineData("file:///c:/windows/win.ini")]
    [InlineData("https://user:pass@example.com/a.pdf")]
    public void ValidatePublicHttpUrl_ShouldBlockLocalPrivateAndUnsafeUrls(string unsafeUrl)
    {
        Action act = () => AcademicResearchService.ValidatePublicHttpUrl(unsafeUrl);
        act.Should().Throw<BusinessException>();
    }

    [Fact]
    public async Task SearchAsync_OpenAlex_ShouldMapAuthorsDoiPdfUrlAndAbstract()
    {
        const string openAlexJson = """
        {
          "meta": { "count": 42 },
          "results": [
            {
              "id": "https://openalex.org/W12345",
              "title": "Determinizm ve Ahlaki Sorumluluk",
              "publication_year": 2023,
              "cited_by_count": 17,
              "language": "tr",
              "doi": "https://doi.org/10.1234/felsefe.2023",
              "open_access": { "is_oa": true, "oa_url": "https://dergipark.org.tr/tr/download/article-file/999" },
              "primary_location": {
                "landing_page_url": "https://dergipark.org.tr/tr/pub/test/1",
                "pdf_url": "https://dergipark.org.tr/tr/download/article-file/999",
                "source": { "display_name": "Türkiye Felsefe Dergisi" }
              },
              "authorships": [
                { "author": { "display_name": "Prof. Dr. Ahmet Yılmaz" } }
              ],
              "abstract_inverted_index": { "Özgür": [0], "irade": [1], "analizi": [2] }
            }
          ]
        }
        """;

        var (svc, _) = CreateSut(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(openAlexJson, Encoding.UTF8, "application/json")
        });

        var result = await svc.SearchAsync("özgür irade", source: "openalex", language: "tr", openAccessOnly: true);

        result.TotalCount.Should().Be(42);
        result.Items.Should().ContainSingle();
        var item = result.Items[0];
        item.Title.Should().Be("Determinizm ve Ahlaki Sorumluluk");
        item.Authors.Should().Contain("Prof. Dr. Ahmet Yılmaz");
        item.Year.Should().Be(2023);
        item.Venue.Should().Be("Türkiye Felsefe Dergisi");
        item.CitationCount.Should().Be(17);
        item.Doi.Should().Be("10.1234/felsefe.2023");
        item.HasFullTextPdf.Should().BeTrue();
        item.Abstract.Should().Be("Özgür irade analizi");
    }

    [Fact]
    public async Task ImportPapersAsync_WhenPdfAvailable_ShouldUploadPdfWithExactModes()
    {
        var egitimId = Guid.NewGuid();
        var pdfBytes = Encoding.ASCII.GetBytes("%PDF-1.4\n%fake-pdf-content-stream");

        var (svc, dokumanMock) = CreateSut(req =>
        {
            if (req.RequestUri!.ToString().Contains("paper.pdf"))
            {
                var resp = new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent(pdfBytes)
                };
                resp.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/pdf");
                return resp;
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        var reqDto = new AcademicImportRequestDto
        {
            KullanimTuru = KaynakKullanimTuru.SadeceArgumanVeMantik,
            IndekslemeTuru = IndekslemeTuru.HamKaynak,
            Items = new List<AcademicImportItemDto>
            {
                new()
                {
                    Title = "Libet Deneyi Analizi",
                    PdfUrl = "https://example.org/paper.pdf",
                    Source = "openalex"
                }
            }
        };

        var outcome = await svc.ImportPapersAsync(egitimId, reqDto);

        outcome.ImportedCount.Should().Be(1);
        outcome.FailedCount.Should().Be(0);
        outcome.Imported[0].Format.Should().Be(".pdf");
        outcome.Imported[0].Method.Should().Be("pdf");

        dokumanMock.Verify(d => d.UploadDokumanAsync(
            egitimId,
            "Libet Deneyi Analizi.pdf",
            "application/pdf",
            It.IsAny<Stream>(),
            KaynakKullanimTuru.SadeceArgumanVeMantik,
            IndekslemeTuru.HamKaynak), Times.Once);
    }

    [Fact]
    public async Task ImportWebArticlesOrDoisAsync_WhenHtmlHasCitationPdfMeta_ShouldDownloadReferencedPdf()
    {
        var egitimId = Guid.NewGuid();
        var pdfBytes = Encoding.ASCII.GetBytes("%PDF-1.7\n%dergipark-article");

        var (svc, _) = CreateSut(req =>
        {
            var url = req.RequestUri!.ToString();
            if (url.Contains("article-file/555"))
            {
                var resp = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(pdfBytes) };
                resp.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/pdf");
                return resp;
            }

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""
                    <html><head>
                    <title>Kelamda İrade</title>
                    <meta name="citation_pdf_url" content="https://dergipark.org.tr/tr/download/article-file/555">
                    </head><body>Makale sayfası</body></html>
                    """, Encoding.UTF8, "text/html")
            };
        });

        var outcome = await svc.ImportWebArticlesOrDoisAsync(egitimId, new WebArticleImportRequestDto
        {
            Urls = new List<string> { "https://dergipark.org.tr/tr/pub/kelam/555" },
            KullanimTuru = KaynakKullanimTuru.DogrudanReferans,
            IndekslemeTuru = IndekslemeTuru.HamKaynak
        });

        outcome.ImportedCount.Should().Be(1);
        outcome.Imported[0].Format.Should().Be(".pdf");
        outcome.Imported[0].Method.Should().Be("pdf");
        outcome.Imported[0].SourceUrl.Should().Be("https://dergipark.org.tr/tr/download/article-file/555");
    }

    [Fact]
    public async Task SearchAsync_OpenAlex_ShouldUseTitleAndAbstractFirstAndFallbackOnlyWhenEmpty()
    {
        var capturedUrls = new List<string>();
        const string emptyJson = """{"meta":{"count":0},"results":[]}""";
        const string fallbackJson = """{"meta":{"count":1},"results":[{"id":"W1","title":"Fallback Çalışması","language":"tr"}]}""";

        var (svc, _) = CreateSut(req =>
        {
            var u = req.RequestUri!.ToString();
            capturedUrls.Add(u);
            var body = u.Contains("title_and_abstract.search") ? emptyJson : fallbackJson;
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json")
            };
        });

        var result = await svc.SearchAsync("özgür irade", source: "openalex", language: "tr");

        capturedUrls.Should().HaveCount(2);
        Uri.UnescapeDataString(capturedUrls[0]).Should().Contain("title_and_abstract.search:özgür irade");
        capturedUrls[1].Should().Contain("search=");
        result.Items.Should().ContainSingle(x => x.Title == "Fallback Çalışması");
    }
}
