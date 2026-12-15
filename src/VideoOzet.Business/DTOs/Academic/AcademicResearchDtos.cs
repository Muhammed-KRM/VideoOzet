using System;
using System.Collections.Generic;
using VideoOzet.Data.Enums;

namespace VideoOzet.Business.DTOs.Academic;

public class AcademicSearchResultDto
{
    public string Id { get; set; } = string.Empty;
    public string Source { get; set; } = "openalex"; // "openalex" | "arxiv" | "wikipedia"
    public string Title { get; set; } = string.Empty;
    public List<string> Authors { get; set; } = new();
    public int? Year { get; set; }
    public string? Venue { get; set; }
    public int? CitationCount { get; set; }
    public string Language { get; set; } = "tr";
    public string Abstract { get; set; } = string.Empty;
    public string? Doi { get; set; }
    public string? LandingPageUrl { get; set; }
    public string? PdfUrl { get; set; }
    public bool IsOpenAccess { get; set; }
    public bool HasFullTextPdf { get; set; }
}

public class AcademicSearchResponseDto
{
    public string Query { get; set; } = string.Empty;
    public string Source { get; set; } = "openalex";
    public int TotalCount { get; set; }
    public List<AcademicSearchResultDto> Items { get; set; } = new();
}

public class AcademicImportItemDto
{
    public string Title { get; set; } = string.Empty;
    public List<string>? Authors { get; set; }
    public int? Year { get; set; }
    public string? Venue { get; set; }
    public string? Doi { get; set; }
    public string? PdfUrl { get; set; }
    public string? LandingPageUrl { get; set; }
    public string? Abstract { get; set; }
    public string Source { get; set; } = "openalex";
    public string Language { get; set; } = "tr";
}

public class AcademicImportRequestDto
{
    public List<AcademicImportItemDto> Items { get; set; } = new();
    public KaynakKullanimTuru KullanimTuru { get; set; } = KaynakKullanimTuru.DogrudanReferans;
    public IndekslemeTuru IndekslemeTuru { get; set; } = IndekslemeTuru.HamKaynak;
}

public class WebArticleImportRequestDto
{
    public List<string> Urls { get; set; } = new();
    public KaynakKullanimTuru KullanimTuru { get; set; } = KaynakKullanimTuru.DogrudanReferans;
    public IndekslemeTuru IndekslemeTuru { get; set; } = IndekslemeTuru.HamKaynak;
}

public class AcademicImportedEntryDto
{
    public Guid DokumanId { get; set; }
    public string Title { get; set; } = string.Empty;
    public string Format { get; set; } = ".txt";
    public string Method { get; set; } = "abstract"; // "pdf" | "web-article" | "wikipedia" | "abstract"
    public string? SourceUrl { get; set; }
}

public class AcademicImportOutcomeDto
{
    public int ImportedCount { get; set; }
    public int FailedCount { get; set; }
    public List<AcademicImportedEntryDto> Imported { get; set; } = new();
    public List<string> Errors { get; set; } = new();
}
