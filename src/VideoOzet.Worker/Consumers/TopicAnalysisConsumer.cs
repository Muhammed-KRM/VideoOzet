using MassTransit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using VideoOzet.Business.DTOs;
using VideoOzet.Business.Events;
using VideoOzet.Business.Helpers;
using VideoOzet.Business.Interfaces;
using VideoOzet.Business.Services;
using VideoOzet.Data.Context;
using VideoOzet.Data.Entities;
using VideoOzet.Data.Enums;
using VideoOzet.Worker.Services;

namespace VideoOzet.Worker.Consumers;

public class TopicAnalysisConsumer : IConsumer<TopicAnalysisRequestedEvent>
{
    private readonly AppDbContext _dbContext;
    private readonly ISynthesisProvider _synthesisProvider;
    private readonly ISourceTopicMapper _topicMapper;
    private readonly ISourceContextBuilder? _sourceContextBuilder;
    private readonly IPlanningBriefAssistantService? _planningBriefAssistant;
    private readonly ISeriesPlannerProgressTracker? _progressTracker;
    private readonly ILogService _logService;
    private readonly ILogger<TopicAnalysisConsumer> _logger;

    public TopicAnalysisConsumer(
        AppDbContext dbContext,
        ISynthesisProvider synthesisProvider,
        ISourceTopicMapper topicMapper,
        ILogService logService,
        ILogger<TopicAnalysisConsumer> logger,
        ISourceContextBuilder? sourceContextBuilder = null,
        IPlanningBriefAssistantService? planningBriefAssistant = null,
        ISeriesPlannerProgressTracker? progressTracker = null)
    {
        _dbContext = dbContext;
        _synthesisProvider = synthesisProvider;
        _topicMapper = topicMapper;
        _logService = logService;
        _logger = logger;
        _sourceContextBuilder = sourceContextBuilder;
        _planningBriefAssistant = planningBriefAssistant;
        _progressTracker = progressTracker;
    }

