using Microsoft.AspNetCore.Mvc;
using System;
using System.Threading;
using System.Threading.Tasks;
using VideoOzet.Business.DTOs.Academic;
using VideoOzet.Business.Interfaces;

namespace VideoOzet.API.Controllers;

[ApiController]
[Route("api/academic")]
public class AcademicController : ControllerBase
{
    private readonly IAcademicResearchService _academicService;
    private readonly IAiSourceScoutService _scoutService;

    public AcademicController(
        IAcademicResearchService academicService,
        IAiSourceScoutService scoutService)
    {
        _academicService = academicService;
        _scoutService = scoutService;
    }

    [HttpGet("search")]
    public async Task<IActionResult> Search(
        [FromQuery] string q,
        [FromQuery] string source = "all",
        [FromQuery] string language = "all",
        [FromQuery] int? yearFrom = null,
        [FromQuery] bool openAccessOnly = false,
        [FromQuery] string sort = "relevance",
        [FromQuery] int maxResults = 15,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(q))
            return BadRequest(new { message = "Arama sorgusu (q) boş olamaz." });

        var result = await _academicService.SearchAsync(
            q,
            source,
            language,
            yearFrom,
            openAccessOnly,
            sort,
            maxResults,
            ct);

        return Ok(result);
    }

    [HttpPost("egitimler/{egitimId:guid}/import-papers")]
    public async Task<IActionResult> ImportPapers(
        Guid egitimId,
        [FromBody] AcademicImportRequestDto request,
        CancellationToken ct = default)
    {
        var result = await _academicService.ImportPapersAsync(egitimId, request, ct);
        return Ok(result);
    }

    [HttpPost("egitimler/{egitimId:guid}/import-urls")]
    public async Task<IActionResult> ImportUrls(
        Guid egitimId,
        [FromBody] WebArticleImportRequestDto request,
        CancellationToken ct = default)
    {
        var result = await _academicService.ImportWebArticlesOrDoisAsync(egitimId, request, ct);
        return Ok(result);
    }

    [HttpPost("ai-scout")]
    public async Task<IActionResult> ScoutSources(
        [FromBody] SourceScoutRequestDto request,
        CancellationToken ct = default)
    {
        var result = await _scoutService.ScoutSourcesAsync(request, ct);
        return Ok(result);
    }

    [HttpPost("egitimler/{egitimId:guid}/import-scout")]
    public async Task<IActionResult> ImportScoutSources(
        Guid egitimId,
        [FromBody] ScoutBulkImportRequestDto request,
        CancellationToken ct = default)
    {
        var result = await _scoutService.ImportSelectedSourcesAsync(egitimId, request, ct);
        return Ok(result);
    }
}
