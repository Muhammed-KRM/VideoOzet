using System;
using System.Collections.Generic;

namespace VideoOzet.Business.DTOs;

public class SourceTopicExtractionProgress
{
    public int ProcessedCount { get; set; }
    public int TotalCount { get; set; }
    public int CachedCount { get; set; }
    public int ExtractedCount { get; set; }
    public int FailedCount { get; set; }
    public int VideoTotal { get; set; }
    public int VideoDone { get; set; }
    public int DocTotal { get; set; }
    public int DocDone { get; set; }
    public string CurrentSourceTitle { get; set; } = string.Empty;
    public string CurrentSourceType { get; set; } = string.Empty;
    public int? CurrentChunk { get; set; }
    public int? TotalChunks { get; set; }
    public string? WarningMessage { get; set; }
    public bool FromCache { get; set; }
}

public class SeriesPlannerLiveProgressDto
{
    public Guid ContentRequestId { get; set; }
    public string StageKey { get; set; } = "KaynakTarama";
    public string StageLabel { get; set; } = "Kaynaklar Taranıyor";
    public string Status { get; set; } = "Bekliyor";
    public string Message { get; set; } = string.Empty;
    public int OverallPercent { get; set; }
    public int ProcessedSources { get; set; }
    public int TotalSources { get; set; }
    public int CachedSources { get; set; }
    public int NewlyExtractedSources { get; set; }
    public int FailedSources { get; set; }
    public int VideoDone { get; set; }
    public int VideoTotal { get; set; }
    public int DocDone { get; set; }
    public int DocTotal { get; set; }
    public string CurrentItemTitle { get; set; } = string.Empty;
    public string CurrentItemType { get; set; } = string.Empty;
    public int? CurrentSubStep { get; set; }
    public int? TotalSubSteps { get; set; }
    public string? LastError { get; set; }
    public string? LastWarning { get; set; }
    public DateTime? StartedAtUtc { get; set; }
    public DateTime UpdatedAtUtc { get; set; } = DateTime.UtcNow;
    public List<SeriesPlannerLogEntryDto> RecentEvents { get; set; } = new();
}

public class SeriesPlannerLogEntryDto
{
    public DateTime TimestampUtc { get; set; } = DateTime.UtcNow;
    public string Level { get; set; } = "info";
    public string Stage { get; set; } = string.Empty;
    public string Message { get; set; } = string.Empty;
}

public class EpisodeLiveProgressDto
{
    public Guid EgitimId { get; set; }
    public int BolumNo { get; set; }
    public string StageKey { get; set; } = "KaynakBaglami";
    public string StageLabel { get; set; } = "Kaynak Bağlamı (RAG)";
    public string Status { get; set; } = "Bekliyor";
    public string Message { get; set; } = string.Empty;
    public int OverallPercent { get; set; }
    public int CompletedScenes { get; set; }
    public int TotalScenes { get; set; }
    public string? LastError { get; set; }
    public string? LastWarning { get; set; }
    public DateTime? StartedAtUtc { get; set; }
    public DateTime UpdatedAtUtc { get; set; } = DateTime.UtcNow;
    public List<SeriesPlannerLogEntryDto> RecentEvents { get; set; } = new();
}