    public async Task Consume(ConsumeContext<TopicAnalysisRequestedEvent> context)
    {
        var message = context.Message;

        var request = await _dbContext.ContentRequests
            .Include(x => x.Egitim)
            .FirstOrDefaultAsync(x => x.Id == message.ContentRequestId, context.CancellationToken);

        if (request == null)
        {
            _logger.LogWarning("ContentRequest {Id} bulunamadı.", message.ContentRequestId);
            return;
        }

        if (request.Durum == ContentRequestDurumu.Hata)
        {
            _logger.LogInformation("ContentRequest {Id} daha önce durdurulmuş/iptal edilmiş, TopicAnalysis atlanıyor.", message.ContentRequestId);
            return;
        }

        try
        {
            // 1. Durum Güncelle
            var konuAnalizi = await _dbContext.KonuAnalizleri.FirstOrDefaultAsync(x => x.ContentRequestId == request.Id, context.CancellationToken);
            if (konuAnalizi == null)
            {
                konuAnalizi = new KonuAnalizi
                {
                    ContentRequestId = request.Id,
                    Durum = AnalizDurumu.Isleniyor
                };
                _dbContext.KonuAnalizleri.Add(konuAnalizi);
            }
            else
            {
                konuAnalizi.Durum = AnalizDurumu.Isleniyor;
            }

            await _dbContext.SaveChangesAsync(context.CancellationToken);

            if (_progressTracker != null)
            {
                await _progressTracker.UpdateAsync(
                    request.Id,
                    s =>
                    {
                        s.StageKey = "KaynakTarama";
                        s.StageLabel = "Kaynaklar Taranıyor";
                        s.Status = "Isleniyor";
                        s.OverallPercent = 2;
                        s.LastError = null;
                        s.LastWarning = null;
                        s.CurrentItemTitle = string.Empty;
                        s.CurrentItemType = string.Empty;
                        s.CurrentSubStep = null;
                        s.TotalSubSteps = null;
                        s.Message = "Eğitimdeki tüm kaynaklar kontrol ediliyor...";
                    },
                    logLevel: "info",
                    logMessage: "Konu ve kaynak tarama süreci başlatıldı.",
                    ct: context.CancellationToken);
            }

            await context.Publish(new PipelineProgressEvent
            {
                ContentRequestId = request.Id,
                VideoId = Guid.Empty,
                EgitimId = message.EgitimId,
                Asama = "KaynakTarama",
                Durum = "Basladi",
                Yuzde = 2,
                Mesaj = "Eğitimdeki tüm kaynaklar kontrol ediliyor..."
            }, context.CancellationToken);

            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(context.CancellationToken);
            var lastCancelCheckUtc = DateTime.MinValue;
            var lastSignalRPublishUtc = DateTime.MinValue;

            // 2. Zengin Yapılandırılmış Kaynak Kartları (%100 Kaynak Görünürlüğü; boş dönerse BuildTopicDigestAsync fallback)
            var structuredCards = await _topicMapper.GetStructuredSourceCardsAsync(
                message.EgitimId,
                async progress =>
                {
                    var nowUtc = DateTime.UtcNow;
                    if (!progress.FromCache || (nowUtc - lastCancelCheckUtc).TotalSeconds >= 2.0)
                    {
                        lastCancelCheckUtc = nowUtc;
                        var latestDurum = await _dbContext.ContentRequests.AsNoTracking()
                            .Where(x => x.Id == request.Id)
                            .Select(x => x.Durum)
                            .FirstOrDefaultAsync(CancellationToken.None);

                        if (latestDurum == ContentRequestDurumu.Hata)
                        {
                            linkedCts.Cancel();
                            linkedCts.Token.ThrowIfCancellationRequested();
                        }
                    }

                    int overallPct = progress.TotalCount > 0
                        ? Math.Clamp((int)Math.Round(progress.ProcessedCount * 60.0 / progress.TotalCount), 2, 60)
                        : 10;

                    string chunkSuffix = (progress.TotalChunks ?? 0) > 1 && progress.CurrentChunk.HasValue
                        ? $" (Pencere {progress.CurrentChunk}/{progress.TotalChunks})"
                        : string.Empty;

                    string liveMsg = !string.IsNullOrWhiteSpace(progress.WarningMessage)
                        ? progress.WarningMessage!
                        : progress.FromCache
                            ? $"Kaynak kartları hazırlanıyor: {progress.ProcessedCount}/{progress.TotalCount} (önbellek: {progress.CachedCount}, yeni: {progress.ExtractedCount})"
                            : $"İnceleniyor: {progress.CurrentSourceTitle}{chunkSuffix} ({progress.ProcessedCount}/{progress.TotalCount})";

                    string? logLevel = null;
                    string? logMessage = null;
                    if (!string.IsNullOrWhiteSpace(progress.WarningMessage))
                    {
                        logLevel = "warning";
                        logMessage = progress.WarningMessage;
                    }
                    else if (!progress.FromCache && progress.CurrentChunk == null && progress.ProcessedCount > 0)
                    {
                        logLevel = "success";
                        logMessage = $"{progress.CurrentSourceType} tamamlandı: {progress.CurrentSourceTitle} ({progress.ProcessedCount}/{progress.TotalCount})";
                    }
                    else if (progress.FromCache && progress.ProcessedCount > 0 && (progress.ProcessedCount % 15 == 0 || progress.ProcessedCount == progress.TotalCount))
                    {
                        logLevel = "info";
                        logMessage = $"Önbellekten {progress.ProcessedCount}/{progress.TotalCount} kaynak yüklendi.";
                    }

                    if (_progressTracker != null)
                    {
                        await _progressTracker.UpdateAsync(
                            request.Id,
                            s =>
                            {
                                s.StageKey = "KaynakTarama";
                                s.StageLabel = "Kaynaklar Taranıyor";
                                s.Status = "Isleniyor";
                                s.OverallPercent = overallPct;
                                s.ProcessedSources = progress.ProcessedCount;
                                s.TotalSources = progress.TotalCount;
                                s.CachedSources = progress.CachedCount;
                                s.NewlyExtractedSources = progress.ExtractedCount;
                                s.FailedSources = progress.FailedCount;
                                s.VideoDone = progress.VideoDone;
                                s.VideoTotal = progress.VideoTotal;
                                s.DocDone = progress.DocDone;
                                s.DocTotal = progress.DocTotal;
                                s.CurrentItemTitle = progress.CurrentSourceTitle;
                                s.CurrentItemType = progress.CurrentSourceType;
                                s.CurrentSubStep = progress.CurrentChunk;
                                s.TotalSubSteps = progress.TotalChunks;
                                if (!string.IsNullOrWhiteSpace(progress.WarningMessage))
                                    s.LastWarning = progress.WarningMessage;
                                s.Message = liveMsg;
                            },
                            logLevel: logLevel,
                            logMessage: logMessage,
                            ct: CancellationToken.None);
                    }

                    if (!string.IsNullOrWhiteSpace(progress.WarningMessage) ||
                        (!progress.FromCache && progress.CurrentChunk == null) ||
                        (nowUtc - lastSignalRPublishUtc).TotalSeconds >= 2.0)
                    {
                        lastSignalRPublishUtc = nowUtc;
                        await context.Publish(new PipelineProgressEvent
                        {
                            ContentRequestId = request.Id,
                            VideoId = Guid.Empty,
                            EgitimId = message.EgitimId,
                            Asama = "KaynakTarama",
                            Durum = "Isleniyor",
                            Yuzde = overallPct,
                            MevcutAdim = progress.ProcessedCount,
                            ToplamAdim = progress.TotalCount,
                            Mesaj = liveMsg
                        }, CancellationToken.None);
                    }
                },
                linkedCts.Token);
            string allSourcesData;
            if (structuredCards != null && structuredCards.Count > 0)
            {
                allSourcesData = FormatStructuredSourceCards(structuredCards);
            }
            else
            {
                allSourcesData = await _topicMapper.BuildTopicDigestAsync(message.EgitimId, context.CancellationToken);
            }

            var combinedSources = allSourcesData;
            if (_sourceContextBuilder != null)
            {
                List<string> queries;
                if (!string.IsNullOrWhiteSpace(request.PlanlamaBrifi))
                {
                    var courseLanguages = structuredCards?
                        .Select(c => c.Dil)
                        .Where(d => !string.IsNullOrWhiteSpace(d))
                        .Distinct(StringComparer.OrdinalIgnoreCase)
                        .ToList();

                    queries = _planningBriefAssistant != null
                        ? (await _planningBriefAssistant.ExtractRagSearchQueriesAsync(request.Konu, request.PlanlamaBrifi, courseLanguages, context.CancellationToken)).ToList()
                        : PlanningBriefAssistantService.ExtractDeterministicQueries(request.Konu, request.PlanlamaBrifi).ToList();
                }
                else
                {
                    queries = new List<string>();
                    if (!string.IsNullOrWhiteSpace(request.Konu))
                        queries.Add(request.Konu);
                    if (!string.IsNullOrWhiteSpace(request.EkTonTalimati))
                        queries.Add(request.EkTonTalimati);
                }

                var sourceContext = await _sourceContextBuilder.BuildContextAsync(
                    message.EgitimId,
                    queries,
                    maxChars: 75000,
                    ct: linkedCts.Token);

                if (sourceContext != null && !string.IsNullOrWhiteSpace(sourceContext.ContextText))
                {
                    combinedSources = $"--- KONU VE TÜM KAYNAK KARTLARI DÖKÜMÜ ---\n{allSourcesData}\n\n--- SEÇİLİ GERÇEK KAYNAK METİNLERİ ([K#]) ---\n{sourceContext.ContextText}";
                }
            }

            // İptal kontrolü (kullanıcı durdurmuşsa LLM sentezine geçmeden çık)
            var currentDurum = await _dbContext.ContentRequests.AsNoTracking()
                .Where(x => x.Id == request.Id)
                .Select(x => x.Durum)
                .FirstOrDefaultAsync(CancellationToken.None);
            if (currentDurum == ContentRequestDurumu.Hata)
            {
                _logger.LogInformation("ContentRequest {Id} kullanıcı tarafından durdurulduğu için analiz iptal edildi.", request.Id);
                if (_progressTracker != null)
                {
                    await _progressTracker.RecordPausedAsync(
                        request.Id,
                        "İşlem kullanıcı tarafından güvenle duraklatıldı. Tamamlanan kaynaklar önbellekte korundu.",
                        CancellationToken.None);
                }
                return;
            }

            if (_progressTracker != null)
            {
                await _progressTracker.UpdateAsync(
                    request.Id,
                    s =>
                    {
                        s.StageKey = "KonuAnalizi";
                        s.StageLabel = "Konu ve Yazar Tezi Sentezi";
                        s.Status = "Isleniyor";
                        s.OverallPercent = 64;
                        s.CurrentItemTitle = string.Empty;
                        s.CurrentItemType = string.Empty;
                        s.CurrentSubStep = null;
                        s.TotalSubSteps = null;
                        s.Message = "Tüm kaynak kartları hazır. AI ana fikir ve konu haritasını sentezliyor...";
                    },
                    logLevel: "info",
                    logMessage: $"Tüm kaynak kartları ({structuredCards?.Count ?? 0}) toplandı; ana konu ve tez sentezi başladı.",
                    ct: CancellationToken.None);
            }

            await context.Publish(new PipelineProgressEvent
            {
                ContentRequestId = request.Id,
                VideoId = Guid.Empty,
                EgitimId = message.EgitimId,
                Asama = "KonuAnalizi",
                Durum = "Isleniyor",
                Yuzde = 64,
                Mesaj = "Tüm kaynak kartları hazır. AI ana fikir ve konu haritasını sentezliyor..."
            }, linkedCts.Token);

            // 3. [YAZAR-TEZİ VE KURGU DİREKTİFİ] enjeksiyonu ile AI Analizi (Reduce)
            var authorThesisPromptInput = BuildAuthorThesisDirective(request.Konu, request.PlanlamaBrifi, request.EkTonTalimati, request.HedefKitle);
            var analizJsonStr = await _synthesisProvider.AnalyzeTopicAsync(authorThesisPromptInput, combinedSources, linkedCts.Token);
            var analizData = LlmJson.Deserialize<JsonElement>(analizJsonStr);
            if (analizData.ValueKind != JsonValueKind.Object)
            {
                throw new InvalidOperationException("Yapay zeka geçerli bir JSON objesi döndürmedi.");
            }

            // 4. Veritabanına kaydet
            konuAnalizi.AnaFikir = ReadString(analizData, "AnaFikir");
            konuAnalizi.OnerilenVideoSayisi = ReadInt(analizData, "OnerilenVideoSayisi", 1);
            konuAnalizi.OneriSuresiDk = ReadInt(analizData, "OneriSuresiDk", 10);
            konuAnalizi.OneriGerekcesi = ReadString(analizData, "OneriGerekcesi");

            konuAnalizi.BeklenenKonularJson = analizData.TryGetProperty("BeklenenKonular", out var beklenen) ? beklenen.ToString() : "[]";
            konuAnalizi.KonuHaritasiJson = analizData.TryGetProperty("KonuHaritasi", out var harita) ? harita.ToString() : "[]";
            konuAnalizi.KaynaktaOlmayanlarJson = analizData.TryGetProperty("KaynaktaOlmayanlar", out var olmayan) ? olmayan.ToString() : "[]";

            konuAnalizi.Durum = AnalizDurumu.Tamamlandi;
            konuAnalizi.LlmModel = _synthesisProvider.ActiveModelName;

            await _dbContext.SaveChangesAsync(context.CancellationToken);

            // 5. Tamamlandı Sinyali
            if (_progressTracker != null)
            {
                await _progressTracker.UpdateAsync(
                    request.Id,
                    s =>
                    {
                        s.StageKey = "KonuAnalizi";
                        s.StageLabel = "Konu ve Yazar Tezi Sentezi";
                        s.Status = "Isleniyor";
                        s.OverallPercent = 72;
                        s.Message = "Konu analizi tamamlandı; seri haritası planlamasına geçiliyor...";
                    },
                    logLevel: "success",
                    logMessage: "Konu ve kaynak kapsam analizi tamamlandı; seri planı başlatılıyor.",
                    ct: context.CancellationToken);
            }

            await context.Publish(new PipelineProgressEvent
            {
                ContentRequestId = request.Id,
                VideoId = Guid.Empty,
                EgitimId = message.EgitimId,
                Asama = "KonuAnalizi",
                Durum = "Tamamlandi",
                Yuzde = 72,
                Mesaj = "Konu analizi tamamlandı; seri haritası planlamasına geçiliyor..."
            }, context.CancellationToken);

            await context.Publish(new TopicAnalysisCompletedEvent
            {
                ContentRequestId = request.Id,
                EgitimId = request.EgitimId,
                KonuAnaliziId = konuAnalizi.Id
            }, context.CancellationToken);
        }
        catch (OperationCanceledException) when (!context.CancellationToken.IsCancellationRequested)
        {
            _logger.LogInformation("TopicAnalysisConsumer kullanıcı tarafından duraklatıldı (RequestId: {RequestId}).", request.Id);

            if (_progressTracker != null)
            {
                await _progressTracker.RecordPausedAsync(
                    request.Id,
                    "İşlem kullanıcı tarafından güvenle duraklatıldı. Tamamlanan kaynaklar önbellekte korundu.",
                    CancellationToken.None);
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "TopicAnalysisConsumer hata fırlattı: {Message}", ex.Message);

            if (_progressTracker != null)
            {
                await _progressTracker.RecordErrorAsync(request.Id, "KonuAnalizi", ex.Message, CancellationToken.None);
            }

            await ConsumerFailureGuard.TryPersistFailureStateAsync(_dbContext, _logger, async (db, ct) =>
            {
                var konuAnalizi = await db.KonuAnalizleri.FirstOrDefaultAsync(x => x.ContentRequestId == request.Id, ct);
                if (konuAnalizi != null)
                {
                    konuAnalizi.Durum = AnalizDurumu.Hata;
                }
            });

            await ConsumerFailureGuard.TryRunAsync(_logger, "LogFunctionError",
                () => _logService.LogFunctionErrorAsync(nameof(TopicAnalysisConsumer), ex, message));

            await ConsumerFailureGuard.TryRunAsync(_logger, "Publish ContentErrorEvent",
                () => context.Publish(new ContentErrorEvent
                {
                    ContentRequestId = request.Id,
                    EgitimId = request.EgitimId,
                    HataMesaji = ex.Message
                }, System.Threading.CancellationToken.None));
        }
    }

