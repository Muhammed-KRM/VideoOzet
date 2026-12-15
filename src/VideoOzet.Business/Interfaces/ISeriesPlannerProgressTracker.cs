using System;
using System.Threading;
using System.Threading.Tasks;
using VideoOzet.Business.DTOs;

namespace VideoOzet.Business.Interfaces;

public interface ISeriesPlannerProgressTracker
{
    Task<SeriesPlannerLiveProgressDto?> GetAsync(Guid contentRequestId, CancellationToken ct = default);

    Task UpdateAsync(
        Guid contentRequestId,
        Action<SeriesPlannerLiveProgressDto> mutate,
        string? logLevel = null,
        string? logMessage = null,
        CancellationToken ct = default);

    Task RecordErrorAsync(
        Guid contentRequestId,
        string stageKey,
        string errorMessage,
        CancellationToken ct = default);

    Task RecordPausedAsync(
        Guid contentRequestId,
        string message,
        CancellationToken ct = default);
}
