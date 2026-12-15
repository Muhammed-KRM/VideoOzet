using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using AutoMapper;
using MassTransit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using VideoOzet.Business.DTOs;
using VideoOzet.Business.DTOs.Video;
using VideoOzet.Business.Events;
using VideoOzet.Business.Exceptions;
using VideoOzet.Business.Infrastructure.Media;
using VideoOzet.Business.Interfaces;
using VideoOzet.Data.Context;
using VideoOzet.Data.Entities;
using VideoOzet.Data.Enums;
using VideoOzet.Data.Repositories;

namespace VideoOzet.Business.Services;

public class VideoManager : IVideoService
{
    private readonly AppDbContext _dbContext;
    private readonly IRepository<Video> _videoRepository;
    private readonly IRepository<Egitim> _egitimRepository;
    private readonly IRepository<VideoTranscript> _transcriptRepository;
    private readonly IFileStorageService _fileStorageService;
    private readonly IPublishEndpoint _publishEndpoint;
    private readonly IMapper _mapper;
    private readonly ILogger<VideoManager> _logger;
    private readonly ICacheService? _cacheService;
    private readonly IPipelineStateTracker? _stateTracker;
    private readonly IRemoteMediaService? _remoteMediaService;

    public VideoManager(
        IRepository<Video> videoRepository,
        IRepository<Egitim> egitimRepository,
        IRepository<VideoTranscript> transcriptRepository,
        IFileStorageService fileStorageService,
        IPublishEndpoint publishEndpoint,
        IMapper mapper,
        ILogger<VideoManager> logger,
        ICacheService? cacheService = null,
        IPipelineStateTracker? stateTracker = null,
        IRemoteMediaService? remoteMediaService = null)
        : this(null!, videoRepository, egitimRepository, transcriptRepository, fileStorageService, publishEndpoint, mapper, logger, cacheService, stateTracker, remoteMediaService)
    {
    }

    public VideoManager(
        AppDbContext dbContext,
        IRepository<Video> videoRepository,
        IRepository<Egitim> egitimRepository,
        IRepository<VideoTranscript> transcriptRepository,
        IFileStorageService fileStorageService,
        IPublishEndpoint publishEndpoint,
        IMapper mapper,
        ILogger<VideoManager> logger,
        ICacheService? cacheService = null,
        IPipelineStateTracker? stateTracker = null,
        IRemoteMediaService? remoteMediaService = null)
    {
        _dbContext = dbContext;
        _videoRepository = videoRepository;
        _egitimRepository = egitimRepository;
        _transcriptRepository = transcriptRepository;
        _fileStorageService = fileStorageService;
        _publishEndpoint = publishEndpoint;
        _mapper = mapper;
        _logger = logger;
        _cacheService = cacheService;
        _stateTracker = stateTracker;
        _remoteMediaService = remoteMediaService;
    }

    public async Task<VideoListDto> UploadVideoAsync(VideoUploadDto dto)
    {
        var egitim = await _egitimRepository.GetByIdAsync(dto.EgitimId);
        if (egitim == null)
            throw new NotFoundException("Egitim", dto.EgitimId);

        // Upload to MinIO
        var fileExtension = System.IO.Path.GetExtension(dto.FileName);
        var minioFileName = $"{Guid.NewGuid()}{fileExtension}";
        
        var uploadedFilePath = await _fileStorageService.UploadFileAsync(dto.FileStream, minioFileName, dto.ContentType);

        // Save to Database
        var video = new Video
        {
            EgitimId = dto.EgitimId,
            Baslik = dto.FileName,
            DosyaYolu = uploadedFilePath,
            IslemDurumu = VideoIslemDurumu.Bekliyor,
            KullanimTuru = dto.KullanimTuru,
            IndekslemeTuru = dto.IndekslemeTuru
        };

        await _videoRepository.AddAsync(video);
        
        egitim.ToplamVideoSayisi += 1;
        _egitimRepository.Update(egitim);
        
        await _videoRepository.SaveChangesAsync();

        _logger.LogInformation("Video {VideoId} uploaded and saved to DB.", video.Id);

        if (_stateTracker != null)
        {
            await _stateTracker.RecordQueuedAsync(video.Id, video.EgitimId, "Bekliyor", "Kuyruğa alındı, ses ayrıştırma ve STT sırası bekleniyor...");
        }

        // Publish Event to RabbitMQ
        await _publishEndpoint.Publish(new VideoUploadedEvent
        {
            VideoId = video.Id,
            EgitimId = video.EgitimId,
            DosyaYolu = video.DosyaYolu,
            UploadedAt = DateTime.UtcNow
        });

        _logger.LogInformation("VideoUploadedEvent published for video {VideoId}.", video.Id);

        return _mapper.Map<VideoListDto>(video);
    }

