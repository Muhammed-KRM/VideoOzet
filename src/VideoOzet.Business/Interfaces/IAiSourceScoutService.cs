using System;
using System.Threading;
using System.Threading.Tasks;
using VideoOzet.Business.DTOs.Academic;

namespace VideoOzet.Business.Interfaces;

public interface IAiSourceScoutService
{
    Task<SourceScoutResponseDto> ScoutSourcesAsync(SourceScoutRequestDto request, CancellationToken ct = default);
    Task<ScoutBulkImportOutcomeDto> ImportSelectedSourcesAsync(Guid egitimId, ScoutBulkImportRequestDto request, CancellationToken ct = default);
}
