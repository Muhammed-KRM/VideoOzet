using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using VideoOzet.Business.DTOs;
using VideoOzet.Business.Events;
using VideoOzet.Business.Interfaces;

namespace VideoOzet.Business.Services;

public class EpisodeProgressTracker : IEpisodeProgressTracker
{
    private const int MaxLogEntries = 25;
    private static readonly TimeSpan ProgressTtl = TimeSpan.FromDays(7);
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private static readonly Regex EpisodeStageRegex = new(
        @"^(?:BolumUretimi|BolumRevizyon)-(\d+)$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex SceneFractionRegex = new(
        @"(\d+)\s*/\s*(\d+)\s*sahne",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex SceneCountIntroRegex = new(
        @"(\d+)\s*sahnelik",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private readonly ICacheService _cacheService;
    private readonly ILogger<EpisodeProgressTracker> _logger;

    public EpisodeProgressTracker(
        ICacheService cacheService,
        ILogger<EpisodeProgressTracker> logger)
    {
        _cacheService = cacheService;
        _logger = logger;
    }

    private static string BuildKey(Guid egitimId, int bolumNo) => $"episode:progress:{egitimId}:{bolumNo}";

    public async Task<EpisodeLiveProgressDto?> GetAsync(Guid egitimId, int bolumNo, CancellationToken ct = default)
    {
        if (egitimId == Guid.Empty || bolumNo <= 0)
            return null;

        try
        {
            var raw = await _cacheService.GetAsync(BuildKey(egitimId, bolumNo));
            if (string.IsNullOrWhiteSpace(raw))
                return null;

            return JsonSerializer.Deserialize<EpisodeLiveProgressDto>(raw, JsonOptions);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "EpisodeProgress Redis'ten okunamadı (EgitimId={EgitimId}, Bolum={BolumNo}).", egitimId, bolumNo);
            return null;
        }
    }

    public async Task RecordFromPipelineEventAsync(PipelineProgressEvent evt, CancellationToken ct = default)
    {
        if (evt == null || !evt.EgitimId.HasValue || evt.EgitimId.Value == Guid.Empty)
            return;

        var stageMatch = EpisodeStageRegex.Match(evt.Asama ?? string.Empty);
        if (!stageMatch.Success || !int.TryParse(stageMatch.Groups[1].Value, out int bolumNo) || bolumNo <= 0)
            return;

        var egitimId = evt.EgitimId.Value;
        var msg = (evt.Mesaj ?? string.Empty).Trim();
        var durum = (evt.Durum ?? string.Empty).Trim();

        if (string.Equals(durum, "Hata", StringComparison.OrdinalIgnoreCase))
        {
            await RecordErrorAsync(egitimId, bolumNo, msg, ct);
            return;
        }

        if (string.Equals(durum, "Duraklatildi", StringComparison.OrdinalIgnoreCase))
        {
            await RecordPausedAsync(egitimId, bolumNo, msg, ct);
            return;
        }

        await UpdateAsync(egitimId, bolumNo, s =>
        {
            if (string.Equals(durum, "Tamamlandi", StringComparison.OrdinalIgnoreCase))
            {
                s.StageKey = "Tamamlandi";
                s.StageLabel = "Bölüm Hazır";
                s.Status = "Tamamlandi";
                s.OverallPercent = 100;
                if (s.TotalScenes > 0)
                    s.CompletedScenes = s.TotalScenes;
                s.LastError = null;
                s.Message = string.IsNullOrWhiteSpace(msg) ? $"{bolumNo}. bölüm başarıyla üretildi." : msg;
                return;
            }

            s.Status = "Isleniyor";
            s.LastError = null;
            if (!string.IsNullOrWhiteSpace(msg))
                s.Message = msg;

            var introSceneMatch = SceneCountIntroRegex.Match(msg);
            if (introSceneMatch.Success && int.TryParse(introSceneMatch.Groups[1].Value, out int totalFromIntro) && totalFromIntro > 0)
            {
                s.TotalScenes = totalFromIntro;
            }

            var fractionMatch = SceneFractionRegex.Match(msg);
            if (fractionMatch.Success &&
                int.TryParse(fractionMatch.Groups[1].Value, out int doneCount) &&
                int.TryParse(fractionMatch.Groups[2].Value, out int totalCount) &&
                totalCount > 0)
            {
                s.CompletedScenes = Math.Clamp(doneCount, 0, totalCount);
                s.TotalScenes = totalCount;
            }

            if (ContainsAny(msg, "Kalite Kontrol", "QC", "Auto-Refine", "Öz-Düzeltme", "Tüm senaryo"))
            {
                s.StageKey = "KaliteKontrol";
                s.StageLabel = "Kalite Kontrol (QC)";
                s.OverallPercent = evt.Yuzde ?? Math.Max(s.OverallPercent, 92);
            }
            else if (ContainsAny(msg, "Aşama 3/3", "devir defteri"))
            {
                s.StageKey = "DevirDefteri";
                s.StageLabel = "Devir Defteri";
                s.OverallPercent = evt.Yuzde ?? Math.Max(s.OverallPercent, 86);
            }
            else if (ContainsAny(msg, "Aşama 2/3", "prompter", "yazıldı", "sentezleniyor"))
            {
                s.StageKey = "SahneYazimi";
                s.StageLabel = "Sahne & Prompter Yazımı";
                int computed = s.TotalScenes > 0
                    ? 32 + (int)Math.Round(50.0 * s.CompletedScenes / s.TotalScenes)
                    : 35;
                s.OverallPercent = evt.Yuzde ?? Math.Max(s.OverallPercent, computed);
            }
            else if (ContainsAny(msg, "Aşama 1/3", "Araştırma Özeti", "genişletiliyor", "zaman-kelime planı"))
            {
                s.StageKey = "ArastirmaOzeti";
                s.StageLabel = "Araştırma Özeti";
                s.OverallPercent = evt.Yuzde ?? Math.Max(s.OverallPercent, 20);
            }
            else if (ContainsAny(msg, "kaynaklar toplanıyor", "KaynakBaglami", "yeniden başlatıldı"))
            {
                s.StageKey = "KaynakBaglami";
                s.StageLabel = "Kaynak Bağlamı (RAG)";
                s.OverallPercent = evt.Yuzde ?? Math.Max(s.OverallPercent, 10);
            }
            else if (evt.Yuzde.HasValue)
            {
                s.OverallPercent = Math.Max(s.OverallPercent, evt.Yuzde.Value);
            }
        },
        logLevel: string.Equals(durum, "Tamamlandi", StringComparison.OrdinalIgnoreCase) ? "success" : "info",
        logMessage: msg,
        ct: ct);
    }

    public async Task RecordStartedAsync(Guid egitimId, int bolumNo, int totalScenes, string message, CancellationToken ct = default)
    {
        if (egitimId == Guid.Empty || bolumNo <= 0)
            return;

        var cleanMsg = string.IsNullOrWhiteSpace(message)
            ? $"{bolumNo}. bölüm üretimi başlatıldı..."
            : message.Trim();

        await UpdateAsync(egitimId, bolumNo, s =>
        {
            s.StageKey = "KaynakBaglami";
            s.StageLabel = "Kaynak Bağlamı (RAG)";
            s.Status = "Isleniyor";
            s.OverallPercent = 5;
            s.CompletedScenes = 0;
            if (totalScenes > 0)
                s.TotalScenes = totalScenes;
            s.LastError = null;
            s.LastWarning = null;
            s.StartedAtUtc = DateTime.UtcNow;
            s.Message = cleanMsg;
        }, "info", cleanMsg, ct);
    }

    public async Task RecordErrorAsync(Guid egitimId, int bolumNo, string errorMessage, CancellationToken ct = default)
    {
        if (egitimId == Guid.Empty || bolumNo <= 0)
            return;

        var cleanError = string.IsNullOrWhiteSpace(errorMessage)
            ? "Bölüm üretimi sırasında beklenmeyen bir hata oluştu."
            : errorMessage.Trim();

        await UpdateAsync(egitimId, bolumNo, s =>
        {
            s.Status = "Hata";
            s.LastError = cleanError;
            s.Message = cleanError;
        }, "error", cleanError, ct);
    }

    public async Task RecordPausedAsync(Guid egitimId, int bolumNo, string message, CancellationToken ct = default)
    {
        if (egitimId == Guid.Empty || bolumNo <= 0)
            return;

        var cleanMsg = string.IsNullOrWhiteSpace(message)
            ? "Bölüm üretimi kullanıcı tarafından durduruldu."
            : message.Trim();

        await UpdateAsync(egitimId, bolumNo, s =>
        {
            s.StageKey = "Duraklatildi";
            s.StageLabel = "Durduruldu";
            s.Status = "Duraklatildi";
            s.LastError = null;
            s.Message = cleanMsg;
        }, "warning", cleanMsg, ct);
    }

    private async Task UpdateAsync(
        Guid egitimId,
        int bolumNo,
        Action<EpisodeLiveProgressDto> mutate,
        string? logLevel,
        string? logMessage,
        CancellationToken ct)
    {
        try
        {
            var state = await GetAsync(egitimId, bolumNo, ct) ?? new EpisodeLiveProgressDto
            {
                EgitimId = egitimId,
                BolumNo = bolumNo,
                StartedAtUtc = DateTime.UtcNow
            };

            state.EgitimId = egitimId;
            state.BolumNo = bolumNo;
            state.StartedAtUtc ??= DateTime.UtcNow;

            mutate(state);
            state.UpdatedAtUtc = DateTime.UtcNow;
            state.OverallPercent = Math.Clamp(state.OverallPercent, 0, 100);

            if (!string.IsNullOrWhiteSpace(logMessage))
            {
                AddLogEntry(state, logLevel ?? "info", state.StageKey, logMessage.Trim());
            }

            var serialized = JsonSerializer.Serialize(state, JsonOptions);
            await _cacheService.SetAsync(BuildKey(egitimId, bolumNo), serialized, ProgressTtl);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "EpisodeProgress Redis'e yazılamadı (EgitimId={EgitimId}, Bolum={BolumNo}).", egitimId, bolumNo);
        }
    }

    private static bool ContainsAny(string text, params string[] needles)
    {
        foreach (var needle in needles)
        {
            if (text.Contains(needle, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    private static void AddLogEntry(EpisodeLiveProgressDto state, string level, string stage, string message)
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