    public async Task<IEnumerable<VideoListDto>> GetVideosByEgitimIdAsync(Guid egitimId)
    {
        var egitim = await _egitimRepository.GetByIdAsync(egitimId);
        if (egitim == null)
            throw new NotFoundException("Egitim", egitimId);

        IEnumerable<Video> videolar;
        if (_dbContext != null)
        {
            videolar = await _dbContext.Videolar
                .AsNoTracking()
                .Include(v => v.Summary)
                .Include(v => v.Transcript)
                .Where(v => v.EgitimId == egitimId)
                .OrderBy(v => v.OlusturmaTarihi)
                .ToListAsync();
        }
        else
        {
            videolar = await _videoRepository.FindAsync(v => v.EgitimId == egitimId);
        }

        var dtos = _mapper.Map<List<VideoListDto>>(videolar);
        if (_stateTracker != null)
        {
            foreach (var dto in dtos)
            {
                var health = await _stateTracker.EvaluateItemHealthAsync(dto.Id, "video", dto.IslemDurumu, dto.OlusturmaTarihi);
                dto.SonAsama = health.SonAsama;
                dto.Mesaj = health.Mesaj;
                dto.HataMesaji = health.HataMesaji;
                dto.Yuzde = health.Yuzde;
                dto.MevcutAdim = health.MevcutAdim;
                dto.ToplamAdim = health.ToplamAdim;
                dto.TakiliMi = health.TakiliMi;
                dto.TakilmaNedeni = health.TakilmaNedeni;
                dto.SonGuncellemeTarihi = health.UpdatedAtUtc;
            }
        }

        return dtos;
    }

    public async Task DeleteVideoAsync(Guid id)
    {
        var video = await _videoRepository.GetByIdAsync(id);
        if (video == null)
            throw new NotFoundException("Video", id);

        bool isVideoFileShared = false;
        if (_dbContext != null && _dbContext.Videolar != null && !string.IsNullOrWhiteSpace(video.DosyaYolu))
        {
            isVideoFileShared = await _dbContext.Videolar.AnyAsync(v => v.Id != id && v.DosyaYolu == video.DosyaYolu);
        }

        if (!isVideoFileShared && !string.IsNullOrWhiteSpace(video.DosyaYolu))
        {
            await _fileStorageService.DeleteFileAsync(video.DosyaYolu);
        }

        if (_dbContext != null && _dbContext.Videolar != null && !string.IsNullOrWhiteSpace(video.SesYolu))
        {
            var isAudioShared = await _dbContext.Videolar.AnyAsync(v => v.Id != id && v.SesYolu == video.SesYolu);
            if (!isAudioShared)
            {
                try { await _fileStorageService.DeleteFileAsync(video.SesYolu); } catch { }
            }
        }

        var egitim = await _egitimRepository.GetByIdAsync(video.EgitimId);
        if (egitim != null && egitim.ToplamVideoSayisi > 0)
        {
            egitim.ToplamVideoSayisi -= 1;
            if (video.IslemDurumu == VideoIslemDurumu.Tamamlandi && egitim.IslenmiVideoSayisi > 0)
                egitim.IslenmiVideoSayisi -= 1;
                
            _egitimRepository.Update(egitim);
        }

        if (_dbContext != null)
        {
            var orphanChunks = await _dbContext.VideoChunkDocuments
                .Where(c => c.VideoId == id)
                .ToListAsync();
            if (orphanChunks.Count > 0)
                _contextRemoveChunks(orphanChunks);

            var orphanTopics = await _dbContext.KaynakKonuCikarimlari
                .Where(k => k.KaynakId == id)
                .ToListAsync();
            if (orphanTopics.Count > 0)
                _dbContext.KaynakKonuCikarimlari.RemoveRange(orphanTopics);
        }

        _videoRepository.Delete(video);
        await _videoRepository.SaveChangesAsync();

        if (_stateTracker != null)
        {
            await _stateTracker.ClearStateAsync(id);
        }

        _logger.LogInformation("Video {VideoId} deleted.", id);
    }

