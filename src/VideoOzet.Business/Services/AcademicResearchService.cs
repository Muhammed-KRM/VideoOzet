using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;
using Microsoft.Extensions.Logging;
using VideoOzet.Business.DTOs.Academic;
using VideoOzet.Business.Exceptions;
using VideoOzet.Business.Helpers;
using VideoOzet.Business.Interfaces;
using VideoOzet.Data.Enums;

namespace VideoOzet.Business.Services;

public class AcademicResearchService : IAcademicResearchService
{
    private const long MaxPdfBytes = 35L * 1024L * 1024L;
    private const long MaxHtmlOrJsonBytes = 5L * 1024L * 1024L;
    private const string UserAgentHeader = "VideoOzetAI/1.0 (mailto:research@videoozet.local)";

    private static readonly Regex CitationMetaTagRegex = new(
        @"<meta\b[^>]*>",
        RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.Compiled);

    private static readonly Regex MetaNameCitationPdfRegex = new(
        @"\bname\s*=\s*[""']citation_pdf_url[""']",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex MetaContentAttrRegex = new(
        @"\bcontent\s*=\s*[""']([^""']+)[""']",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex DoiRegex = new(
        @"\b(10\.\d{4,9}/[-._;()/:a-zA-Z0-9]+)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private static readonly Regex TitleTagRegex = new(
        @"<title\b[^>]*>(.*?)</title>",
        RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.Compiled);

    private static readonly Regex H1TagRegex = new(
        @"<h1\b[^>]*>(.*?)</h1>",
        RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.Compiled);

    private static readonly Regex ArticleOrMainRegex = new(
        @"<(article|main)\b[^>]*>(.*?)</\1>",
        RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.Compiled);

    private static readonly Regex BodyRegex = new(
        @"<body\b[^>]*>(.*?)</body>",
        RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.Compiled);

    private static readonly Regex NoiseBlockRegex = new(
        @"<(script|style|noscript|svg|nav|header|footer|aside|form|iframe)\b[^>]*>.*?</\1>",
        RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.Compiled);

    private static readonly Regex HtmlCommentRegex = new(
        @"<!--.*?-->",
        RegexOptions.Singleline | RegexOptions.Compiled);

    private static readonly Regex BlockBreakTagRegex = new(
        @"</?(?:p|div|br|li|ul|ol|h[1-6]|section|blockquote|tr|td|th|pre|hr)\b[^>]*>",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex AnyHtmlTagRegex = new(
        @"<[^>]+>",
        RegexOptions.Singleline | RegexOptions.Compiled);

    private readonly IHttpClientFactory _httpClientFactory;
    private readonly IDokumanService _dokumanService;
    private readonly ILogger<AcademicResearchService> _logger;

    public AcademicResearchService(
        IHttpClientFactory httpClientFactory,
        IDokumanService dokumanService,
        ILogger<AcademicResearchService> logger)
    {
        _httpClientFactory = httpClientFactory;
        _dokumanService = dokumanService;
        _logger = logger;
    }

    public async Task<AcademicSearchResponseDto> SearchAsync(
        string query,
        string source = "all",
        string language = "all",
        int? yearFrom = null,
        bool openAccessOnly = false,
        string sort = "relevance",
        int maxResults = 15,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(query))
            throw new BusinessException("Arama terimi boş olamaz.");

        var normalizedSource = string.IsNullOrWhiteSpace(source) ? "all" : source.Trim().ToLowerInvariant();
        var normalizedLang = string.IsNullOrWhiteSpace(language) ? "all" : language.Trim().ToLowerInvariant();
        var normalizedSort = string.IsNullOrWhiteSpace(sort) ? "relevance" : sort.Trim().ToLowerInvariant();
        int clampedMax = Math.Clamp(maxResults, 1, 30);

        if (normalizedSource == "arxiv")
        {
            return await SearchArxivAsync(query.Trim(), clampedMax, normalizedSort, ct);
        }

        if (normalizedSource == "wikipedia")
        {
            return await SearchWikipediaAsync(query.Trim(), normalizedLang, clampedMax, ct);
        }

        return await SearchOpenAlexAsync(
            query.Trim(),
            normalizedLang,
            yearFrom,
            openAccessOnly,
            normalizedSort,
            clampedMax,
            ct);
    }

    public async Task<AcademicImportOutcomeDto> ImportPapersAsync(
        Guid egitimId,
        AcademicImportRequestDto request,
        CancellationToken ct = default)
    {
        if (request == null || request.Items == null || request.Items.Count == 0)
            throw new BusinessException("İçe aktarılacak en az bir akademik makale seçilmelidir.");

        var outcome = new AcademicImportOutcomeDto();

        foreach (var item in request.Items)
        {
            ct.ThrowIfCancellationRequested();
            var displayTitle = string.IsNullOrWhiteSpace(item.Title) ? "Akademik Makale" : item.Title.Trim();

            try
            {
                var imported = await ImportSinglePaperAsync(egitimId, item, request.KullanimTuru, request.IndekslemeTuru, ct);
                outcome.Imported.Add(imported);
                outcome.ImportedCount++;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex, "Akademik makale içe aktarılamadı: {Title}", displayTitle);
                outcome.FailedCount++;
                outcome.Errors.Add($"{displayTitle}: {ex.Message}");
            }
        }

        return outcome;
    }

    public async Task<AcademicImportOutcomeDto> ImportWebArticlesOrDoisAsync(
        Guid egitimId,
        WebArticleImportRequestDto request,
        CancellationToken ct = default)
    {
        if (request == null || request.Urls == null || request.Urls.Count == 0)
            throw new BusinessException("En az bir makale bağlantısı (URL) veya DOI girmelisiniz.");

        var outcome = new AcademicImportOutcomeDto();
        var cleanEntries = request.Urls
            .Where(u => !string.IsNullOrWhiteSpace(u))
            .Select(u => u.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (cleanEntries.Count == 0)
            throw new BusinessException("Geçerli bir URL veya DOI bulunamadı.");

        foreach (var entry in cleanEntries)
        {
            ct.ThrowIfCancellationRequested();

            try
            {
                var doi = TryExtractDoi(entry);
                AcademicImportItemDto paperItem;

                if (!string.IsNullOrWhiteSpace(doi) && (!Uri.TryCreate(entry, UriKind.Absolute, out var parsedUri) ||
                    parsedUri.Host.Contains("doi.org", StringComparison.OrdinalIgnoreCase)))
                {
                    var resolved = await ResolveOpenAlexByDoiAsync(doi, ct);
                    paperItem = resolved ?? new AcademicImportItemDto
                    {
                        Title = $"DOI {doi}",
                        Doi = doi,
                        LandingPageUrl = $"https://doi.org/{doi}",
                        Source = "openalex"
                    };
                }
                else
                {
                    var validUrl = ValidatePublicHttpUrl(entry);
                    bool looksLikePdf = validUrl.Contains(".pdf", StringComparison.OrdinalIgnoreCase);

                    paperItem = new AcademicImportItemDto
                    {
                        Title = DeriveTitleFromUrl(validUrl),
                        PdfUrl = looksLikePdf ? validUrl : null,
                        LandingPageUrl = validUrl,
                        Doi = doi,
                        Source = validUrl.Contains("wikipedia.org", StringComparison.OrdinalIgnoreCase) ? "wikipedia" : "web"
                    };
                }

                var imported = await ImportSinglePaperAsync(egitimId, paperItem, request.KullanimTuru, request.IndekslemeTuru, ct);
                outcome.Imported.Add(imported);
                outcome.ImportedCount++;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex, "Web makalesi/DOI aktarılamadı: {Entry}", entry);
                outcome.FailedCount++;
                outcome.Errors.Add($"{entry}: {ex.Message}");
            }
        }

        return outcome;
    }

    private async Task<AcademicImportedEntryDto> ImportSinglePaperAsync(
        Guid egitimId,
        AcademicImportItemDto item,
        KaynakKullanimTuru kullanimTuru,
        IndekslemeTuru indekslemeTuru,
        CancellationToken ct)
    {
        var baseTitle = string.IsNullOrWhiteSpace(item.Title) ? "Akademik Kaynak" : item.Title.Trim();

        // 1. Wikipedia tam ansiklopedi metni
        if (string.Equals(item.Source, "wikipedia", StringComparison.OrdinalIgnoreCase) &&
            !string.IsNullOrWhiteSpace(item.LandingPageUrl))
        {
            var wikiText = await TryFetchWikipediaFullExtractAsync(item.LandingPageUrl, ct);
            if (!string.IsNullOrWhiteSpace(wikiText) && wikiText.Length >= 150)
            {
                var docText = FormatStructuredTextDocument(baseTitle, item.Authors, item.Year, item.Venue ?? "Wikipedia", item.Doi, item.LandingPageUrl, wikiText);
                var docId = await UploadTextDocumentAsync(egitimId, baseTitle, docText, kullanimTuru, indekslemeTuru);
                return new AcademicImportedEntryDto
                {
                    DokumanId = docId,
                    Title = baseTitle,
                    Format = ".txt",
                    Method = "wikipedia",
                    SourceUrl = item.LandingPageUrl
                };
            }
        }

        // 2. Doğrudan PDF bağlantısı varsa indir
        if (!string.IsNullOrWhiteSpace(item.PdfUrl))
        {
            var pdfBytes = await TryDownloadPdfBytesAsync(item.PdfUrl, ct);
            if (pdfBytes != null && pdfBytes.Length > 0)
            {
                var docId = await UploadPdfDocumentAsync(egitimId, baseTitle, pdfBytes, kullanimTuru, indekslemeTuru);
                return new AcademicImportedEntryDto
                {
                    DokumanId = docId,
                    Title = baseTitle,
                    Format = ".pdf",
                    Method = "pdf",
                    SourceUrl = item.PdfUrl
                };
            }
        }

        // 3. Landing page üzerinden DergiPark/OJS citation_pdf_url veya temiz makale metni
        if (!string.IsNullOrWhiteSpace(item.LandingPageUrl))
        {
            var htmlFetch = await TryFetchHtmlPageAsync(item.LandingPageUrl, ct);
            if (htmlFetch.HasValue)
            {
                var (finalUrl, htmlContent) = htmlFetch.Value;

                var discoveredPdfUrl = ExtractCitationPdfUrl(htmlContent, finalUrl);
                if (!string.IsNullOrWhiteSpace(discoveredPdfUrl) &&
                    !string.Equals(discoveredPdfUrl, item.PdfUrl, StringComparison.OrdinalIgnoreCase))
                {
                    var pdfBytes = await TryDownloadPdfBytesAsync(discoveredPdfUrl, ct);
                    if (pdfBytes != null && pdfBytes.Length > 0)
                    {
                        var docId = await UploadPdfDocumentAsync(egitimId, baseTitle, pdfBytes, kullanimTuru, indekslemeTuru);
                        return new AcademicImportedEntryDto
                        {
                            DokumanId = docId,
                            Title = baseTitle,
                            Format = ".pdf",
                            Method = "pdf",
                            SourceUrl = discoveredPdfUrl
                        };
                    }
                }

                var extractedText = ExtractReadableTextFromHtml(htmlContent, out var htmlTitle);
                if (!string.IsNullOrWhiteSpace(extractedText) &&
                    extractedText.Length >= 350 &&
                    !DocumentContentValidator.IsBlockedOrInvalidContent(extractedText, out _))
                {
                    var effectiveTitle = IsGenericDerivedTitle(baseTitle) && !string.IsNullOrWhiteSpace(htmlTitle)
                        ? htmlTitle!
                        : baseTitle;
                    var docText = FormatStructuredTextDocument(effectiveTitle, item.Authors, item.Year, item.Venue, item.Doi, finalUrl, extractedText);
                    var docId = await UploadTextDocumentAsync(egitimId, effectiveTitle, docText, kullanimTuru, indekslemeTuru);
                    return new AcademicImportedEntryDto
                    {
                        DokumanId = docId,
                        Title = effectiveTitle,
                        Format = ".txt",
                        Method = "web-article",
                        SourceUrl = finalUrl
                    };
                }
            }
        }

        // 4. Fallback: En az 120 karakter akademik özet (Abstract) mevcutsa kaydet
        if (!string.IsNullOrWhiteSpace(item.Abstract) && item.Abstract.Trim().Length >= 120)
        {
            var docText = FormatStructuredTextDocument(baseTitle, item.Authors, item.Year, item.Venue, item.Doi, item.LandingPageUrl, item.Abstract.Trim());
            var docId = await UploadTextDocumentAsync(egitimId, baseTitle, docText, kullanimTuru, indekslemeTuru);
            return new AcademicImportedEntryDto
            {
                DokumanId = docId,
                Title = baseTitle,
                Format = ".txt",
                Method = "abstract",
                SourceUrl = item.LandingPageUrl ?? item.PdfUrl
            };
        }

        throw new BusinessException("Bu kaynak için açık erişimli tam metin PDF, temiz web makalesi veya yeterli özet bulunamadı.");
    }

    private async Task<AcademicSearchResponseDto> SearchOpenAlexAsync(
        string query,
        string language,
        int? yearFrom,
        bool openAccessOnly,
        string sort,
        int maxResults,
        CancellationToken ct)
    {
        // Birincil sorguda başlık ve özet odaklı (title_and_abstract.search) arama yaparak tam-metin gürültüsünü önle.
        var focusedResult = await ExecuteOpenAlexQueryAsync(
            query,
            titleAndAbstractOnly: true,
            language,
            yearFrom,
            openAccessOnly,
            sort,
            maxResults,
            ct);

        if (focusedResult.Items.Count > 0)
            return focusedResult;

        // Odaklı aramada hiç sonuç çıkmazsa geniş ?search= moduna düş.
        return await ExecuteOpenAlexQueryAsync(
            query,
            titleAndAbstractOnly: false,
            language,
            yearFrom,
            openAccessOnly,
            sort,
            maxResults,
            ct);
    }

    private async Task<AcademicSearchResponseDto> ExecuteOpenAlexQueryAsync(
        string query,
        bool titleAndAbstractOnly,
        string language,
        int? yearFrom,
        bool openAccessOnly,
        string sort,
        int maxResults,
        CancellationToken ct)
    {
        var filters = new List<string>();
        if (titleAndAbstractOnly)
        {
            var sanitizedFilterQuery = Regex.Replace(query, @"[,:]+", " ", RegexOptions.CultureInvariant).Trim();
            if (!string.IsNullOrWhiteSpace(sanitizedFilterQuery))
                filters.Add($"title_and_abstract.search:{sanitizedFilterQuery}");
            else
                titleAndAbstractOnly = false;
        }

        if (language == "tr" || language == "en")
            filters.Add($"language:{language}");
        if (yearFrom.HasValue && yearFrom.Value >= 1900 && yearFrom.Value <= DateTime.UtcNow.Year + 1)
            filters.Add($"from_publication_date:{yearFrom.Value}-01-01");
        if (openAccessOnly)
            filters.Add("is_oa:true");

        var sb = new StringBuilder("https://api.openalex.org/works?");
        if (!titleAndAbstractOnly)
        {
            sb.Append("search=").Append(Uri.EscapeDataString(query)).Append('&');
        }
        sb.Append("per-page=").Append(maxResults.ToString(CultureInfo.InvariantCulture));
        if (filters.Count > 0)
            sb.Append("&filter=").Append(Uri.EscapeDataString(string.Join(",", filters)));

        if (sort == "citations")
            sb.Append("&sort=cited_by_count:desc");
        else if (sort == "newest")
            sb.Append("&sort=publication_date:desc");

        var client = CreateHttpClient(TimeSpan.FromSeconds(25));
        using var req = new HttpRequestMessage(HttpMethod.Get, sb.ToString());
        using var resp = await client.SendAsync(req, ct);

        if (!resp.IsSuccessStatusCode)
        {
            throw new BusinessException($"OpenAlex arama API hatası ({(int)resp.StatusCode}).");
        }

        var json = await ReadLimitedStringAsync(resp, MaxHtmlOrJsonBytes, ct);
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        int totalCount = 0;
        if (root.TryGetProperty("meta", out var metaEl) &&
            metaEl.ValueKind == JsonValueKind.Object &&
            metaEl.TryGetProperty("count", out var cntEl) &&
            cntEl.TryGetInt32(out var parsedCnt))
        {
            totalCount = parsedCnt;
        }

        var items = new List<AcademicSearchResultDto>();
        if (root.TryGetProperty("results", out var resultsEl) && resultsEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var work in resultsEl.EnumerateArray())
            {
                var mapped = MapOpenAlexWork(work);
                if (mapped != null)
                {
                    items.Add(mapped);
                }
            }
        }

        return new AcademicSearchResponseDto
        {
            Query = query,
            Source = "openalex",
            TotalCount = totalCount > 0 ? totalCount : items.Count,
            Items = items
        };
    }

