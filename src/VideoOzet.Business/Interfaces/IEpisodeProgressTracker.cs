using System;
using System.Threading;
using System.Threading.Tasks;
using VideoOzet.Business.DTOs;
using VideoOzet.Business.Events;

namespace VideoOzet.Business.Interfaces;

public interface IEpisodeProgressTracker
{
    Task<EpisodeLiveProgressDto?> GetAsync(Guid egitimId, int bolumNo, CancellationToken ct = default);

    Task RecordFromPipelineEventAsync(PipelineProgressEvent evt, CancellationToken ct = default);

    Task RecordStartedAsync(Guid egitimId, int bolumNo, int totalScenes, string message, CancellationToken ct = default);

    Task RecordErrorAsync(Guid egitimId, int bolumNo, string errorMessage, CancellationToken ct = default);

    Task RecordPausedAsync(Guid egitimId, int bolumNo, string message, CancellationToken ct = default);
}