    private void _contextRemoveChunks(List<VideoChunkDocument> chunks)
    {
        _dbContext.VideoChunkDocuments.RemoveRange(chunks);
    }

    public async Task RetryVideoAsync(Guid id)
    {
        var video = await _videoRepository.GetByIdAsync(id);
        if (video == null)
            throw new NotFoundException("Video", id);

        if (_cacheService != null)
        {
            await _cacheService.RemoveAsync($"lock:stt:{id}");
            await _cacheService.RemoveAsync($"lock:download:{id}");
        }

        VideoSummary? summary = null;
        if (_dbContext != null)
        {
            summary = await _dbContext.VideoSummaries.FirstOrDefaultAsync(s => s.VideoId == id);
        }

        if (summary != null && !string.IsNullOrWhiteSpace(summary.OzetMetni))
        {
            video.IslemDurumu = VideoIslemDurumu.OzetlemeTamamlandi;
            _videoRepository.Update(video);
            await _videoRepository.SaveChangesAsync();

            if (_stateTracker != null)
            {
                await _stateTracker.RecordQueuedAsync(video.Id, video.EgitimId, "Indeksleme", "Özet hazır, vektör indeksleme kuyruğuna alındı...");
            }

            await _publishEndpoint.Publish(new SummaryReadyEvent
            {
                VideoId = video.Id,
                EgitimId = video.EgitimId,
                SummaryId = summary.Id
            });

            _logger.LogInformation("Retry triggered from Index stage (Summary exists) for Video {VideoId}", video.Id);
            return;
        }

        var transcripts = await _transcriptRepository.FindAsync(t => t.VideoId == id);
        var transcript = Enumerable.FirstOrDefault(transcripts);

        if (transcript != null && !string.IsNullOrWhiteSpace(transcript.HamMetin))
        {
            if (video.IndekslemeTuru == IndekslemeTuru.HamKaynak)
            {
                video.IslemDurumu = VideoIslemDurumu.IndekslemeBasladi;
                _videoRepository.Update(video);
                await _videoRepository.SaveChangesAsync();

                if (_stateTracker != null)
                {
                    await _stateTracker.RecordQueuedAsync(video.Id, video.EgitimId, "Indeksleme", "Ham transkript hazır, doğrudan vektör indeksleme kuyruğuna alındı...");
                }

                await _publishEndpoint.Publish(new SummaryReadyEvent
                {
                    VideoId = video.Id,
                    EgitimId = video.EgitimId,
                    SummaryId = Guid.Empty
                });

                _logger.LogInformation("Retry triggered directly to Index stage (HamKaynak) for Video {VideoId}", video.Id);
                return;
            }

            video.IslemDurumu = VideoIslemDurumu.SttTamamlandi;
            _videoRepository.Update(video);
            await _videoRepository.SaveChangesAsync();

            if (_stateTracker != null)
            {
                await _stateTracker.RecordQueuedAsync(video.Id, video.EgitimId, "Ozetleme", "Transkript hazır, özetleme kuyruğuna alındı...");
            }

            await _publishEndpoint.Publish(new TranscriptReadyEvent
            {
                VideoId = video.Id,
                EgitimId = video.EgitimId,
                TranscriptId = transcript.Id
            });

            _logger.LogInformation("Retry triggered from Summarize stage (Transcript exists) for Video {VideoId}", video.Id);
        }
        else if (string.IsNullOrWhiteSpace(video.DosyaYolu) && !string.IsNullOrWhiteSpace(video.KaynakUrl))
        {
            video.IslemDurumu = VideoIslemDurumu.Indiriliyor;
            _videoRepository.Update(video);
            await _videoRepository.SaveChangesAsync();

            if (_stateTracker != null)
            {
                await _stateTracker.RecordQueuedAsync(video.Id, video.EgitimId, "Uzaktan İndirme", "Yeniden başlatıldı, uzaktan medya kuyruğuna alındı...");
            }

            await _publishEndpoint.Publish(new RemoteVideoRequestedEvent
            {
                VideoId = video.Id,
                EgitimId = video.EgitimId,
                KaynakUrl = video.KaynakUrl,
                KaynakPlatform = video.KaynakPlatform,
                AlimModu = video.AlimModu,
                TercihEdilenDil = "tr"
            });

            _logger.LogInformation("Retry triggered from remote download for Video {VideoId}", video.Id);
        }
        else
        {
            video.IslemDurumu = VideoIslemDurumu.Bekliyor;
            _videoRepository.Update(video);
            await _videoRepository.SaveChangesAsync();

            if (_stateTracker != null)
            {
                await _stateTracker.RecordQueuedAsync(video.Id, video.EgitimId, "Bekliyor", "Yeniden başlatıldı, STT kuyruğuna alındı...");
            }

            await _publishEndpoint.Publish(new VideoUploadedEvent
            {
                VideoId = video.Id,
                EgitimId = video.EgitimId,
                DosyaYolu = video.DosyaYolu,
                UploadedAt = DateTime.UtcNow
            });

            _logger.LogInformation("Retry triggered from beginning for Video {VideoId}", video.Id);
        }
    }

