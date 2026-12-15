using MassTransit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using VideoOzet.Business.Events;
using VideoOzet.Business.Infrastructure.AI;
using VideoOzet.Business.Interfaces;
using VideoOzet.Data.Context;
using VideoOzet.Data.Entities;
using VideoOzet.Worker.Services;

namespace VideoOzet.Worker.Consumers;

/// <summary>
/// İsteğe bağlı tekil/toplu çeviri tüketici işçisi:
/// Kaynağın ham metnini terim korumalı şekilde Türkçeye çevirir ve
/// yalnızca CevrilmisOzetMetni alanını günceller.
/// RAG vektör indeksine (video_chunk_documents) veya işlem durumuna dokunmaz.
/// </summary>
public class TranslateSourceConsumer : IConsumer<TranslateSourceRequestedEvent>
{
    private const int TranslationSectionChars = 15000;

    private readonly ILogger<TranslateSourceConsumer> _logger;
    private readonly AppDbContext _dbContext;
    private readonly IGeminiProvider _geminiProvider;
    private readonly IPublishEndpoint _publishEndpoint;
    private readonly IPipelineStateTracker? _stateTracker;

    public TranslateSourceConsumer(
        ILogger<TranslateSourceConsumer> logger,
        AppDbContext dbContext,
        IGeminiProvider geminiProvider,
        IPublishEndpoint publishEndpoint,
        IPipelineStateTracker? stateTracker = null)
    {
        _logger = logger;
        _dbContext = dbContext;
        _geminiProvider = geminiProvider;
        _publishEndpoint = publishEndpoint;
        _stateTracker = stateTracker;
    }

    public async Task Consume(ConsumeContext<TranslateSourceRequestedEvent> context)
    {
        var evt = context.Message;
        var tip = (evt.KaynakTipi ?? "dokuman").Trim().ToLowerInvariant();
        _logger.LogInformation("TranslateSourceConsumer started for {Tip}: {KaynakId}", tip, evt.KaynakId);

        try
        {
            if (tip == "video")
            {
                await TranslateVideoAsync(evt, context.CancellationToken);
            }
            else
            {
                await TranslateDokumanAsync(evt, context.CancellationToken);
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "TranslateSourceConsumer failed for {Tip}: {KaynakId}", tip, evt.KaynakId);

            await ConsumerFailureGuard.TryRunAsync(_logger, "PublishTranslateError", () =>
                _publishEndpoint.Publish(new PipelineProgressEvent
                {
                    VideoId = evt.KaynakId,
                    EgitimId = evt.EgitimId,
                    Asama = "Ceviri",
                    Durum = "Hata",
                    Mesaj = $"Türkçe çeviri sırasında hata oluştu: {ex.Message}"
                }, CancellationToken.None));

            throw;
        }
    }

    private async Task TranslateDokumanAsync(TranslateSourceRequestedEvent evt, CancellationToken ct)
    {
        var dokuman = await _dbContext.Dokumanlar
            .Include(d => d.DokumanMetin)
            .FirstOrDefaultAsync(d => d.Id == evt.KaynakId, ct);

        if (dokuman?.DokumanMetin == null || string.IsNullOrWhiteSpace(dokuman.DokumanMetin.HamMetin))
        {
            _logger.LogWarning("Çevrilecek doküman ham metni bulunamadı: {DokumanId}", evt.KaynakId);
            return;
        }

        var metin = dokuman.DokumanMetin;
        if (!evt.ForceRetranslate && !string.IsNullOrWhiteSpace(metin.CevrilmisOzetMetni))
        {
            _logger.LogInformation("Doküman Türkçe çevirisi zaten mevcut, atlanıyor: {DokumanId}", evt.KaynakId);
            return;
        }

        var lang = GeminiSummarizer.DetectLanguageReliably(metin.HamMetin, null, metin.OrijinalDil);
        if (lang.Equals("tr", StringComparison.OrdinalIgnoreCase))
        {
            _logger.LogInformation("Doküman zaten Türkçe tespit edildi, çeviri atlandı: {DokumanId}", evt.KaynakId);
            return;
        }

        var translated = await TranslateLongTextInSectionsAsync(evt.KaynakId, evt.EgitimId, metin.HamMetin, lang, ct);
        if (string.IsNullOrWhiteSpace(translated))
        {
            throw new InvalidOperationException("Çeviri sağlayıcısı boş yanıt döndürdü.");
        }

        metin.CevrilmisOzetMetni = translated;
        metin.OrijinalDil = lang;
        metin.LlmModel = string.IsNullOrWhiteSpace(_geminiProvider.ActiveModelName)
            ? "gemini-3.8-flash-tiered"
            : _geminiProvider.ActiveModelName;

        await _dbContext.SaveChangesAsync(ct);

        await PublishProgressAsync(evt.KaynakId, evt.EgitimId, "Ceviri", "Tamamlandi",
            "Ham metin Türkçe çevirisi tamamlandı (orijinal RAG indeksi korundu).", 100, 1, 1, ct);

        _logger.LogInformation("Doküman ham metin Türkçe çevirisi tamamlandı: {DokumanId} ({Chars} kr)", evt.KaynakId, translated.Length);
    }