    private static string BuildAuthorThesisDirective(string? konu, string? planlamaBrifi, string? ekTonTalimati, string? hedefKitle)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"[YAZAR-TEZİ VE KURGU DİREKTİFİ]: {(string.IsNullOrWhiteSpace(konu) ? "Genel Eğitim İçeriği" : konu.Trim())}");
        if (!string.IsNullOrWhiteSpace(planlamaBrifi))
        {
            sb.AppendLine("[KULLANICI ARAŞTIRMA VE PLANLAMA BRİFİ — EKSENLER, AĞIRLIKLAR VE KARŞILAŞTIRMA KURGUSU]:");
            sb.AppendLine(planlamaBrifi.Trim());
            sb.AppendLine("(NOT: Yukarıdaki brifteki tüm içerik, eksen, ağırlık ve karşılaştırma kurallarına %100 uy; ancak yanıt formatı kesinlikle sistem şemasındaki saf JSON olmalıdır.)");
        }
        if (!string.IsNullOrWhiteSpace(ekTonTalimati))
        {
            sb.AppendLine($"[EK TON, ÜSLUP VE PERSPEKTİF TALİMATI]: {ekTonTalimati.Trim()}");
        }
        if (!string.IsNullOrWhiteSpace(hedefKitle))
        {
            sb.AppendLine($"[HEDEF KİTLE]: {hedefKitle.Trim()}");
        }
        sb.AppendLine("KRİTİK KURAL: Yazarın yukarıdaki özgün tezini ve kurgusunu kaynaklarda birebir geçmese dahi ASLA 'kaynakta yok' diyerek çöpe atma; ana fikrin omurgası yap ve kaynakta doğrudan ampirik karşılığı bulunmayan özgün yazar başlıklarını 'KaynaktaOlmayanlar' altında 'Yazar Tezi Olarak İşlenecek: ...' biçiminde işaretleyerek koru!");
        return sb.ToString().Trim();
    }

    private static string FormatStructuredSourceCards(IReadOnlyList<CourseSourceCardDto> cards)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"Toplam Eğitim Kaynak Sayısı: {cards.Count}");
        int idx = 1;
        foreach (var card in cards)
        {
            sb.AppendLine($"[KAYNAK KARTI #{idx}] KaynakId={card.KaynakId} | Tür={card.KaynakTuru} | Başlık=\"{card.Baslik}\" | Dil={card.Dil} | Mod={card.KullanimTuru} | TahminiSüre=~{card.TahminiToplamSureDk}dk");
            if (card.Konular != null && card.Konular.Count > 0)
            {
                sb.AppendLine($"  Konular: {string.Join(" | ", card.Konular)}");
            }
            if (!string.IsNullOrWhiteSpace(card.OzetBilgi))
            {
                sb.AppendLine($"  Özet & Düşünürler: {card.OzetBilgi}");
            }
            idx++;
        }
        return sb.ToString();
    }

    private static int ReadInt(JsonElement obj, string name, int fallback)
    {
        if (!obj.TryGetProperty(name, out var v)) return fallback;
        return v.ValueKind switch
        {
            JsonValueKind.Number when v.TryGetInt32(out var i) => i,
            JsonValueKind.Number when v.TryGetDouble(out var d) => (int)Math.Round(d),
            JsonValueKind.String when int.TryParse(v.GetString(), out var s) => s,
            _ => fallback
        };
    }

    private static string ReadString(JsonElement obj, string name)
    {
        if (!obj.TryGetProperty(name, out var v)) return string.Empty;
        return v.ValueKind == JsonValueKind.String ? v.GetString() ?? string.Empty : v.ToString();
    }
}