    public async Task ResetQueueForEgitimAsync(Guid egitimId)
    {
        var videos = await _videoRepository.FindAsync(v => v.EgitimId == egitimId && v.IslemDurumu != VideoIslemDurumu.Tamamlandi);
        foreach (var video in videos)
        {
            await RetryVideoAsync(video.Id);
        }
    }

    public async Task<int> ReindexAllByEgitimIdAsync(Guid egitimId)
    {
        if (_dbContext == null)
        {
            var videos = (await _videoRepository.FindAsync(v => v.EgitimId == egitimId)).ToList();
            int fallbackCount = 0;
            foreach (var v in videos)
            {
                var tr = (await _transcriptRepository.FindAsync(t => t.VideoId == v.Id)).FirstOrDefault();
                if (tr != null && !string.IsNullOrWhiteSpace(tr.HamMetin))
                {
                    await RetryVideoAsync(v.Id);
                    fallbackCount++;
                }
            }
            return fallbackCount;
        }

        var list = await _dbContext.Videolar
            .Include(v => v.Transcript)
            .Include(v => v.Summary)
            .Where(v => v.EgitimId == egitimId)
            .ToListAsync();

        int queuedCount = 0;
        var summaryEvents = new List<SummaryReadyEvent>();
        var transcriptEvents = new List<TranscriptReadyEvent>();

        foreach (var video in list)
        {
            if (video.Transcript == null || string.IsNullOrWhiteSpace(video.Transcript.HamMetin))
                continue;

            if (video.Summary != null || video.IndekslemeTuru == IndekslemeTuru.HamKaynak)
            {
                video.IslemDurumu = VideoIslemDurumu.IndekslemeBasladi;
                summaryEvents.Add(new SummaryReadyEvent
                {
                    VideoId = video.Id,
                    EgitimId = egitimId,
                    SummaryId = video.Summary?.Id ?? Guid.Empty
                });
                queuedCount++;
            }
            else
            {
                video.IslemDurumu = VideoIslemDurumu.OzetlemeBasladi;
                transcriptEvents.Add(new TranscriptReadyEvent
                {
                    VideoId = video.Id,
                    EgitimId = egitimId,
                    TranscriptId = video.Transcript.Id
                });
                queuedCount++;
            }
        }

        if (queuedCount == 0)
            return 0;

        await _dbContext.SaveChangesAsync();

        foreach (var evt in summaryEvents)
        {
            if (_stateTracker != null)
            {
                await _stateTracker.RecordQueuedAsync(evt.VideoId, egitimId, "Indeksleme", "Transkript zaman damgalarıyla yeniden indekslenmek üzere sıraya alındı...");
            }
            await _publishEndpoint.Publish(evt);
        }

        foreach (var evt in transcriptEvents)
        {
            if (_stateTracker != null)
            {
                await _stateTracker.RecordQueuedAsync(evt.VideoId, egitimId, "Ozetleme", "Özet ve yeniden indeksleme için sıraya alındı...");
            }
            await _publishEndpoint.Publish(evt);
        }

        _logger.LogInformation("Eğitim {EgitimId} için {Count} video yeniden indekslenmek üzere sıraya alındı.", egitimId, queuedCount);
        return queuedCount;
    }