    private async Task TranslateVideoAsync(TranslateSourceRequestedEvent evt, CancellationToken ct)
    {
        var video = await _dbContext.Videolar
            .Include(v => v.Transcript)
            .Include(v => v.Summary)
            .FirstOrDefaultAsync(v => v.Id == evt.KaynakId, ct);

        if (video?.Transcript == null || string.IsNullOrWhiteSpace(video.Transcript.HamMetin))
        {
            _logger.LogWarning("Çevrilecek video transkripti bulunamadı: {VideoId}", evt.KaynakId);
            return;
        }

        if (!evt.ForceRetranslate && !string.IsNullOrWhiteSpace(video.Summary?.CevrilmisOzetMetni))
        {
            _logger.LogInformation("Video Türkçe çevirisi zaten mevcut, atlanıyor: {VideoId}", evt.KaynakId);
            return;
        }

        var lang = GeminiSummarizer.DetectLanguageReliably(video.Transcript.HamMetin, null, video.Transcript.Dil);
        if (lang.Equals("tr", StringComparison.OrdinalIgnoreCase))
        {
            _logger.LogInformation("Video zaten Türkçe tespit edildi, çeviri atlandı: {VideoId}", evt.KaynakId);
            return;
        }

        video.Transcript.Dil = lang;

        var translated = await TranslateLongTextInSectionsAsync(evt.KaynakId, evt.EgitimId, video.Transcript.HamMetin, lang, ct);
        if (string.IsNullOrWhiteSpace(translated))
        {
            throw new InvalidOperationException("Çeviri sağlayıcısı boş yanıt döndürdü.");
        }

        var modelName = string.IsNullOrWhiteSpace(_geminiProvider.ActiveModelName)
            ? "gemini-3.8-flash-tiered"
            : _geminiProvider.ActiveModelName;

        if (video.Summary != null)
        {
            video.Summary.CevrilmisOzetMetni = translated;
            video.Summary.OrijinalDil = lang;
            if (string.IsNullOrWhiteSpace(video.Summary.LlmModel))
            {
                video.Summary.LlmModel = modelName;
            }
        }
        else
        {
            var summary = new VideoSummary
            {
                VideoId = video.Id,
                OzetMetni = string.Empty,
                CevrilmisOzetMetni = translated,
                OrijinalDil = lang,
                KonuBasliklari = "[]",
                KonuEtiketleri = "[]",
                LlmModel = modelName,
                OlusturmaTarihi = DateTime.UtcNow
            };
            _dbContext.VideoSummaries.Add(summary);
        }

        await _dbContext.SaveChangesAsync(ct);

        await PublishProgressAsync(evt.KaynakId, evt.EgitimId, "Ceviri", "Tamamlandi",
            "Transkript Türkçe çevirisi tamamlandı (orijinal RAG indeksi korundu).", 100, 1, 1, ct);

        _logger.LogInformation("Video ham metin Türkçe çevirisi tamamlandı: {VideoId} ({Chars} kr)", evt.KaynakId, translated.Length);
    }

    private async Task<string> TranslateLongTextInSectionsAsync(
        Guid kaynakId,
        Guid egitimId,
        string rawText,
        string sourceLang,
        CancellationToken ct)
    {
        var sections = GeminiSummarizer.SplitIntoSemanticSections(rawText, TranslationSectionChars);
        if (sections.Count == 0)
            return string.Empty;

        var translatedParts = new List<string>(sections.Count);
        for (int i = 0; i < sections.Count; i++)
        {
            ct.ThrowIfCancellationRequested();

            int pct = Math.Clamp((int)Math.Round(((i + 0.5) / sections.Count) * 95.0), 5, 95);
            await PublishProgressAsync(
                kaynakId,
                egitimId,
                "Ceviri",
                "Basladi",
                sections.Count > 1
                    ? $"Ham metin Türkçeye çevriliyor ({i + 1}/{sections.Count} bölüm)..."
                    : $"Ham metin ({sourceLang.ToUpperInvariant()}) Türkçeye çevriliyor...",
                pct,
                i + 1,
                sections.Count,
                ct);

            var part = await _geminiProvider.TranslateDistilledSummaryToTurkishAsync(sections[i], sourceLang);
            if (!string.IsNullOrWhiteSpace(part))
            {
                translatedParts.Add(part.Trim());
            }
        }

        return string.Join("\n\n", translatedParts);
    }

    private async Task PublishProgressAsync(
        Guid kaynakId,
        Guid egitimId,
        string asama,
        string durum,
        string mesaj,
        int yuzde,
        int mevcutAdim,
        int toplamAdim,
        CancellationToken ct)
    {
        var evt = new PipelineProgressEvent
        {
            VideoId = kaynakId,
            EgitimId = egitimId,
            Asama = asama,
            Durum = durum,
            Mesaj = mesaj,
            Yuzde = yuzde,
            MevcutAdim = mevcutAdim,
            ToplamAdim = toplamAdim
        };

        await _publishEndpoint.Publish(evt, ct);
    }
}

public class TranslateSourceConsumerDefinition : ConsumerDefinition<TranslateSourceConsumer>
{
    public TranslateSourceConsumerDefinition()
    {
        ConcurrentMessageLimit = 1;
    }

    protected override void ConfigureConsumer(
        IReceiveEndpointConfigurator endpointConfigurator,
        IConsumerConfigurator<TranslateSourceConsumer> consumerConfigurator,
        IRegistrationContext context)
    {
        endpointConfigurator.PrefetchCount = 1;
    }
}