    private async Task<AcademicImportItemDto?> ResolveOpenAlexByDoiAsync(string doi, CancellationToken ct)
    {
        var url = $"https://api.openalex.org/works/https://doi.org/{Uri.EscapeDataString(doi)}";
        var client = CreateHttpClient(TimeSpan.FromSeconds(20));
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        using var resp = await client.SendAsync(req, ct);
        if (!resp.IsSuccessStatusCode)
            return null;

        var json = await ReadLimitedStringAsync(resp, MaxHtmlOrJsonBytes, ct);
        using var doc = JsonDocument.Parse(json);
        var mapped = MapOpenAlexWork(doc.RootElement);
        if (mapped == null)
            return null;

        return new AcademicImportItemDto
        {
            Title = mapped.Title,
            Authors = mapped.Authors,
            Year = mapped.Year,
            Venue = mapped.Venue,
            Doi = mapped.Doi ?? doi,
            PdfUrl = mapped.PdfUrl,
            LandingPageUrl = mapped.LandingPageUrl ?? $"https://doi.org/{doi}",
            Abstract = mapped.Abstract,
            Source = "openalex",
            Language = mapped.Language
        };
    }

    private static AcademicSearchResultDto? MapOpenAlexWork(JsonElement work)
    {
        if (work.ValueKind != JsonValueKind.Object)
            return null;

        var title = GetJsonString(work, "title") ?? GetJsonString(work, "display_name");
        if (string.IsNullOrWhiteSpace(title))
            return null;

        var authors = new List<string>();
        if (work.TryGetProperty("authorships", out var authorsEl) && authorsEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var authorship in authorsEl.EnumerateArray().Take(5))
            {
                if (authorship.ValueKind == JsonValueKind.Object &&
                    authorship.TryGetProperty("author", out var authorObj) &&
                    authorObj.ValueKind == JsonValueKind.Object)
                {
                    var name = GetJsonString(authorObj, "display_name");
                    if (!string.IsNullOrWhiteSpace(name))
                        authors.Add(name.Trim());
                }
            }
        }