    public async Task<TranslateSingleResultDto> QueueTranslationAsync(Guid id, bool force = false)
    {
        if (_dbContext == null || _dbContext.Videolar == null)
            throw new InvalidOperationException("Veritabanı bağlamı kullanılamıyor.");

        var video = await _dbContext.Videolar
            .Include(v => v.Transcript)
            .Include(v => v.Summary)
            .FirstOrDefaultAsync(v => v.Id == id);

        if (video == null)
            throw new NotFoundException("Video", id);

        if (video.Transcript == null || string.IsNullOrWhiteSpace(video.Transcript.HamMetin))
            throw new BusinessException("Video için çevrilecek transkript henüz hazır değil.");

        var lang = Infrastructure.AI.GeminiSummarizer.DetectLanguageReliably(
            video.Transcript.HamMetin,
            null,
            video.Summary?.OrijinalDil ?? video.Transcript.Dil);

        if (lang.Equals("tr", StringComparison.OrdinalIgnoreCase))
            return new TranslateSingleResultDto(false, "video", video.Id, "Bu video zaten Türkçe.");

        if (!force && !string.IsNullOrWhiteSpace(video.Summary?.CevrilmisOzetMetni))
            return new TranslateSingleResultDto(false, "video", video.Id, "Bu videonun Türkçe çevirisi zaten hazır.");

        if (_stateTracker != null)
        {
            await _stateTracker.RecordProgressAsync(new PipelineProgressEvent
            {
                VideoId = video.Id,
                EgitimId = video.EgitimId,
                Asama = "Ceviri",
                Durum = "Bekliyor",
                Mesaj = "Transkript Türkçe çeviri sırasına alındı...",
                Yuzde = 0
            });
        }

        await _publishEndpoint.Publish(new TranslateSourceRequestedEvent
        {
            EgitimId = video.EgitimId,
            KaynakId = video.Id,
            KaynakTipi = "video",
            ForceRetranslate = force
        });

        return new TranslateSingleResultDto(true, "video", video.Id, "Video transkripti Türkçe çeviri kuyruğuna alındı (orijinal RAG indeksi korunur).");
    }

    public async Task<int> QueueAllTranslationsByEgitimIdAsync(Guid egitimId, bool force = false)
    {
        if (_dbContext == null || _dbContext.Videolar == null)
            return 0;

        var videos = await _dbContext.Videolar
            .AsNoTracking()
            .Include(v => v.Transcript)
            .Include(v => v.Summary)
            .Where(v => v.EgitimId == egitimId && v.IslemDurumu == VideoIslemDurumu.Tamamlandi)
            .ToListAsync();

        int queued = 0;
        foreach (var video in videos)
        {
            if (video.Transcript == null || string.IsNullOrWhiteSpace(video.Transcript.HamMetin))
                continue;

            var lang = Infrastructure.AI.GeminiSummarizer.DetectLanguageReliably(
                video.Transcript.HamMetin,
                null,
                video.Summary?.OrijinalDil ?? video.Transcript.Dil);

            if (lang.Equals("tr", StringComparison.OrdinalIgnoreCase))
                continue;

            if (!force && !string.IsNullOrWhiteSpace(video.Summary?.CevrilmisOzetMetni))
                continue;

            await _publishEndpoint.Publish(new TranslateSourceRequestedEvent
            {
                EgitimId = egitimId,
                KaynakId = video.Id,
                KaynakTipi = "video",
                ForceRetranslate = force
            });
            queued++;
        }

        _logger.LogInformation("Eğitim {EgitimId} için {Count} yabancı video çeviri kuyruğuna alındı.", egitimId, queued);
        return queued;
    }

