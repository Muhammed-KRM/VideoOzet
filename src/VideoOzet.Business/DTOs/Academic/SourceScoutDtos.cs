using System.Collections.Generic;
using VideoOzet.Business.DTOs.Video;
using VideoOzet.Data.Enums;

namespace VideoOzet.Business.DTOs.Academic;

public class SourceScoutRequestDto
{
    public string Topic { get; set; } = string.Empty;
    public string? FocusNote { get; set; }
    public bool IncludeGeneralScientific { get; set; } = true;
    public bool IncludeIslamicThought { get; set; } = true;
    public bool IncludeArticles { get; set; } = true;
    public bool IncludeVideos { get; set; } = true;
    public bool IncludeTurkish { get; set; } = true;
    public bool IncludeForeign { get; set; } = true;
    public int MaxItemsPerBucket { get; set; } = 16;
}

public class ScoutedSourceItemDto
{
    public string Id { get; set; } = string.Empty;
    public string Format { get; set; } = "article"; // "article" | "video"
    public string Perspective { get; set; } = "general_scientific"; // "general_scientific" | "islamic_thought"
    public string Era { get; set; } = "Guncel"; // "Klasik" | "YakinDonem" | "Guncel"
    public string Language { get; set; } = "tr";
    public string Title { get; set; } = string.Empty;
    public string AuthorsOrChannel { get; set; } = string.Empty;
    public string? YearOrDuration { get; set; }
    public int? Year { get; set; }
    public int? DurationSeconds { get; set; }
    public string? VenueOrPlatform { get; set; }
    public long? CitationOrViewCount { get; set; }
    public string? Url { get; set; }
    public string? PdfUrl { get; set; }
    public string? VideoId { get; set; }
    public string? Doi { get; set; }
    public string? ThumbnailUrl { get; set; }
    public string SourceProvider { get; set; } = "openalex"; // "openalex" | "arxiv" | "wikipedia" | "tdv" | "sep" | "youtube" | "ai_reference"
    public bool HasFullTextPdf { get; set; }
    public bool IsImportable { get; set; } = true;
    public string DiscoveryOrigin { get; set; } = "tool_search"; // "tool_search" | "ai_knowledge" | "both_verified"
    public string CuratorReason { get; set; } = string.Empty;
    public string AbstractOrSnippet { get; set; } = string.Empty;
}

public class SourceScoutResponseDto
{
    public string Topic { get; set; } = string.Empty;
    public string ResearchSummary { get; set; } = string.Empty;
    public List<string> KeyThinkers { get; set; } = new();
    public bool UsedLlmForPlanning { get; set; }
    public bool UsedLlmForIndependentScout { get; set; }
    public bool UsedLlmForCuration { get; set; }
    public int TotalToolCandidatesScanned { get; set; }
    public List<string> Warnings { get; set; } = new();
    public List<ScoutedSourceItemDto> ArticlesGeneral { get; set; } = new();
    public List<ScoutedSourceItemDto> ArticlesIslamic { get; set; } = new();
    public List<ScoutedSourceItemDto> VideosGeneral { get; set; } = new();
    public List<ScoutedSourceItemDto> VideosIslamic { get; set; } = new();
}

public class ScoutBulkImportRequestDto
{
    public List<AcademicImportItemDto> Articles { get; set; } = new();
    public List<string> WebUrls { get; set; } = new();
    public List<RemoteImportItemRequestDto> Videos { get; set; } = new();
    public UzaktanAlimModu VideoAlimModu { get; set; } = UzaktanAlimModu.AkilliTranskriptOncelikli;
    public KaynakKullanimTuru KullanimTuru { get; set; } = KaynakKullanimTuru.DogrudanReferans;
    public IndekslemeTuru IndekslemeTuru { get; set; } = IndekslemeTuru.HamKaynak;
}

public class ScoutBulkImportOutcomeDto
{
    public int ImportedArticlesCount { get; set; }
    public int ImportedVideosCount { get; set; }
    public int SkippedDuplicateVideosCount { get; set; }
    public int FailedCount { get; set; }
    public List<string> ImportedTitles { get; set; } = new();
    public List<string> Errors { get; set; } = new();
}