        int? year = null;
        if (work.TryGetProperty("publication_year", out var yearEl) && yearEl.TryGetInt32(out var y))
            year = y;

        int? citedBy = null;
        if (work.TryGetProperty("cited_by_count", out var citeEl) && citeEl.TryGetInt32(out var c))
            citedBy = c;

        string lang = GetJsonString(work, "language")?.ToLowerInvariant() ?? "tr";

        string? venue = null;
        string? landingPageUrl = null;
        string? pdfUrl = null;
        bool isOa = false;

        if (work.TryGetProperty("open_access", out var oaEl) && oaEl.ValueKind == JsonValueKind.Object)
        {
            if (oaEl.TryGetProperty("is_oa", out var isOaEl) && isOaEl.ValueKind == JsonValueKind.True)
                isOa = true;
            var oaUrl = GetJsonString(oaEl, "oa_url");
            if (!string.IsNullOrWhiteSpace(oaUrl) && oaUrl.Contains(".pdf", StringComparison.OrdinalIgnoreCase))
                pdfUrl = oaUrl;
            if (!string.IsNullOrWhiteSpace(oaUrl))
                landingPageUrl ??= oaUrl;
        }

        if (work.TryGetProperty("best_oa_location", out var bestOaEl) && bestOaEl.ValueKind == JsonValueKind.Object)
        {
            pdfUrl ??= GetJsonString(bestOaEl, "pdf_url");
            landingPageUrl ??= GetJsonString(bestOaEl, "landing_page_url");
            if (bestOaEl.TryGetProperty("source", out var srcEl) && srcEl.ValueKind == JsonValueKind.Object)
                venue ??= GetJsonString(srcEl, "display_name");
        }