    public async Task UpdateKullanimTuruAsync(Guid id, KaynakKullanimTuru kullanimTuru)
    {
        var video = await _videoRepository.GetByIdAsync(id);
        if (video == null)
            throw new NotFoundException("Video", id);

        video.KullanimTuru = kullanimTuru;
        _videoRepository.Update(video);

        if (_dbContext != null && _dbContext.VideoChunkDocuments != null)
        {
            var chunks = await _dbContext.VideoChunkDocuments
                .Where(c => c.VideoId == id)
                .ToListAsync();

            foreach (var chunk in chunks)
            {
                chunk.KullanimTuru = kullanimTuru;
                if (!string.IsNullOrEmpty(chunk.Text) && chunk.Text.Contains("| Mod:", StringComparison.OrdinalIgnoreCase))
                {
                    chunk.Text = System.Text.RegularExpressions.Regex.Replace(
                        chunk.Text,
                        @"\s*\|\s*Mod:\s*[^\]\r\n]+(?=\])",
                        string.Empty,
                        System.Text.RegularExpressions.RegexOptions.IgnoreCase);
                }
            }

            if (chunks.Count > 0)
            {
                await _dbContext.SaveChangesAsync();
            }
        }

        await _videoRepository.SaveChangesAsync();
        _logger.LogInformation("Video {VideoId} kullanım türü ve ilişkili chunk kayıtları güncellendi: {KullanimTuru}", id, kullanimTuru);
    }

    public async Task<KaynakIcerikDetayDto?> GetVideoIcerikDetayAsync(Guid id)
    {
        var video = await _dbContext.Videolar
            .Include(v => v.Transcript)
            .Include(v => v.Summary)
            .FirstOrDefaultAsync(v => v.Id == id);

        if (video == null) return null;

        var dto = new KaynakIcerikDetayDto
        {
            Id = video.Id,
            Tip = "video",
            Baslik = video.Baslik,
            KullanimTuru = video.KullanimTuru,
            OrijinalDil = video.Summary?.OrijinalDil ?? video.Transcript?.Dil ?? "tr",
            KelimeSayisi = video.Transcript?.KelimeSayisi ?? 0,
            SttModel = video.Transcript?.SttModel,
            LlmModel = video.Summary?.LlmModel,
            OlusturmaTarihi = video.OlusturmaTarihi,
            HamMetin = video.Transcript?.HamMetin ?? string.Empty,
            DamitilmisOzetMetni = string.IsNullOrWhiteSpace(video.Summary?.OzetMetni) ? null : video.Summary.OzetMetni,
            CevrilmisOzetMetni = video.Summary?.CevrilmisOzetMetni
        };

        if (video.Summary != null)
        {
            if (!string.IsNullOrWhiteSpace(video.Summary.KonuBasliklari))
            {
                try
                {
                    dto.KonuBasliklari = System.Text.Json.JsonSerializer.Deserialize<List<string>>(video.Summary.KonuBasliklari) ?? new();
                }
                catch { }
            }
            if (!string.IsNullOrWhiteSpace(video.Summary.KonuEtiketleri))
            {
                try
                {
                    dto.KonuEtiketleri = System.Text.Json.JsonSerializer.Deserialize<List<string>>(video.Summary.KonuEtiketleri) ?? new();
                }
                catch { }
            }
        }

        return dto;
    }

