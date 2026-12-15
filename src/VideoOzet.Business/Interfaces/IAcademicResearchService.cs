using System;
using System.Threading;
using System.Threading.Tasks;
using VideoOzet.Business.DTOs.Academic;

namespace VideoOzet.Business.Interfaces;

public interface IAcademicResearchService
{
    Task<AcademicSearchResponseDto> SearchAsync(
        string query,
        string source = "all",
        string language = "all",
        int? yearFrom = null,
        bool openAccessOnly = false,
        string sort = "relevance",
        int maxResults = 15,
        CancellationToken ct = default);

    Task<AcademicImportOutcomeDto> ImportPapersAsync(
        Guid egitimId,
        AcademicImportRequestDto request,
        CancellationToken ct = default);

    Task<AcademicImportOutcomeDto> ImportWebArticlesOrDoisAsync(
        Guid egitimId,
        WebArticleImportRequestDto request,
        CancellationToken ct = default);
}
