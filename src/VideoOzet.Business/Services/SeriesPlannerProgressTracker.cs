using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using VideoOzet.Business.DTOs;
using VideoOzet.Business.Interfaces;

namespace VideoOzet.Business.Services;

public class SeriesPlannerProgressTracker : ISeriesPlannerProgressTracker
{
    private const int MaxLogEntries = 20;
    private static readonly TimeSpan ProgressTtl = TimeSpan.FromDays(7);
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private readonly ICacheService _cacheService;
    private readonly ILogger<SeriesPlannerProgressTracker> _logger;

    public SeriesPlannerProgressTracker(
        ICacheService cacheService,
        ILogger<SeriesPlannerProgressTracker> logger)
    {
        _cacheService = cacheService;
        _logger = logger;
    }

    private static string BuildKey(Guid contentRequestId) => $"planner:progress:{contentRequestId}";

    public async Task<SeriesPlannerLiveProgressDto?> GetAsync(Guid contentRequestId, CancellationToken ct = default)
    {
        if (contentRequestId == Guid.Empty)
            return null;

        try
        {
            var raw = await _cacheService.GetAsync(BuildKey(contentRequestId));
            if (string.IsNullOrWhiteSpace(raw))
                return null;

            return JsonSerializer.Deserialize<SeriesPlannerLiveProgressDto>(raw, JsonOptions);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "SeriesPlanner canlı ilerleme durumu Redis'ten okunamadı (RequestId: {RequestId}).", contentRequestId);
            return null;
        }
    }

    public async Task UpdateAsync(
        Guid contentRequestId,
        Action<SeriesPlannerLiveProgressDto> mutate,
        string? logLevel = null,
        string? logMessage = null,
        CancellationToken ct = default)
    {
        if (contentRequestId == Guid.Empty || mutate == null)
            return;

        try
        {
            var state = await GetAsync(contentRequestId, ct) ?? new SeriesPlannerLiveProgressDto
            {
                ContentRequestId = contentRequestId,
                StartedAtUtc = DateTime.UtcNow
            };

            state.ContentRequestId = contentRequestId;
            state.StartedAtUtc ??= DateTime.UtcNow;

            mutate(state);
            state.UpdatedAtUtc = DateTime.UtcNow;
            state.OverallPercent = Math.Clamp(state.OverallPercent, 0, 100);

            if (!string.IsNullOrWhiteSpace(logMessage))
            {
                AddLogEntry(state, logLevel ?? "info", state.StageKey, logMessage.Trim());
            }

            await SaveAsync(contentRequestId, state);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "SeriesPlanner canlı ilerleme durumu güncellenemedi (RequestId: {RequestId}).", contentRequestId);
        }
    }

    public async Task RecordErrorAsync(
        Guid contentRequestId,
        string stageKey,
        string errorMessage,
        CancellationToken ct = default)
    {
        var cleanError = string.IsNullOrWhiteSpace(errorMessage)
            ? "Beklenmeyen bir hata oluştu."
            : errorMessage.Trim();

        await UpdateAsync(
            contentRequestId,
            s =>
            {
                if (!string.IsNullOrWhiteSpace(stageKey))
                    s.StageKey = stageKey;
                s.Status = "Hata";
                s.LastError = cleanError;
                s.Message = cleanError;
            },
            logLevel: "error",
            logMessage: cleanError,
            ct: ct);
    }

    public async Task RecordPausedAsync(
        Guid contentRequestId,
        string message,
        CancellationToken ct = default)
    {
        var cleanMsg = string.IsNullOrWhiteSpace(message)
            ? "İşlem kullanıcı tarafından güvenle duraklatıldı. Tamamlanan kaynaklar önbellekte korundu."
            : message.Trim();

        await UpdateAsync(
            contentRequestId,
            s =>
            {
                s.StageKey = "Duraklatildi";
                s.StageLabel = "Güvenle Duraklatıldı";
                s.Status = "Duraklatildi";
                s.LastError = null;
                s.Message = cleanMsg;
                s.CurrentItemTitle = string.Empty;
                s.CurrentItemType = string.Empty;
                s.CurrentSubStep = null;
                s.TotalSubSteps = null;
            },
            logLevel: "warning",
            logMessage: cleanMsg,
            ct: ct);
    }

    private async Task SaveAsync(Guid contentRequestId, SeriesPlannerLiveProgressDto state)
    {
        var serialized = JsonSerializer.Serialize(state, JsonOptions);
        await _cacheService.SetAsync(BuildKey(contentRequestId), serialized, ProgressTtl);
    }

    private static void AddLogEntry(SeriesPlannerLiveProgressDto state, string level, string stage, string message)
    {
        state.RecentEvents ??= new List<SeriesPlannerLogEntryDto>();

        if (state.RecentEvents.Count > 0 &&
            string.Equals(state.RecentEvents[0].Message, message, StringComparison.Ordinal) &&
            string.Equals(state.RecentEvents[0].Level, level, StringComparison.Ordinal))
        {
            state.RecentEvents[0].TimestampUtc = DateTime.UtcNow;
            return;
        }

        state.RecentEvents.Insert(0, new SeriesPlannerLogEntryDto
        {
            TimestampUtc = DateTime.UtcNow,
            Level = level,
            Stage = stage,
            Message = message
        });

        if (state.RecentEvents.Count > MaxLogEntries)
        {
            state.RecentEvents.RemoveRange(MaxLogEntries, state.RecentEvents.Count - MaxLogEntries);
        }
    }
}