    public async Task<InspectRemoteUrlResponseDto> InspectRemoteUrlAsync(Guid egitimId, InspectRemoteUrlRequestDto request, CancellationToken ct = default)
    {
        var egitim = await _egitimRepository.GetByIdAsync(egitimId);
        if (egitim == null)
            throw new NotFoundException("Egitim", egitimId);

        if (_remoteMediaService == null)
            throw new BusinessException("Uzaktan medya servisi yapılandırılmamış.");

        var response = new InspectRemoteUrlResponseDto();
        var existingExternalIds = await GetExistingExternalIdsAsync(egitimId, ct);

        var lines = (request.Url ?? string.Empty)
            .Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
            .Select(l => l.Trim())
            .Where(l => !string.IsNullOrWhiteSpace(l))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        foreach (var url in lines)
        {
            try
            {
                var items = await _remoteMediaService.ExpandPlaylistOrManifestAsync(url, request.BearerToken, ct);
                foreach (var item in items)
                {
                    var normalizedId = NormalizeDisKaynakId(item.DisKaynakId, item.KaynakUrl, item.KaynakPlatform);
                    item.DisKaynakId = normalizedId;
                    item.ZatenEgitimdeVarMi = !string.IsNullOrWhiteSpace(normalizedId) && existingExternalIds.Contains(normalizedId);
                    response.Items.Add(item);
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "URL inceleme hatası: {Url}", url);
                response.Errors.Add($"{url}: {ex.Message}");
            }
        }

        return response;
    }

    public async Task<ImportRemoteVideosResponseDto> ImportRemoteVideosAsync(Guid egitimId, ImportRemoteVideosRequestDto request, CancellationToken ct = default)
    {
        var egitim = await _egitimRepository.GetByIdAsync(egitimId);
        if (egitim == null)
            throw new NotFoundException("Egitim", egitimId);

        var response = new ImportRemoteVideosResponseDto();
        if (request.Items == null || request.Items.Count == 0)
        {
            response.Mesaj = "İçe aktarılacak video seçilmedi.";
            return response;
        }

        var existingExternalIds = await GetExistingExternalIdsAsync(egitimId, ct);
        int nextSira = await GetNextVideoSiraAsync(egitimId, ct);

        var queuedEvents = new List<(Video Video, RemoteVideoRequestedEvent Event)>();
        var preferredLang = string.IsNullOrWhiteSpace(request.TercihEdilenDil) ? "tr" : request.TercihEdilenDil.Trim().ToLowerInvariant();

        foreach (var item in request.Items)
        {
            if (string.IsNullOrWhiteSpace(item.KaynakUrl))
            {
                response.Hatalar.Add("Boş kaynak URL'si atlandı.");
                continue;
            }

            var cleanUrl = item.KaynakUrl.Trim();
            if (cleanUrl.Length > 2000)
            {
                response.Hatalar.Add("Kaynak URL maksimum 2000 karakter sınırını aşıyor.");
                continue;
            }

            try
            {
                cleanUrl = YtDlpMediaService.ValidateHttpUrl(cleanUrl);
            }
            catch (BusinessException ex)
            {
                response.Hatalar.Add(ex.Message);
                continue;
            }

            var platform = item.KaynakPlatform;
            if (platform == KaynakPlatform.Yerel)
            {
                platform = YtDlpMediaService.IsYouTubeUrl(cleanUrl) ? KaynakPlatform.YouTube : KaynakPlatform.DirectUrl;
            }

            var disKaynakId = NormalizeDisKaynakId(item.DisKaynakId, cleanUrl, platform);

            if (!string.IsNullOrWhiteSpace(disKaynakId) && !existingExternalIds.Add(disKaynakId))
            {
                response.AtlananDuplicateIdler.Add(disKaynakId);
                continue;
            }

            var baslik = !string.IsNullOrWhiteSpace(item.Baslik)
                ? item.Baslik.Trim()
                : (!string.IsNullOrWhiteSpace(disKaynakId) ? disKaynakId : "Uzaktan Video");

            if (baslik.Length > 300)
                baslik = baslik[..300];

            var kanalAdi = TruncateNullable(item.KanalAdi, 300);
            var thumbnailUrl = TruncateNullable(item.ThumbnailUrl, 1000);

            var video = new Video
            {
                EgitimId = egitimId,
                Baslik = baslik,
                DosyaYolu = string.Empty,
                Sure = item.SureSaniye.HasValue && item.SureSaniye.Value > 0 ? TimeSpan.FromSeconds(item.SureSaniye.Value) : null,
                Sira = ++nextSira,
                DosyaBoyutu = 0,
                IslemDurumu = VideoIslemDurumu.Indiriliyor,
                KullanimTuru = request.KullanimTuru,
                IndekslemeTuru = request.IndekslemeTuru,
                KaynakPlatform = platform,
                KaynakUrl = cleanUrl,
                DisKaynakId = disKaynakId,
                KanalAdi = kanalAdi,
                ThumbnailUrl = thumbnailUrl,
                AlimModu = request.AlimModu
            };

            await _videoRepository.AddAsync(video);
            egitim.ToplamVideoSayisi += 1;

            queuedEvents.Add((video, new RemoteVideoRequestedEvent
            {
                VideoId = video.Id,
                EgitimId = egitimId,
                KaynakUrl = cleanUrl,
                KaynakPlatform = platform,
                AlimModu = request.AlimModu,
                TercihEdilenDil = preferredLang,
                AuthHeader = request.BearerToken,
                TranscriptUrl = item.TranscriptUrl
            }));
        }

        if (queuedEvents.Count > 0)
        {
            _egitimRepository.Update(egitim);
            await _videoRepository.SaveChangesAsync();

            foreach (var (video, evt) in queuedEvents)
            {
                if (_stateTracker != null)
                {
                    await _stateTracker.RecordQueuedAsync(video.Id, egitimId, "Uzaktan İndirme", "Kuyruğa alındı, uzaktan medya işleniyor...");
                }

                await _publishEndpoint.Publish(evt, ct);
                response.EklenenVideolar.Add(_mapper.Map<VideoListDto>(video));
            }
        }

        response.Mesaj = $"{response.EklenenVideolar.Count} video eklendi" +
                         (response.AtlananDuplicateIdler.Count > 0 ? $", {response.AtlananDuplicateIdler.Count} mükerrer video atlandı." : ".");

        return response;
    }