        if (work.TryGetProperty("primary_location", out var primEl) && primEl.ValueKind == JsonValueKind.Object)
        {
            pdfUrl ??= GetJsonString(primEl, "pdf_url");
            landingPageUrl ??= GetJsonString(primEl, "landing_page_url");
            if (primEl.TryGetProperty("source", out var srcEl) && srcEl.ValueKind == JsonValueKind.Object)
                venue ??= GetJsonString(srcEl, "display_name");
        }

        var rawDoi = GetJsonString(work, "doi");
        var doi = TryExtractDoi(rawDoi);
        if (string.IsNullOrWhiteSpace(landingPageUrl) && !string.IsNullOrWhiteSpace(doi))
            landingPageUrl = $"https://doi.org/{doi}";

        string abstractText = string.Empty;
        if (work.TryGetProperty("abstract_inverted_index", out var invEl) && invEl.ValueKind == JsonValueKind.Object)
        {
            abstractText = ReconstructOpenAlexAbstract(invEl);
        }

        var id = GetJsonString(work, "id") ?? doi ?? Guid.NewGuid().ToString("N");

        return new AcademicSearchResultDto
        {
            Id = id,
            Source = "openalex",
            Title = title.Trim(),
            Authors = authors,
            Year = year,
            Venue = venue,
            CitationCount = citedBy,
            Language = string.IsNullOrWhiteSpace(lang) ? "tr" : lang,
            Abstract = abstractText,
            Doi = doi,
            LandingPageUrl = landingPageUrl,
            PdfUrl = pdfUrl,
            IsOpenAccess = isOa || !string.IsNullOrWhiteSpace(pdfUrl),
            HasFullTextPdf = !string.IsNullOrWhiteSpace(pdfUrl)
        };
    }

    private async Task<AcademicSearchResponseDto> SearchArxivAsync(string query, int maxResults, string sort, CancellationToken ct)
    {
        var sortBy = sort == "newest" ? "submittedDate" : "relevance";
        var url = $"https://export.arxiv.org/api/query?search_query=all:{Uri.EscapeDataString(query)}&start=0&max_results={maxResults}&sortBy={sortBy}&sortOrder=descending";

        var client = CreateHttpClient(TimeSpan.FromSeconds(25));
        using var resp = await client.GetAsync(url, ct);
        if (!resp.IsSuccessStatusCode)
            throw new BusinessException($"arXiv arama hatası ({(int)resp.StatusCode}).");

        var xmlText = await ReadLimitedStringAsync(resp, MaxHtmlOrJsonBytes, ct);
        XNamespace atom = "http://www.w3.org/2005/Atom";
        var doc = XDocument.Parse(xmlText);

        var items = new List<AcademicSearchResultDto>();
        foreach (var entry in doc.Descendants(atom + "entry"))
        {
            var id = entry.Element(atom + "id")?.Value?.Trim() ?? string.Empty;
            var title = NormalizeWhitespace(entry.Element(atom + "title")?.Value ?? string.Empty);
            if (string.IsNullOrWhiteSpace(title))
                continue;

            var summary = NormalizeWhitespace(entry.Element(atom + "summary")?.Value ?? string.Empty);
            var published = entry.Element(atom + "published")?.Value;
            int? year = (!string.IsNullOrWhiteSpace(published) && published.Length >= 4 && int.TryParse(published[..4], out var y)) ? y : null;

            var authors = entry.Elements(atom + "author")
                .Select(a => a.Element(atom + "name")?.Value?.Trim())
                .Where(n => !string.IsNullOrWhiteSpace(n))
                .Cast<string>()
                .Take(5)
                .ToList();

            string? pdfUrl = entry.Elements(atom + "link")
                .FirstOrDefault(l => string.Equals(l.Attribute("title")?.Value, "pdf", StringComparison.OrdinalIgnoreCase) ||
                                     string.Equals(l.Attribute("type")?.Value, "application/pdf", StringComparison.OrdinalIgnoreCase))
                ?.Attribute("href")?.Value;

            if (string.IsNullOrWhiteSpace(pdfUrl) && !string.IsNullOrWhiteSpace(id))
            {
                pdfUrl = id.Replace("/abs/", "/pdf/", StringComparison.OrdinalIgnoreCase);
                if (!pdfUrl.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase))
                    pdfUrl += ".pdf";
            }

            items.Add(new AcademicSearchResultDto
            {
                Id = id,
                Source = "arxiv",
                Title = title,
                Authors = authors,
                Year = year,
                Venue = "arXiv",
                Language = "en",
                Abstract = summary,
                LandingPageUrl = id,
                PdfUrl = pdfUrl,
                IsOpenAccess = true,
                HasFullTextPdf = !string.IsNullOrWhiteSpace(pdfUrl)
            });
        }

        return new AcademicSearchResponseDto
        {
            Query = query,
            Source = "arxiv",
            TotalCount = items.Count,
            Items = items
        };
    }

    private async Task<AcademicSearchResponseDto> SearchWikipediaAsync(string query, string language, int maxResults, CancellationToken ct)
    {
        var wikiLang = language == "en" ? "en" : "tr";
        var url = $"https://{wikiLang}.wikipedia.org/w/api.php?action=query&list=search&srsearch={Uri.EscapeDataString(query)}&srlimit={maxResults}&format=json&utf8=1";

        var client = CreateHttpClient(TimeSpan.FromSeconds(20));
        using var resp = await client.GetAsync(url, ct);
        if (!resp.IsSuccessStatusCode)
            throw new BusinessException($"Wikipedia arama hatası ({(int)resp.StatusCode}).");

        var json = await ReadLimitedStringAsync(resp, MaxHtmlOrJsonBytes, ct);
        using var doc = JsonDocument.Parse(json);

        var items = new List<AcademicSearchResultDto>();
        if (doc.RootElement.TryGetProperty("query", out var queryEl) &&
            queryEl.ValueKind == JsonValueKind.Object &&
            queryEl.TryGetProperty("search", out var searchArr) &&
            searchArr.ValueKind == JsonValueKind.Array)
        {
            foreach (var el in searchArr.EnumerateArray())
            {
                var title = GetJsonString(el, "title");
                if (string.IsNullOrWhiteSpace(title))
                    continue;

                var rawSnippet = GetJsonString(el, "snippet") ?? string.Empty;
                var cleanSnippet = NormalizeWhitespace(WebUtility.HtmlDecode(AnyHtmlTagRegex.Replace(rawSnippet, " ")));
                var pageUrl = $"https://{wikiLang}.wikipedia.org/wiki/{Uri.EscapeDataString(title.Replace(' ', '_'))}";

                items.Add(new AcademicSearchResultDto
                {
                    Id = pageUrl,
                    Source = "wikipedia",
                    Title = title,
                    Venue = $"{wikiLang.ToUpperInvariant()} Wikipedia",
                    Language = wikiLang,
                    Abstract = cleanSnippet,
                    LandingPageUrl = pageUrl,
                    IsOpenAccess = true,
                    HasFullTextPdf = false
                });
            }
        }

        return new AcademicSearchResponseDto
        {
            Query = query,
            Source = "wikipedia",
            TotalCount = items.Count,
            Items = items
        };
    }

    private async Task<string?> TryFetchWikipediaFullExtractAsync(string pageUrl, CancellationToken ct)
    {
        if (!Uri.TryCreate(pageUrl, UriKind.Absolute, out var uri))
            return null;

        var hostParts = uri.Host.Split('.');
        var wikiLang = hostParts.Length >= 3 ? hostParts[0] : "tr";
        if (!Regex.IsMatch(wikiLang, "^[a-z]{2,8}$", RegexOptions.IgnoreCase))
            wikiLang = "tr";

        var rawSlug = uri.AbsolutePath.StartsWith("/wiki/", StringComparison.OrdinalIgnoreCase)
            ? Uri.UnescapeDataString(uri.AbsolutePath[6..])
            : uri.AbsolutePath.Trim('/');

        if (string.IsNullOrWhiteSpace(rawSlug))
            return null;

        var apiUrl = $"https://{wikiLang}.wikipedia.org/w/api.php?action=query&prop=extracts&explaintext=1&redirects=1&titles={Uri.EscapeDataString(rawSlug)}&format=json&utf8=1";
        var client = CreateHttpClient(TimeSpan.FromSeconds(25));
        using var resp = await client.GetAsync(apiUrl, ct);
        if (!resp.IsSuccessStatusCode)
            return null;

        var json = await ReadLimitedStringAsync(resp, MaxHtmlOrJsonBytes, ct);
        using var doc = JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty("query", out var qEl) ||
            !qEl.TryGetProperty("pages", out var pagesEl) ||
            pagesEl.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        foreach (var prop in pagesEl.EnumerateObject())
        {
            var extract = GetJsonString(prop.Value, "extract");
            if (!string.IsNullOrWhiteSpace(extract))
                return extract.Trim();
        }

        return null;
    }

    private async Task<byte[]?> TryDownloadPdfBytesAsync(string pdfUrl, CancellationToken ct)
    {
        try
        {
            var safeUrl = ValidatePublicHttpUrl(pdfUrl);
            var client = CreateHttpClient(TimeSpan.FromSeconds(45));
            using var req = new HttpRequestMessage(HttpMethod.Get, safeUrl);
            req.Headers.TryAddWithoutValidation("Accept", "application/pdf,*/*;q=0.8");

            using var resp = await client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
            if (!resp.IsSuccessStatusCode)
                return null;

            var finalUri = resp.RequestMessage?.RequestUri;
            if (finalUri != null)
                ValidatePublicHttpUrl(finalUri.ToString());

            if (resp.Content.Headers.ContentLength.HasValue && resp.Content.Headers.ContentLength.Value > MaxPdfBytes)
                throw new BusinessException("PDF dosyası 35 MB sınırını aşıyor.");

            await using var netStream = await resp.Content.ReadAsStreamAsync(ct);
            using var ms = new MemoryStream();
            var buffer = new byte[81920];
            int read;
            long total = 0;

            while ((read = await netStream.ReadAsync(buffer, ct)) > 0)
            {
                total += read;
                if (total > MaxPdfBytes)
                    throw new BusinessException("PDF dosyası 35 MB sınırını aşıyor.");
                ms.Write(buffer, 0, read);
            }

            var bytes = ms.ToArray();
            if (bytes.Length < 5)
                return null;

            bool hasPdfMagic = bytes[0] == '%' && bytes[1] == 'P' && bytes[2] == 'D' && bytes[3] == 'F' && bytes[4] == '-';
            return hasPdfMagic ? bytes : null;
        }
        catch (BusinessException)
        {
            throw;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogDebug(ex, "PDF indirilemedi: {PdfUrl}", pdfUrl);
            return null;
        }
    }

    private async Task<(string FinalUrl, string Html)?> TryFetchHtmlPageAsync(string url, CancellationToken ct)
    {
        try
        {
            var safeUrl = ValidatePublicHttpUrl(url);
            var client = CreateHttpClient(TimeSpan.FromSeconds(25));
            using var req = new HttpRequestMessage(HttpMethod.Get, safeUrl);
            req.Headers.TryAddWithoutValidation("Accept", "text/html,application/xhtml+xml,*/*;q=0.8");

            using var resp = await client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
            if (!resp.IsSuccessStatusCode)
                return null;

            var finalUrl = resp.RequestMessage?.RequestUri?.ToString() ?? safeUrl;
            ValidatePublicHttpUrl(finalUrl);

            var mediaType = resp.Content.Headers.ContentType?.MediaType ?? string.Empty;
            if (!string.IsNullOrWhiteSpace(mediaType) &&
                !mediaType.Contains("html", StringComparison.OrdinalIgnoreCase) &&
                !mediaType.Contains("text", StringComparison.OrdinalIgnoreCase) &&
                !mediaType.Contains("xml", StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }

            var html = await ReadLimitedStringAsync(resp, MaxHtmlOrJsonBytes, ct);
            return (finalUrl, html);
        }
        catch (BusinessException)
        {
            throw;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogDebug(ex, "HTML sayfası alınamadı: {Url}", url);
            return null;
        }
    }

    private async Task<Guid> UploadPdfDocumentAsync(
        Guid egitimId,
        string title,
        byte[] pdfBytes,
        KaynakKullanimTuru kullanimTuru,
        IndekslemeTuru indekslemeTuru)
    {
        var fileName = SanitizeFileName(title) + ".pdf";
        using var ms = new MemoryStream(pdfBytes, writable: false);
        ms.Position = 0;
        return await _dokumanService.UploadDokumanAsync(
            egitimId,
            fileName,
            "application/pdf",
            ms,
            kullanimTuru,
            indekslemeTuru);
    }

    private async Task<Guid> UploadTextDocumentAsync(
        Guid egitimId,
        string title,
        string content,
        KaynakKullanimTuru kullanimTuru,
        IndekslemeTuru indekslemeTuru)
    {
        var fileName = SanitizeFileName(title) + ".txt";
        var bytes = Encoding.UTF8.GetBytes(content);
        using var ms = new MemoryStream(bytes, writable: false);
        ms.Position = 0;
        return await _dokumanService.UploadDokumanAsync(
            egitimId,
            fileName,
            "text/plain",
            ms,
            kullanimTuru,
            indekslemeTuru);
    }

    private HttpClient CreateHttpClient(TimeSpan timeout)
    {
        var client = _httpClientFactory.CreateClient();
        client.Timeout = timeout;
        client.DefaultRequestHeaders.UserAgent.Clear();
        client.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", UserAgentHeader);
        return client;
    }

    private static async Task<string> ReadLimitedStringAsync(HttpResponseMessage resp, long maxBytes, CancellationToken ct)
    {
        await using var stream = await resp.Content.ReadAsStreamAsync(ct);
        using var ms = new MemoryStream();
        var buffer = new byte[16384];
        int read;
        long total = 0;
        while ((read = await stream.ReadAsync(buffer, ct)) > 0)
        {
            total += read;
            if (total > maxBytes)
                throw new BusinessException("Yanıt boyutu izin verilen sınırı aşıyor.");
            ms.Write(buffer, 0, read);
        }

        return Encoding.UTF8.GetString(ms.ToArray());
    }

    public static string ValidatePublicHttpUrl(string url)
    {
        if (string.IsNullOrWhiteSpace(url))
            throw new BusinessException("URL boş olamaz.");

        var trimmed = url.Trim();
        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri))
            throw new BusinessException("Geçersiz URL formatı.");

        if (!string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            throw new BusinessException("Yalnızca HTTP ve HTTPS bağlantıları desteklenir.");
        }

        if (!string.IsNullOrEmpty(uri.UserInfo))
            throw new BusinessException("URL içinde kullanıcı adı/şifre barındırılamaz.");

        var host = uri.Host.Trim().Trim('[', ']');
        if (string.IsNullOrWhiteSpace(host) ||
            host.Equals("localhost", StringComparison.OrdinalIgnoreCase) ||
            host.EndsWith(".local", StringComparison.OrdinalIgnoreCase) ||
            host.EndsWith(".internal", StringComparison.OrdinalIgnoreCase))
        {
            throw new BusinessException("Yerel ağ veya localhost adreslerine erişim güvenlik nedeniyle engellendi.");
        }

        if (IPAddress.TryParse(host, out var ip))
        {
            if (IsPrivateOrLoopbackIp(ip))
                throw new BusinessException("Özel veya yerel IP adreslerine erişim güvenlik nedeniyle engellendi.");
        }

        return uri.ToString();
    }

    private static bool IsPrivateOrLoopbackIp(IPAddress ip)
    {
        if (IPAddress.IsLoopback(ip))
            return true;

        var bytes = ip.GetAddressBytes();
        if (ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork)
        {
            if (bytes[0] == 10 || bytes[0] == 127 || bytes[0] == 0)
                return true;
            if (bytes[0] == 172 && bytes[1] >= 16 && bytes[1] <= 31)
                return true;
            if (bytes[0] == 192 && bytes[1] == 168)
                return true;
            if (bytes[0] == 169 && bytes[1] == 254)
                return true;
        }
        else if (ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6)
        {
            if (ip.IsIPv6LinkLocal || ip.IsIPv6SiteLocal || (bytes[0] & 0xfe) == 0xfc)
                return true;
        }

        return false;
    }

    public static string ReconstructOpenAlexAbstract(JsonElement invertedIndexElement)
    {
        if (invertedIndexElement.ValueKind != JsonValueKind.Object)
            return string.Empty;

        var positionedWords = new List<(int Pos, string Word)>();

        foreach (var prop in invertedIndexElement.EnumerateObject())
        {
            if (prop.Value.ValueKind != JsonValueKind.Array)
                continue;

            foreach (var idxEl in prop.Value.EnumerateArray())
            {
                if (idxEl.ValueKind == JsonValueKind.Number && idxEl.TryGetInt32(out var pos) && pos >= 0)
                {
                    positionedWords.Add((pos, prop.Name));
                }
            }
        }

        if (positionedWords.Count == 0)
            return string.Empty;

        return string.Join(" ", positionedWords.OrderBy(x => x.Pos).Select(x => x.Word));
    }

    public static string? ExtractCitationPdfUrl(string html, string? baseUrl = null)
    {
        if (string.IsNullOrWhiteSpace(html))
            return null;

        foreach (Match tagMatch in CitationMetaTagRegex.Matches(html))
        {
            var tag = tagMatch.Value;
            if (!MetaNameCitationPdfRegex.IsMatch(tag))
                continue;

            var contentMatch = MetaContentAttrRegex.Match(tag);
            if (!contentMatch.Success)
                continue;

            var rawUrl = WebUtility.HtmlDecode(contentMatch.Groups[1].Value.Trim());
            if (string.IsNullOrWhiteSpace(rawUrl))
                continue;

            if (Uri.TryCreate(rawUrl, UriKind.Absolute, out var absUri))
                return absUri.ToString();

            if (!string.IsNullOrWhiteSpace(baseUrl) &&
                Uri.TryCreate(baseUrl, UriKind.Absolute, out var baseUri) &&
                Uri.TryCreate(baseUri, rawUrl, out var resolvedUri))
            {
                return resolvedUri.ToString();
            }
        }

        return null;
    }

    public static string ExtractReadableTextFromHtml(string html, out string? pageTitle)
    {
        pageTitle = null;
        if (string.IsNullOrWhiteSpace(html))
            return string.Empty;

        var titleMatch = TitleTagRegex.Match(html);
        if (titleMatch.Success)
        {
            pageTitle = NormalizeWhitespace(WebUtility.HtmlDecode(AnyHtmlTagRegex.Replace(titleMatch.Groups[1].Value, " ")));
        }

        if (string.IsNullOrWhiteSpace(pageTitle))
        {
            var h1Match = H1TagRegex.Match(html);
            if (h1Match.Success)
                pageTitle = NormalizeWhitespace(WebUtility.HtmlDecode(AnyHtmlTagRegex.Replace(h1Match.Groups[1].Value, " ")));
        }

        var working = HtmlCommentRegex.Replace(html, " ");
        working = NoiseBlockRegex.Replace(working, " ");

        var mainMatch = ArticleOrMainRegex.Match(working);
        if (mainMatch.Success)
        {
            working = mainMatch.Groups[2].Value;
        }
        else
        {
            var bodyMatch = BodyRegex.Match(working);
            if (bodyMatch.Success)
                working = bodyMatch.Groups[1].Value;
        }

        working = BlockBreakTagRegex.Replace(working, "\n");
        working = AnyHtmlTagRegex.Replace(working, " ");
        working = WebUtility.HtmlDecode(working);

        var lines = working.Replace("\r\n", "\n").Replace('\r', '\n')
            .Split('\n')
            .Select(l => Regex.Replace(l, @"[ \t]+", " ").Trim())
            .Where(l => l.Length > 0)
            .ToList();

        return string.Join("\n\n", lines);
    }

    public static string? TryExtractDoi(string? input)
    {
        if (string.IsNullOrWhiteSpace(input))
            return null;

        var match = DoiRegex.Match(input.Trim());
        if (!match.Success)
            return null;

        return match.Groups[1].Value.TrimEnd('.', ',', ';', ')');
    }

    private static string FormatStructuredTextDocument(
        string title,
        List<string>? authors,
        int? year,
        string? venue,
        string? doi,
        string? sourceUrl,
        string body)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"Başlık: {title}");
        if (authors != null && authors.Count > 0)
            sb.AppendLine($"Yazarlar: {string.Join(", ", authors)}");
        if (year.HasValue)
            sb.AppendLine($"Yıl: {year.Value}");
        if (!string.IsNullOrWhiteSpace(venue))
            sb.AppendLine($"Kaynak / Dergi: {venue}");
        if (!string.IsNullOrWhiteSpace(doi))
            sb.AppendLine($"DOI: {doi}");
        if (!string.IsNullOrWhiteSpace(sourceUrl))
            sb.AppendLine($"Bağlantı: {sourceUrl}");
        sb.AppendLine();
        sb.AppendLine("---");
        sb.AppendLine();
        sb.AppendLine(body.Trim());
        return sb.ToString();
    }

    private static string DeriveTitleFromUrl(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
            return "Web Makalesi";

        var seg = uri.Segments.LastOrDefault()?.Trim('/');
        if (!string.IsNullOrWhiteSpace(seg))
        {
            var decoded = Uri.UnescapeDataString(seg).Replace('_', ' ').Replace('-', ' ');
            decoded = Path.GetFileNameWithoutExtension(decoded);
            if (!string.IsNullOrWhiteSpace(decoded) && decoded.Length >= 3)
                return $"{decoded} ({uri.Host})";
        }

        return $"Web Makalesi ({uri.Host})";
    }

    private static bool IsGenericDerivedTitle(string title) =>
        title.StartsWith("Web Makalesi", StringComparison.OrdinalIgnoreCase) ||
        title.Contains(" (", StringComparison.Ordinal);

    private static string SanitizeFileName(string title)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var clean = new string(title.Trim().Select(c => invalid.Contains(c) ? '_' : c).ToArray());
        clean = Regex.Replace(clean, @"\s+", " ").Trim();
        if (clean.Length > 110) clean = clean[..110].Trim();
        return string.IsNullOrWhiteSpace(clean) ? "akademik_kaynak" : clean;
    }

    private static string NormalizeWhitespace(string input) =>
        Regex.Replace(input, @"\s+", " ").Trim();

    private static string? GetJsonString(JsonElement el, string propName)
    {
        if (el.ValueKind == JsonValueKind.Object &&
            el.TryGetProperty(propName, out var prop) &&
            prop.ValueKind == JsonValueKind.String)
        {
            return prop.GetString();
        }
        return null;
    }
}