    private async Task<HashSet<string>> GetExistingExternalIdsAsync(Guid egitimId, CancellationToken ct)
    {
        IEnumerable<Video> existingVideos;
        if (_dbContext != null && _dbContext.Videolar != null)
        {
            existingVideos = await _dbContext.Videolar
                .AsNoTracking()
                .Where(v => v.EgitimId == egitimId && v.DisKaynakId != null)
                .ToListAsync(ct);
        }
        else
        {
            existingVideos = await _videoRepository.FindAsync(v => v.EgitimId == egitimId && v.DisKaynakId != null);
        }

        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var v in existingVideos)
        {
            if (!string.IsNullOrWhiteSpace(v.DisKaynakId))
                set.Add(v.DisKaynakId);
        }
        return set;
    }

    private async Task<int> GetNextVideoSiraAsync(Guid egitimId, CancellationToken ct)
    {
        if (_dbContext != null && _dbContext.Videolar != null)
        {
            var maxSira = await _dbContext.Videolar
                .Where(v => v.EgitimId == egitimId)
                .Select(v => (int?)v.Sira)
                .MaxAsync(ct);
            return maxSira ?? 0;
        }

        var existing = await _videoRepository.FindAsync(v => v.EgitimId == egitimId);
        return existing.Any() ? existing.Max(v => v.Sira) : 0;
    }

    private static string NormalizeDisKaynakId(string? disKaynakId, string url, KaynakPlatform platform)
    {
        string normalized;
        if (!string.IsNullOrWhiteSpace(disKaynakId))
        {
            normalized = disKaynakId.Trim();
        }
        else if (platform == KaynakPlatform.YouTube || YtDlpMediaService.IsYouTubeUrl(url))
        {
            var ytId = YtDlpMediaService.ExtractYouTubeVideoId(url);
            normalized = !string.IsNullOrWhiteSpace(ytId) ? ytId : url.Trim();
        }
        else
        {
            normalized = url.Trim();
        }

        if (normalized.Length > 200)
        {
            var hash = SHA256.HashData(Encoding.UTF8.GetBytes(normalized));
            return Convert.ToHexString(hash).ToLowerInvariant();
        }

        return normalized;
    }

    private static string? TruncateNullable(string? value, int maxLength)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var trimmed = value.Trim();
        return trimmed.Length <= maxLength ? trimmed : trimmed[..maxLength];
    }
}
