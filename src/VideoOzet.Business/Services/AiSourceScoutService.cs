using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using VideoOzet.Business.DTOs.Academic;
using VideoOzet.Business.DTOs.Video;
using VideoOzet.Business.DTOs.YouTube;
using VideoOzet.Business.Exceptions;
using VideoOzet.Business.Interfaces;

namespace VideoOzet.Business.Services;

public class AiSourceScoutService : IAiSourceScoutService
{
    private const string PerspectiveGeneral = "general_scientific";
    private const string PerspectiveIslamic = "islamic_thought";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    private static readonly Regex CodeFenceRegex = new(
        @"^```(?:json)?\s*|\s*```$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Multiline | RegexOptions.Compiled);

    private static readonly Regex SlugSanitizeRegex = new(
        @"[^a-z0-9\-]",
        RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private static readonly Regex IslamicKeywordRegex = new(
        @"\b(isl[aâ]m|kel[aâ]m|f[ıi]k[ıi]h|tefsir|hadis|tasavvuf|ahlak|nurs[iî]|gazz[aâ]l[iî]|gazali|m[aâ]t[uü]r[iî]d[iî]|maturidi|ibn\s*s[iî]n[aâ]|f[aâ]r[aâ]b[iî]|farabi|h[aâ]rizm[iî]|harizmi|miskeveyh|mevl[aâ]n[aâ]|mevlana|kindi|r[aâ]z[iî]|razi|taberi|kur'?an|sunnet|s[uü]nnet|hikmet|nefs|kalp|vicdan[ıi]n\s*din[iî]|risale|tevhid|ilahiyat|eşari|esari|muslim|qur'?an|sufism|ghazali|avicenna|farabi|maturidi|kalam|islamic)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private static readonly Regex ClassicalHintRegex = new(
        @"\b(ibn\s*s[iî]n[aâ]|avicenna|gazz[aâ]l[iî]|gazali|ghazali|m[aâ]t[uü]r[iî]d[iî]|maturidi|f[aâ]r[aâ]b[iî]|farabi|h[aâ]rizm[iî]|harizmi|miskeveyh|mevl[aâ]n[aâ]|r[aâ]z[iî]|kindi|aristoteles|aristotle|platon|plato|spinoza|kant|descartes|ep[iİ]kuros|epicurus|stoac|stoic|hume|locke|aquinas|ibn\s*r[uü]şd|averroes|ibn\s*haldun|antik|orta\s*çağ|klasik)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private static readonly Regex NearModernHintRegex = new(
        @"\b(said\s*nurs[iî]|bedi[uü]zzaman|nurettin\s*top[cç]u|aliya\s*izzetbegovi[cç]|izzetbegovi[cç]|mehmet\s*akif|elmal[ıi]l[ıi]|hilmi\s*ziya|[uü]lken|william\s*james|freud|jung|bergson|nietzsche|husserl|heidegger|wittgenstein|fazlur\s*rahman|ikbal|iqbal|seyyid\s*kutub)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private static readonly Regex MusicNoiseRegex = new(
        @"\b(official\s*(music\s*)?video|official\s*audio|m[uü]zik|klibi|klip|[sş]ark[ıi]|akustik\s*cover|lyrics|m[uü]sl[uü]m\s*g[uü]rses)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private readonly ISynthesisProvider _synthesisProvider;
    private readonly IAcademicResearchService _academicService;
    private readonly IYouTubeSearchService _youtubeService;
    private readonly IVideoService _videoService;
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ILogger<AiSourceScoutService> _logger;

    public AiSourceScoutService(
        ISynthesisProvider synthesisProvider,
        IAcademicResearchService academicService,
        IYouTubeSearchService youtubeService,
        IVideoService videoService,
        IHttpClientFactory httpClientFactory,
        ILogger<AiSourceScoutService> logger)
    {
        _synthesisProvider = synthesisProvider;
        _academicService = academicService;
        _youtubeService = youtubeService;
        _videoService = videoService;
        _httpClientFactory = httpClientFactory;
        _logger = logger;
    }

    public async Task<SourceScoutResponseDto> ScoutSourcesAsync(
        SourceScoutRequestDto request,
        CancellationToken ct = default)
    {
        if (request == null || string.IsNullOrWhiteSpace(request.Topic))
            throw new BusinessException("Araştırma konusu boş olamaz.");

        var topic = request.Topic.Trim();
        var focusNote = string.IsNullOrWhiteSpace(request.FocusNote) ? null : request.FocusNote.Trim();
        int maxPerBucket = Math.Clamp(request.MaxItemsPerBucket, 6, 24);

        bool includeGeneral = request.IncludeGeneralScientific;
        bool includeIslamic = request.IncludeIslamicThought;
        if (!includeGeneral && !includeIslamic)
        {
            includeGeneral = true;
            includeIslamic = true;
        }

        bool includeArticles = request.IncludeArticles;
        bool includeVideos = request.IncludeVideos;
        if (!includeArticles && !includeVideos)
        {
            includeArticles = true;
            includeVideos = true;
        }

        bool includeTurkish = request.IncludeTurkish;
        bool includeForeign = request.IncludeForeign;
        if (!includeTurkish && !includeForeign)
        {
            includeTurkish = true;
            includeForeign = true;
        }

        var response = new SourceScoutResponseDto { Topic = topic };
        var warnings = new ConcurrentBag<string>();

        // 1A (Sorgu Planlayıcı + Araç Taraması) ve 1B (Bağımsız AI Literatür Haritası) paralel başlar.
        var track1ATask = RunToolDiscoveryTrackAsync(
            topic, focusNote, includeGeneral, includeIslamic, includeArticles, includeVideos, includeTurkish, includeForeign, warnings, ct);

        var track1BTask = RunIndependentAiScoutAsync(
            topic, focusNote, includeGeneral, includeIslamic, includeArticles, includeVideos, includeTurkish, includeForeign, warnings, ct);

        await Task.WhenAll(track1ATask, track1BTask);

        var (usedPlannerLlm, candidates) = track1ATask.Result;
        var (usedIndependentLlm, independentPlan) = track1BTask.Result;

        response.UsedLlmForPlanning = usedPlannerLlm;
        response.UsedLlmForIndependentScout = usedIndependentLlm;

        // 1B'den gelen ansiklopedi (TDV / SEP) ve kilit makale/video önerilerini gerçek araçlarla çöz ve havuza ekle.
        await ResolveAndMergeIndependentRecommendationsAsync(
            candidates,
            independentPlan,
            includeGeneral,
            includeIslamic,
            includeArticles,
            includeVideos,
            includeTurkish,
            includeForeign,
            warnings,
            ct);

        response.TotalToolCandidatesScanned = candidates.Count(c => !string.Equals(c.SourceProvider, "ai_reference", StringComparison.OrdinalIgnoreCase));

        // Küratör AI (Ayrı Üçüncü Aşama): Araç adayları + bağımsız literatür haritasını birlikte derler.
        var curatedOk = await CurateWithLlmAsync(
            topic,
            focusNote,
            candidates,
            independentPlan,
            maxPerBucket,
            includeGeneral,
            includeIslamic,
            includeArticles,
            includeVideos,
            includeTurkish,
            includeForeign,
            response,
            warnings,
            ct);

        response.UsedLlmForCuration = curatedOk;

        if (!curatedOk)
        {
            PopulateDeterministicCuration(
                topic,
                candidates,
                independentPlan,
                maxPerBucket,
                includeGeneral,
                includeIslamic,
                includeArticles,
                includeVideos,
                includeTurkish,
                includeForeign,
                response);
        }

        response.Warnings = warnings
            .Where(w => !string.IsNullOrWhiteSpace(w))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        return response;
    }

    public async Task<ScoutBulkImportOutcomeDto> ImportSelectedSourcesAsync(
        Guid egitimId,
        ScoutBulkImportRequestDto request,
        CancellationToken ct = default)
    {
        if (request == null)
            throw new BusinessException("İçe aktarma isteği boş olamaz.");

        int articleCount = request.Articles?.Count ?? 0;
        int webUrlCount = request.WebUrls?.Count(u => !string.IsNullOrWhiteSpace(u)) ?? 0;
        int videoCount = request.Videos?.Count ?? 0;

        if (articleCount + webUrlCount + videoCount == 0)
            throw new BusinessException("Eğitime eklemek için en az bir kaynak (makale veya video) seçmelisiniz.");

        var outcome = new ScoutBulkImportOutcomeDto();

        if (articleCount > 0)
        {
            try
            {
                var paperOutcome = await _academicService.ImportPapersAsync(egitimId, new AcademicImportRequestDto
                {
                    Items = request.Articles!,
                    KullanimTuru = request.KullanimTuru,
                    IndekslemeTuru = request.IndekslemeTuru
                }, ct);

                outcome.ImportedArticlesCount += paperOutcome.ImportedCount;
                outcome.FailedCount += paperOutcome.FailedCount;
                outcome.ImportedTitles.AddRange(paperOutcome.Imported.Select(x => x.Title));
                outcome.Errors.AddRange(paperOutcome.Errors);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex, "Seçili akademik makaleler toplu içe aktarılamadı.");
                outcome.FailedCount += articleCount;
                outcome.Errors.Add($"Akademik makale aktarımı: {ex.Message}");
            }
        }

        if (webUrlCount > 0)
        {
            try
            {
                var webOutcome = await _academicService.ImportWebArticlesOrDoisAsync(egitimId, new WebArticleImportRequestDto
                {
                    Urls = request.WebUrls!,
                    KullanimTuru = request.KullanimTuru,
                    IndekslemeTuru = request.IndekslemeTuru
                }, ct);

                outcome.ImportedArticlesCount += webOutcome.ImportedCount;
                outcome.FailedCount += webOutcome.FailedCount;
                outcome.ImportedTitles.AddRange(webOutcome.Imported.Select(x => x.Title));
                outcome.Errors.AddRange(webOutcome.Errors);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex, "Seçili web/ansiklopedi bağlantıları toplu içe aktarılamadı.");
                outcome.FailedCount += webUrlCount;
                outcome.Errors.Add($"Web makale aktarımı: {ex.Message}");
            }
        }

        if (videoCount > 0)
        {
            try
            {
                var videoOutcome = await _videoService.ImportRemoteVideosAsync(egitimId, new ImportRemoteVideosRequestDto
                {
                    Items = request.Videos!,
                    AlimModu = request.VideoAlimModu,
                    KullanimTuru = request.KullanimTuru,
                    IndekslemeTuru = request.IndekslemeTuru,
                    TercihEdilenDil = "tr"
                }, ct);

                outcome.ImportedVideosCount += videoOutcome.EklenenVideolar.Count;
                outcome.SkippedDuplicateVideosCount += videoOutcome.AtlananDuplicateIdler.Count;
                outcome.FailedCount += videoOutcome.Hatalar.Count;
                outcome.ImportedTitles.AddRange(videoOutcome.EklenenVideolar.Select(v => v.Baslik));
                outcome.Errors.AddRange(videoOutcome.Hatalar);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex, "Seçili YouTube videoları toplu içe aktarılamadı.");
                outcome.FailedCount += videoCount;
                outcome.Errors.Add($"Video aktarımı: {ex.Message}");
            }
        }

        return outcome;
    }

    private async Task<(bool UsedLlm, List<ScoutCandidate> Candidates)> RunToolDiscoveryTrackAsync(
        string topic,
        string? focusNote,
        bool includeGeneral,
        bool includeIslamic,
        bool includeArticles,
        bool includeVideos,
        bool includeTurkish,
        bool includeForeign,
        ConcurrentBag<string> warnings,
        CancellationToken ct)
    {
        var (usedPlannerLlm, plan) = await BuildSearchPlanAsync(topic, focusNote, warnings, ct);
        var tasksToRun = new List<Func<CancellationToken, Task>>();

        var articleBag = new ConcurrentBag<(string PerspectiveHint, string LangHint, AcademicSearchResultDto Item)>();
        var videoBag = new ConcurrentBag<(string PerspectiveHint, string LangHint, YouTubeSearchItemDto Item)>();

        if (includeArticles)
        {
            if (includeGeneral)
            {
                if (includeTurkish)
                {
                    foreach (var q in plan.ArticlesGeneralTr.Take(3))
                        tasksToRun.Add(c => SafeSearchAcademicAsync(q, "openalex", "tr", 12, PerspectiveGeneral, "tr", articleBag, c));
                    tasksToRun.Add(c => SafeSearchAcademicAsync(topic, "wikipedia", "tr", 4, PerspectiveGeneral, "tr", articleBag, c));
                }

                if (includeForeign)
                {
                    foreach (var q in plan.ArticlesGeneralEn.Take(3))
                        tasksToRun.Add(c => SafeSearchAcademicAsync(q, "openalex", "en", 12, PerspectiveGeneral, "en", articleBag, c));
                    var enTopic = string.IsNullOrWhiteSpace(plan.EnglishTopic) ? topic : plan.EnglishTopic;
                    tasksToRun.Add(c => SafeSearchAcademicAsync(enTopic, "arxiv", "en", 6, PerspectiveGeneral, "en", articleBag, c));
                    tasksToRun.Add(c => SafeSearchAcademicAsync(enTopic, "wikipedia", "en", 4, PerspectiveGeneral, "en", articleBag, c));
                }
            }

            if (includeIslamic)
            {
                if (includeTurkish)
                {
                    foreach (var q in plan.ArticlesIslamicTr.Take(3))
                        tasksToRun.Add(c => SafeSearchAcademicAsync(q, "openalex", "tr", 12, PerspectiveIslamic, "tr", articleBag, c));
                    tasksToRun.Add(c => SafeSearchAcademicAsync($"{topic} İslam", "wikipedia", "tr", 4, PerspectiveIslamic, "tr", articleBag, c));
                }

                if (includeForeign)
                {
                    foreach (var q in plan.ArticlesIslamicEn.Take(3))
                        tasksToRun.Add(c => SafeSearchAcademicAsync(q, "openalex", "en", 12, PerspectiveIslamic, "en", articleBag, c));
                }
            }
        }

        if (includeVideos)
        {
            if (includeGeneral)
            {
                if (includeTurkish)
                {
                    foreach (var q in plan.VideosGeneralTr.Take(3))
                        tasksToRun.Add(c => SafeSearchYouTubeAsync(q, 10, PerspectiveGeneral, "tr", videoBag, c));
                }

                if (includeForeign)
                {
                    foreach (var q in plan.VideosGeneralEn.Take(3))
                        tasksToRun.Add(c => SafeSearchYouTubeAsync(q, 10, PerspectiveGeneral, "en", videoBag, c));
                }
            }

            if (includeIslamic)
            {
                if (includeTurkish)
                {
                    foreach (var q in plan.VideosIslamicTr.Take(3))
                        tasksToRun.Add(c => SafeSearchYouTubeAsync(q, 10, PerspectiveIslamic, "tr", videoBag, c));
                }

                if (includeForeign)
                {
                    foreach (var q in plan.VideosIslamicEn.Take(3))
                        tasksToRun.Add(c => SafeSearchYouTubeAsync(q, 10, PerspectiveIslamic, "en", videoBag, c));
                }
            }
        }

        // Aynı anda en fazla 6 dış API/YouTube çağrısı çalıştır.
        using var throttle = new SemaphoreSlim(6);
        var runningTasks = tasksToRun.Select(async work =>
        {
            await throttle.WaitAsync(ct);
            try
            {
                await work(ct);
            }
            finally
            {
                throttle.Release();
            }
        });

        await Task.WhenAll(runningTasks);

        var candidates = new List<ScoutCandidate>();
        var seenArticleKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int articleSeq = 0;

        foreach (var entry in articleBag
            .OrderBy(e => e.PerspectiveHint, StringComparer.Ordinal)
            .ThenBy(e => e.LangHint, StringComparer.Ordinal)
            .ThenByDescending(e => e.Item.HasFullTextPdf)
            .ThenByDescending(e => e.Item.CitationCount ?? 0)
            .ThenBy(e => e.Item.Title, StringComparer.OrdinalIgnoreCase))
        {
            var key = BuildArticleDedupKey(entry.Item);
            if (!seenArticleKeys.Add(key))
                continue;

            articleSeq++;
            var refinedPerspective = RefinePerspectiveHint(entry.PerspectiveHint, entry.Item.Title, entry.Item.Abstract, entry.Item.Venue);
            candidates.Add(new ScoutCandidate
            {
                Id = $"A{articleSeq}",
                Format = "article",
                PerspectiveHint = refinedPerspective,
                EraHint = InferEra(entry.Item.Title, entry.Item.Abstract, entry.Item.Year),
                Language = string.IsNullOrWhiteSpace(entry.Item.Language) ? entry.LangHint : entry.Item.Language.ToLowerInvariant(),
                Title = entry.Item.Title,
                AuthorsOrChannel = entry.Item.Authors.Count > 0 ? string.Join(", ", entry.Item.Authors) : (entry.Item.Venue ?? "Akademik Yazar"),
                Year = entry.Item.Year,
                YearOrDuration = entry.Item.Year?.ToString(CultureInfo.InvariantCulture),
                VenueOrPlatform = entry.Item.Venue ?? MapProviderLabel(entry.Item.Source),
                CitationOrViewCount = entry.Item.CitationCount,
                Url = entry.Item.LandingPageUrl ?? entry.Item.PdfUrl,
                PdfUrl = entry.Item.PdfUrl,
                Doi = entry.Item.Doi,
                SourceProvider = entry.Item.Source,
                HasFullTextPdf = entry.Item.HasFullTextPdf || !string.IsNullOrWhiteSpace(entry.Item.PdfUrl),
                IsImportable = !string.IsNullOrWhiteSpace(entry.Item.PdfUrl) ||
                               !string.IsNullOrWhiteSpace(entry.Item.LandingPageUrl) ||
                               (!string.IsNullOrWhiteSpace(entry.Item.Abstract) && entry.Item.Abstract.Length >= 80),
                DiscoveryOrigin = "tool_search",
                TopicMatchScore = ComputeTopicMatchScore(topic, plan.EnglishTopic, entry.Item.Title, entry.Item.Abstract),
                AbstractOrSnippet = TrimSnippet(entry.Item.Abstract, 420),
                FullAbstract = entry.Item.Abstract
            });
        }

        var seenVideoIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int videoSeq = 0;

        foreach (var entry in videoBag
            .OrderBy(e => e.PerspectiveHint, StringComparer.Ordinal)
            .ThenBy(e => e.LangHint, StringComparer.Ordinal)
            .ThenByDescending(e => e.Item.GoruntulenmeSayisi ?? 0)
            .ThenBy(e => e.Item.Baslik, StringComparer.OrdinalIgnoreCase))
        {
            var videoId = entry.Item.VideoId?.Trim();
            if (string.IsNullOrWhiteSpace(videoId) || !seenVideoIds.Add(videoId))
                continue;

            videoSeq++;
            var refinedPerspective = RefinePerspectiveHint(entry.PerspectiveHint, entry.Item.Baslik, entry.Item.Aciklama, entry.Item.KanalAdi);
            var detectedLang = DetectVideoLanguage(entry.LangHint, entry.Item.Baslik, entry.Item.KanalAdi);
            if ((detectedLang == "tr" && !includeTurkish) || (detectedLang != "tr" && !includeForeign))
                continue;
            var url = string.IsNullOrWhiteSpace(entry.Item.KaynakUrl)
                ? $"https://www.youtube.com/watch?v={videoId}"
                : entry.Item.KaynakUrl;

            candidates.Add(new ScoutCandidate
            {
                Id = $"V{videoSeq}",
                Format = "video",
                PerspectiveHint = refinedPerspective,
                EraHint = InferEra(entry.Item.Baslik, entry.Item.Aciklama, null),
                Language = detectedLang,
                Title = entry.Item.Baslik,
                AuthorsOrChannel = entry.Item.KanalAdi,
                DurationSeconds = entry.Item.SureSaniye,
                YearOrDuration = entry.Item.SureMetni,
                VenueOrPlatform = "YouTube",
                CitationOrViewCount = entry.Item.GoruntulenmeSayisi,
                Url = url,
                VideoId = videoId,
                ThumbnailUrl = entry.Item.ThumbnailUrl,
                SourceProvider = "youtube",
                IsImportable = true,
                DiscoveryOrigin = "tool_search",
                TopicMatchScore = ComputeTopicMatchScore(topic, plan.EnglishTopic, entry.Item.Baslik, entry.Item.Aciklama),
                AbstractOrSnippet = TrimSnippet(entry.Item.Aciklama ?? string.Empty, 320)
            });
        }

        return (usedPlannerLlm, candidates);
    }

    private async Task<(bool UsedLlm, SearchQueryPlan Plan)> BuildSearchPlanAsync(
        string topic,
        string? focusNote,
        ConcurrentBag<string> warnings,
        CancellationToken ct)
    {
        var fallback = CreateFallbackSearchPlan(topic, focusNote);

        var prompt = $$"""
            Sen uzman bir akademik ve teolojik literatür araştırma planlayıcısısın.
            Kullanıcı şu konuda video ve makale kaynakları toplamak istiyor:
            KONU: {{topic}}
            ODAK NOTU: {{focusNote ?? "(Belirtilmedi)"}}

            Görev: Bu konuyu 4 farklı eksende hem Türkçe (tr) hem İngilizce/yabancı (en) akademik veritabanlarında (OpenAlex/DergiPark, arXiv, Wikipedia) ve YouTube'da aramak için en isabetli, kısa ve yüksek dönüşlü arama sorguları üret.
            - "Genel ve Bilimsel" ekseni: felsefe, psikoloji, nörobilim, sosyoloji, hukuk, bilim tarihi gibi evrensel/seküler literatür (klasik ve modern).
            - "İslâm Düşüncesi" ekseni: konunun mahiyetine göre hem KLASİK düşünür ve alimleri (ör. İbn Sînâ, Gazzâlî, Mâtürîdî, Fârâbî, Hârizmî, İbn Miskeveyh, Râzî, Mevlânâ vb.) hem YAKIN DÖNEM/GÜNCEL müellif ve akademisyenleri (ör. Said Nursî, Nurettin Topçu, Aliya İzzetbegoviç, çağdaş ilahiyatçılar vb.) dinamik olarak tara. Örnek isimlere saplanma, konuya gerçekten uyanları kullan.
            - Sorgular arama motorlarına gönderileceği için 2-5 kelimelik net anahtar kelimeler olsun.

            SADECE geçerli bir JSON nesnesi döndür, başka hiçbir açıklama yazma:
            {
              "englishTopic": "konunun kısa İngilizce karşılığı",
              "articlesGeneralTr": ["kısa tr sorgu 1", "kısa tr sorgu 2", "kısa tr sorgu 3"],
              "articlesGeneralEn": ["short en query 1", "short en query 2", "short en query 3"],
              "articlesIslamicTr": ["kısa tr islami sorgu 1", "kısa tr islami sorgu 2", "kısa tr islami sorgu 3"],
              "articlesIslamicEn": ["short en islamic query 1", "short en islamic query 2", "short en islamic query 3"],
              "videosGeneralTr": ["kısa tr video sorgu 1", "kısa tr video sorgu 2", "kısa tr video sorgu 3"],
              "videosGeneralEn": ["short en video query 1", "short en video query 2", "short en video query 3"],
              "videosIslamicTr": ["kısa tr islami video sorgu 1", "kısa tr islami video sorgu 2", "kısa tr islami video sorgu 3"],
              "videosIslamicEn": ["short en islamic video query 1", "short en islamic video query 2", "short en islamic video query 3"]
            }
            """;

        try
        {
            var raw = await _synthesisProvider.AskStudioQuestionAsync(prompt, ct);
            var parsed = TryDeserializeJson<SearchQueryPlan>(raw);
            if (parsed != null &&
                (parsed.ArticlesGeneralTr.Count > 0 ||
                 parsed.ArticlesGeneralEn.Count > 0 ||
                 parsed.ArticlesIslamicTr.Count > 0))
            {
                EnsureNonEmptyLists(parsed, fallback);
                return (true, parsed);
            }

            warnings.Add("Sorgu planlayıcı AI JSON çıktısı ayrıştırılamadı; deterministik çok-dilli sorgu şablonu kullanıldı.");
            return (false, fallback);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Query Planner AI çağrısı başarısız oldu, deterministik yedeğe geçildi.");
            warnings.Add($"Yapay zekâ sorgu planlayıcısına şu an ulaşılamadı ({ShortError(ex.Message)}); otomatik çok-dilli arama sorguları kullanıldı.");
            return (false, fallback);
        }
    }

    private async Task<(bool UsedLlm, IndependentScoutPlan? Plan)> RunIndependentAiScoutAsync(
        string topic,
        string? focusNote,
        bool includeGeneral,
        bool includeIslamic,
        bool includeArticles,
        bool includeVideos,
        bool includeTurkish,
        bool includeForeign,
        ConcurrentBag<string> warnings,
        CancellationToken ct)
    {
        var prompt = $$"""
            Sen bağımsız çalışan kıdemli bir literatür ve fikir tarihi araştırmacısısın (Kanal 2: Araçlardan bağımsız hafıza taraması).
            KONU: {{topic}}
            ODAK NOTU: {{focusNote ?? "(Belirtilmedi)"}}
            Aktif Kapsam -> Genel/Bilimsel: {{includeGeneral}}, İslâm Düşüncesi: {{includeIslamic}}, Makale: {{includeArticles}}, Video: {{includeVideos}}, Türkçe: {{includeTurkish}}, Yabancı: {{includeForeign}}

            Görevin: Araçların ne bulduğuna bakmaksızın kendi bilginle bu konudaki EN ÖNEMLİ:
            1) Klasik düşünür/eserleri (hem Genel felsefe/bilim hem İslâm düşüncesi — konuya göre İbn Sînâ, Gazzâlî, Mâtürîdî, Hârizmî, Fârâbî, İbn Miskeveyh, Aristoteles, Kant, Spinoza vb.),
            2) Yakın dönem ve güncel isimleri (ör. Said Nursî, Nurettin Topçu, Aliya İzzetbegoviç, modern psikolog/nörobilimci/akademisyenler),
            3) Konunun TDV İslâm Ansiklopedisi (`islamansiklopedisi.org.tr/<slug>`) ve Stanford Encyclopedia of Philosophy (`plato.stanford.edu/entries/<slug>/`) karşılıklarını,
            4) Aratıldığında PDF veya YouTube dersi bulunabilecek somut makale/konferans konularını önermektir.

            ÖNEMLİ KURAL: Asla uydurma tam URL veya uydurma DOI yazma! Sadece bildiğin TDV/SEP slug'ını (ör. "vicdan", "ozgur-irade", "free-will", "moral-conscience") ve arama sorgusunu ver; gerçek URL'yi sistemimiz kendisi doğrulayacaktır.

            SADECE geçerli bir JSON nesnesi döndür:
            {
              "summary": "Konunun Genel/Bilimsel ve İslâm Düşüncesi eksenindeki ana çerçevesini özetleyen 3-4 cümlelik Türkçe rehber notu",
              "keyThinkers": ["İsim 1 (Dönem)", "İsim 2 (Dönem)"],
              "recommendedArticles": [
                {
                  "title": "Makale veya madde başlığı",
                  "author": "Yazar / Düşünür adı",
                  "perspective": "general_scientific veya islamic_thought",
                  "era": "Klasik veya YakinDonem veya Guncel",
                  "language": "tr veya en",
                  "searchQuery": "OpenAlex/DergiPark'ta bulunacak net arama sorgusu",
                  "tdvSlug": "varsa tdv islam ansiklopedisi url slug (yoksa null)",
                  "sepSlug": "varsa stanford philosophy encyclopedia url slug (yoksa null)",
                  "reason": "Bu eserin/makalenin neden önemli olduğuna dair 1-2 cümlelik Türkçe gerekçe"
                }
              ],
              "recommendedVideoTopics": [
                {
                  "title": "Önerilen ders/konferans konusu",
                  "speakerOrChannel": "Olası konuşmacı veya kurum",
                  "perspective": "general_scientific veya islamic_thought",
                  "era": "Klasik veya YakinDonem veya Guncel",
                  "language": "tr veya en",
                  "searchQuery": "YouTube'da bulunacak net arama sorgusu",
                  "reason": "1-2 cümlelik Türkçe gerekçe"
                }
              ]
            }
            """;

        try
        {
            var raw = await _synthesisProvider.AskStudioQuestionAsync(prompt, ct);
            var parsed = TryDeserializeJson<IndependentScoutPlan>(raw);
            if (parsed != null && (!string.IsNullOrWhiteSpace(parsed.Summary) || parsed.RecommendedArticles.Count > 0 || parsed.RecommendedVideoTopics.Count > 0))
            {
                return (true, parsed);
            }

            return (false, null);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Bağımsız literatür AI taraması başarısız oldu.");
            warnings.Add("Bağımsız yapay zekâ literatür taraması şu an yanıt veremediği için araç taraması sonuçları öne çıkarıldı.");
            return (false, null);
        }
    }

    private async Task ResolveAndMergeIndependentRecommendationsAsync(
        List<ScoutCandidate> candidates,
        IndependentScoutPlan? independentPlan,
        bool includeGeneral,
        bool includeIslamic,
        bool includeArticles,
        bool includeVideos,
        bool includeTurkish,
        bool includeForeign,
        ConcurrentBag<string> warnings,
        CancellationToken ct)
    {
        if (independentPlan == null)
            return;

        int nextArticleSeq = candidates.Count(c => c.Format == "article") + 1;
        int nextVideoSeq = candidates.Count(c => c.Format == "video") + 1;

        var existingArticleKeys = new HashSet<string>(
            candidates.Where(c => c.Format == "article").Select(c => NormalizeKey(c.Title)),
            StringComparer.OrdinalIgnoreCase);

        var existingVideoIds = new HashSet<string>(
            candidates.Where(c => c.Format == "video" && !string.IsNullOrWhiteSpace(c.VideoId)).Select(c => c.VideoId!),
            StringComparer.OrdinalIgnoreCase);

        if (includeArticles)
        {
            // 1) TDV & SEP ansiklopedi maddelerini canlı HTTP kontrolü ile doğrula
            var slugChecks = independentPlan.RecommendedArticles
                .Where(a => !string.IsNullOrWhiteSpace(a.TdvSlug) || !string.IsNullOrWhiteSpace(a.SepSlug))
                .Take(4)
                .ToList();

            foreach (var rec in slugChecks)
            {
                var perspective = NormalizePerspective(rec.Perspective);
                if (!IsPerspectiveAllowed(perspective, includeGeneral, includeIslamic))
                    continue;

                if (!string.IsNullOrWhiteSpace(rec.TdvSlug) && includeTurkish)
                {
                    var verifiedUrl = await TryVerifyEncyclopediaSlugAsync($"https://islamansiklopedisi.org.tr/{SanitizeSlug(rec.TdvSlug)}", ct);
                    if (verifiedUrl != null && existingArticleKeys.Add(NormalizeKey(rec.Title)))
                    {
                        candidates.Add(new ScoutCandidate
                        {
                            Id = $"A{nextArticleSeq++}",
                            Format = "article",
                            PerspectiveHint = PerspectiveIslamic,
                            EraHint = NormalizeEra(rec.Era),
                            Language = "tr",
                            Title = string.IsNullOrWhiteSpace(rec.Title) ? $"TDV İslâm Ansiklopedisi: {rec.TdvSlug}" : rec.Title.Trim(),
                            AuthorsOrChannel = string.IsNullOrWhiteSpace(rec.Author) ? "TDV İslâm Ansiklopedisi" : rec.Author.Trim(),
                            VenueOrPlatform = "TDV İslâm Ansiklopedisi",
                            Url = verifiedUrl,
                            SourceProvider = "tdv",
                            IsImportable = true,
                            DiscoveryOrigin = "ai_knowledge",
                            SuggestedReason = rec.Reason,
                            AbstractOrSnippet = rec.Reason
                        });
                    }
                }

                if (!string.IsNullOrWhiteSpace(rec.SepSlug) && includeForeign)
                {
                    var verifiedUrl = await TryVerifyEncyclopediaSlugAsync($"https://plato.stanford.edu/entries/{SanitizeSlug(rec.SepSlug)}/", ct);
                    if (verifiedUrl != null && existingArticleKeys.Add(NormalizeKey(rec.Title)))
                    {
                        candidates.Add(new ScoutCandidate
                        {
                            Id = $"A{nextArticleSeq++}",
                            Format = "article",
                            PerspectiveHint = PerspectiveGeneral,
                            EraHint = NormalizeEra(rec.Era),
                            Language = "en",
                            Title = string.IsNullOrWhiteSpace(rec.Title) ? $"Stanford Encyclopedia of Philosophy: {rec.SepSlug}" : rec.Title.Trim(),
                            AuthorsOrChannel = string.IsNullOrWhiteSpace(rec.Author) ? "Stanford Encyclopedia of Philosophy" : rec.Author.Trim(),
                            VenueOrPlatform = "Stanford Encyclopedia of Philosophy",
                            Url = verifiedUrl,
                            SourceProvider = "sep",
                            IsImportable = true,
                            DiscoveryOrigin = "ai_knowledge",
                            SuggestedReason = rec.Reason,
                            AbstractOrSnippet = rec.Reason
                        });
                    }
                }
            }

            // 2) Bağımsız AI önerilerinin OpenAlex'teki gerçek makalelerle eşleştirilmesi / eklenmesi
            var articleLookups = independentPlan.RecommendedArticles
                .Where(a => !string.IsNullOrWhiteSpace(a.SearchQuery))
                .Take(4)
                .ToList();

            foreach (var rec in articleLookups)
            {
                var lang = rec.Language?.Trim().ToLowerInvariant() == "en" ? "en" : "tr";
                if ((lang == "tr" && !includeTurkish) || (lang == "en" && !includeForeign))
                    continue;

                var perspective = NormalizePerspective(rec.Perspective);
                if (!IsPerspectiveAllowed(perspective, includeGeneral, includeIslamic))
                    continue;

                // Mevcut araç adaylarıyla başlık/yazar yakın eşleşmesi varsa "both_verified" yap.
                var matchedExisting = FindClosestCandidate(candidates, "article", rec.Title, rec.Author);
                if (matchedExisting != null)
                {
                    matchedExisting.DiscoveryOrigin = "both_verified";
                    if (string.IsNullOrWhiteSpace(matchedExisting.SuggestedReason))
                        matchedExisting.SuggestedReason = rec.Reason;
                    continue;
                }

                try
                {
                    var found = await _academicService.SearchAsync(rec.SearchQuery!, "openalex", lang, null, false, "relevance", 3, ct);
                    var best = found.Items.FirstOrDefault();
                    if (best != null)
                    {
                        if (!existingArticleKeys.Add(NormalizeKey(best.Title)))
                        {
                            var dup = candidates.FirstOrDefault(c => c.Format == "article" && NormalizeKey(c.Title) == NormalizeKey(best.Title));
                            if (dup != null)
                                dup.DiscoveryOrigin = "both_verified";
                            continue;
                        }

                        candidates.Add(new ScoutCandidate
                        {
                            Id = $"A{nextArticleSeq++}",
                            Format = "article",
                            PerspectiveHint = perspective,
                            EraHint = NormalizeEra(rec.Era),
                            Language = string.IsNullOrWhiteSpace(best.Language) ? lang : best.Language.ToLowerInvariant(),
                            Title = best.Title,
                            AuthorsOrChannel = best.Authors.Count > 0 ? string.Join(", ", best.Authors) : (rec.Author ?? best.Venue ?? "Akademik Yazar"),
                            Year = best.Year,
                            YearOrDuration = best.Year?.ToString(CultureInfo.InvariantCulture),
                            VenueOrPlatform = best.Venue ?? "OpenAlex / DergiPark",
                            CitationOrViewCount = best.CitationCount,
                            Url = best.LandingPageUrl ?? best.PdfUrl,
                            PdfUrl = best.PdfUrl,
                            Doi = best.Doi,
                            SourceProvider = best.Source,
                            HasFullTextPdf = best.HasFullTextPdf || !string.IsNullOrWhiteSpace(best.PdfUrl),
                            IsImportable = !string.IsNullOrWhiteSpace(best.PdfUrl) ||
                                           !string.IsNullOrWhiteSpace(best.LandingPageUrl) ||
                                           (!string.IsNullOrWhiteSpace(best.Abstract) && best.Abstract.Length >= 80),
                            DiscoveryOrigin = "ai_knowledge",
                            SuggestedReason = rec.Reason,
                            AbstractOrSnippet = TrimSnippet(best.Abstract, 420),
                            FullAbstract = best.Abstract
                        });
                    }
                    else if (!string.IsNullOrWhiteSpace(rec.Title) && existingArticleKeys.Add(NormalizeKey(rec.Title)))
                    {
                        // Gerçek URL bulunamayan klasik eserleri salt referans kartı olarak sakla (uygulama içinden yanlış import edilmesin)
                        candidates.Add(new ScoutCandidate
                        {
                            Id = $"A{nextArticleSeq++}",
                            Format = "article",
                            PerspectiveHint = perspective,
                            EraHint = NormalizeEra(rec.Era),
                            Language = lang,
                            Title = rec.Title.Trim(),
                            AuthorsOrChannel = string.IsNullOrWhiteSpace(rec.Author) ? "Klasik / Literatür Önerisi" : rec.Author.Trim(),
                            VenueOrPlatform = "Literatür Referansı (Manuel Arama)",
                            SourceProvider = "ai_reference",
                            IsImportable = false,
                            DiscoveryOrigin = "ai_knowledge",
                            SuggestedReason = rec.Reason,
                            AbstractOrSnippet = rec.Reason
                        });
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _logger.LogDebug(ex, "AI makale önerisi çözümlenemedi: {Query}", rec.SearchQuery);
                }
            }
        }

        if (includeVideos)
        {
            var videoLookups = independentPlan.RecommendedVideoTopics
                .Where(v => !string.IsNullOrWhiteSpace(v.SearchQuery))
                .Take(3)
                .ToList();

            foreach (var rec in videoLookups)
            {
                var lang = rec.Language?.Trim().ToLowerInvariant() == "en" ? "en" : "tr";
                if ((lang == "tr" && !includeTurkish) || (lang == "en" && !includeForeign))
                    continue;

                var perspective = NormalizePerspective(rec.Perspective);
                if (!IsPerspectiveAllowed(perspective, includeGeneral, includeIslamic))
                    continue;

                var matchedExisting = FindClosestCandidate(candidates, "video", rec.Title, rec.SpeakerOrChannel);
                if (matchedExisting != null)
                {
                    matchedExisting.DiscoveryOrigin = "both_verified";
                    if (string.IsNullOrWhiteSpace(matchedExisting.SuggestedReason))
                        matchedExisting.SuggestedReason = rec.Reason;
                    continue;
                }

                try
                {
                    var found = await _youtubeService.SearchAsync(rec.SearchQuery!, 3, "any", ct);
                    var best = found.Items.FirstOrDefault();
                    if (best != null && !string.IsNullOrWhiteSpace(best.VideoId))
                    {
                        if (!existingVideoIds.Add(best.VideoId))
                        {
                            var dup = candidates.FirstOrDefault(c => c.Format == "video" && c.VideoId == best.VideoId);
                            if (dup != null)
                                dup.DiscoveryOrigin = "both_verified";
                            continue;
                        }

                        var url = string.IsNullOrWhiteSpace(best.KaynakUrl)
                            ? $"https://www.youtube.com/watch?v={best.VideoId}"
                            : best.KaynakUrl;

                        candidates.Add(new ScoutCandidate
                        {
                            Id = $"V{nextVideoSeq++}",
                            Format = "video",
                            PerspectiveHint = perspective,
                            EraHint = NormalizeEra(rec.Era),
                            Language = lang,
                            Title = best.Baslik,
                            AuthorsOrChannel = best.KanalAdi,
                            DurationSeconds = best.SureSaniye,
                            YearOrDuration = best.SureMetni,
                            VenueOrPlatform = "YouTube",
                            CitationOrViewCount = best.GoruntulenmeSayisi,
                            Url = url,
                            VideoId = best.VideoId,
                            ThumbnailUrl = best.ThumbnailUrl,
                            SourceProvider = "youtube",
                            IsImportable = true,
                            DiscoveryOrigin = "ai_knowledge",
                            SuggestedReason = rec.Reason,
                            AbstractOrSnippet = TrimSnippet(best.Aciklama ?? string.Empty, 320)
                        });
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _logger.LogDebug(ex, "AI video önerisi YouTube'da çözümlenemedi: {Query}", rec.SearchQuery);
                }
            }
        }
    }

    private async Task<bool> CurateWithLlmAsync(
        string topic,
        string? focusNote,
        List<ScoutCandidate> candidates,
        IndependentScoutPlan? independentPlan,
        int maxPerBucket,
        bool includeGeneral,
        bool includeIslamic,
        bool includeArticles,
        bool includeVideos,
        bool includeTurkish,
        bool includeForeign,
        SourceScoutResponseDto response,
        ConcurrentBag<string> warnings,
        CancellationToken ct)
    {
        if (candidates.Count == 0)
            return false;

        var shortlisted = BuildCuratorShortlist(candidates, maxTotalArticles: 80, maxTotalVideos: 68, includeTurkish, includeForeign);
        var candidateMap = shortlisted.ToDictionary(c => c.Id, StringComparer.OrdinalIgnoreCase);

        var sb = new StringBuilder();
        sb.AppendLine("ADAY MAKALELER / ANSİKLOPEDİLER:");
        foreach (var a in shortlisted.Where(x => x.Format == "article"))
        {
            sb.AppendLine($"- {a.Id} | İpucu:{a.PerspectiveHint} | Dönem:{a.EraHint} | Dil:{a.Language} | Köken:{a.DiscoveryOrigin} | Kaynak:{a.SourceProvider} | PDF:{a.HasFullTextPdf} | Atıf:{a.CitationOrViewCount ?? 0} | Yıl:{a.Year?.ToString() ?? "-"} | Başlık:{a.Title} | Yazar/Dergi:{a.AuthorsOrChannel} ({a.VenueOrPlatform}) | Not:{TrimSnippet(a.AbstractOrSnippet, 140)}");
        }

        sb.AppendLine();
        sb.AppendLine("ADAY VİDEOLAR (YOUTUBE):");
        foreach (var v in shortlisted.Where(x => x.Format == "video"))
        {
            sb.AppendLine($"- {v.Id} | İpucu:{v.PerspectiveHint} | Dil:{v.Language} | Köken:{v.DiscoveryOrigin} | Süre:{v.YearOrDuration ?? "-"} | İzlenme:{v.CitationOrViewCount ?? 0} | Başlık:{v.Title} | Kanal:{v.AuthorsOrChannel} | Not:{TrimSnippet(v.AbstractOrSnippet, 120)}");
        }

        var thinkersText = independentPlan != null && independentPlan.KeyThinkers.Count > 0
            ? string.Join(", ", independentPlan.KeyThinkers.Take(12))
            : "(Aday havuzuna göre sen çıkar)";

        var prompt = $$"""
            Sen VideoÖzet'in Baş Küratör ve Akademik Araştırma Derleyici Yapay Zekâsısın (Aşama 3).
            Görevin; hem araçlarımızdan toplanan GERÇEK adayları (Kanal 1), hem bağımsız literatür haritasını (Kanal 2) inceleyip kullanıcıya EN KALİTELİ, KONUYLA %100 İLGİLİ kaynak seçkisini derlemektir.

            KONU: {{topic}}
            ODAK NOTU: {{focusNote ?? "(Yok)"}}
            BAĞIMSIZ AI LİTERATÜR ÖZETİ: {{independentPlan?.Summary ?? "(Yok)"}}
            ÖNE ÇIKAN DÜŞÜNÜRLER: {{thinkersText}}

            SEÇİM KURALLARI:
            1. YALNIZCA yukarıdaki listede yer alan ID'leri (`A1`, `V3` vb.) seç! Asla listede olmayan yeni ID, sahte link veya hayali başlık üretme.
            2. Konuyla alakasız (farklı bilim dallarından sızmış gürültü, müzik klibi, klik tuzağı vb.) adayları KESİNLİKLE ele.
            3. Seçilenleri iki bakış açısına dengeli dağıt:
               - `general_scientific`: Genel felsefe, psikoloji, nörobilim, sosyoloji, bilim ve modern literatür.
               - `islamic_thought`: İslâm düşüncesi, kelâm, felsefe, ahlak, tefsir (hem klasik hem yakın dönem/güncel).
            4. Her aktif kategoride (Makale-Genel, Makale-İslâmî, Video-Genel, Video-İslâmî) hedef olan {{maxPerBucket}} kaynağa kadar zengin ve kaliteli bir seçki çıkar. Hem Türkçe hem Yabancı aktifse, HER kategoride (hem İslâm Düşüncesi hem Genel/Bilimsel) kaynakların yaklaşık %55-60'ı Türkçe, %40-45'i yabancı (EN) olacak şekilde her iki dili de bol tut; ayrıca klasik+yakın dönem+güncel ve açık PDF öncelikli seç.
            5. Her seçilen ID için mutlaka 1-2 cümlelik net Türkçe `reason` ("Neden bu kaynak?") ve `era` (`Klasik` | `YakinDonem` | `Guncel`) yaz.
            6. İzin verilen kategoriler -> Genel/Bilimsel: {{includeGeneral}}, İslâm Düşüncesi: {{includeIslamic}}, Makale: {{includeArticles}}, Video: {{includeVideos}}.

            {{sb}}

            SADECE geçerli bir JSON nesnesi döndür:
            {
              "researchSummary": "Kullanıcının konusu için hem Genel/Bilimsel hem İslâm Düşüncesi ekseninde klasik ve güncel yaklaşımları özetleyen 3-5 cümlelik Türkçe küratör sentezi.",
              "keyThinkers": ["İbn Sînâ (Klasik)", "Said Nursî (Yakın Dönem)", "Immanuel Kant (Klasik)"],
              "selections": [
                {
                  "id": "A1",
                  "perspective": "general_scientific veya islamic_thought",
                  "era": "Klasik veya YakinDonem veya Guncel",
                  "origin": "tool_search veya ai_knowledge veya both_verified",
                  "reason": "Türkçe 1-2 cümlelik 'Neden Bu Kaynak?' açıklaması"
                }
              ]
            }
            """;

        try
        {
            var raw = await _synthesisProvider.AskStudioQuestionAsync(prompt, ct);
            var curated = TryDeserializeJson<CuratorOutput>(raw);
            if (curated == null || curated.Selections.Count == 0)
            {
                warnings.Add("Küratör yapay zekâ seçkisi boş döndü; otomatik kalite sıralaması uygulandı.");
                return false;
            }

            response.ResearchSummary = string.IsNullOrWhiteSpace(curated.ResearchSummary)
                ? (independentPlan?.Summary ?? $"\"{topic}\" konusu için araç taraması ve literatür değerlendirmesi tamamlandı.")
                : curated.ResearchSummary.Trim();

            response.KeyThinkers = curated.KeyThinkers.Count > 0
                ? curated.KeyThinkers.Where(x => !string.IsNullOrWhiteSpace(x)).Distinct().Take(12).ToList()
                : (independentPlan?.KeyThinkers ?? new List<string>());

            var usedIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var sel in curated.Selections)
            {
                if (string.IsNullOrWhiteSpace(sel.Id) || !candidateMap.TryGetValue(sel.Id.Trim(), out var cand))
                    continue; // Halüsinasyon ID kesinlikle reddedilir.

                if (!usedIds.Add(cand.Id))
                    continue;

                var perspective = NormalizePerspective(string.IsNullOrWhiteSpace(sel.Perspective) ? cand.PerspectiveHint : sel.Perspective);
                if (!IsPerspectiveAllowed(perspective, includeGeneral, includeIslamic))
                    continue;

                if (cand.Format == "article" && !includeArticles)
                    continue;
                if (cand.Format == "video" && !includeVideos)
                    continue;

                var targetList = SelectBucketList(response, cand.Format, perspective);
                if (targetList.Count >= maxPerBucket)
                    continue;

                var origin = cand.DiscoveryOrigin == "both_verified"
                    ? "both_verified"
                    : NormalizeOrigin(sel.Origin, cand.DiscoveryOrigin);

                var era = NormalizeEra(string.IsNullOrWhiteSpace(sel.Era) ? cand.EraHint : sel.Era);
                var reason = !string.IsNullOrWhiteSpace(sel.Reason)
                    ? sel.Reason.Trim()
                    : (!string.IsNullOrWhiteSpace(cand.SuggestedReason) ? cand.SuggestedReason : BuildDefaultReason(cand));

                targetList.Add(ToDto(cand, perspective, era, origin, reason));
            }

            // Eğer Küratör bazı aktif kutuları boş veya eksik bıraktıysa kalan gerçek adaylardan Türkçe öncelikli dengeli destekle
            FillSparseBucketsDeterministically(
                candidates, usedIds, maxPerBucket, includeGeneral, includeIslamic, includeArticles, includeVideos, includeTurkish, includeForeign, response);

            return TotalSelectedCount(response) > 0;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Küratör AI çağrısı başarısız oldu, deterministik sıralamaya geçildi.");
            warnings.Add($"Küratör yapay zekâya ulaşılamadığı için ({ShortError(ex.Message)}) kaynaklar otomatik alaka, dil dengesi ve PDF puanına göre sıralandı.");
            return false;
        }
    }

    private static void PopulateDeterministicCuration(
        string topic,
        List<ScoutCandidate> candidates,
        IndependentScoutPlan? independentPlan,
        int maxPerBucket,
        bool includeGeneral,
        bool includeIslamic,
        bool includeArticles,
        bool includeVideos,
        bool includeTurkish,
        bool includeForeign,
        SourceScoutResponseDto response)
    {
        response.ResearchSummary = !string.IsNullOrWhiteSpace(independentPlan?.Summary)
            ? independentPlan.Summary.Trim()
            : $"\"{topic}\" konusu için OpenAlex/DergiPark, arXiv, Wikipedia ve YouTube taraması tamamlandı. Kaynaklar Genel/Bilimsel ve İslâm Düşüncesi eksenlerinde Türkçe öncelikli dil dengesi, dönem ve erişim sırasına göre derlendi.";

        response.KeyThinkers = independentPlan?.KeyThinkers.Count > 0
            ? independentPlan.KeyThinkers.Take(12).ToList()
            : ExtractKeyThinkersFromCandidates(candidates);

        var usedIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        FillSparseBucketsDeterministically(
            candidates, usedIds, maxPerBucket, includeGeneral, includeIslamic, includeArticles, includeVideos, includeTurkish, includeForeign, response);
    }

    private static void FillSparseBucketsDeterministically(
        List<ScoutCandidate> candidates,
        HashSet<string> usedIds,
        int maxPerBucket,
        bool includeGeneral,
        bool includeIslamic,
        bool includeArticles,
        bool includeVideos,
        bool includeTurkish,
        bool includeForeign,
        SourceScoutResponseDto response)
    {
        var bucketConfigs = new (string Format, string Perspective, bool Enabled)[]
        {
            ("article", PerspectiveGeneral, includeArticles && includeGeneral),
            ("article", PerspectiveIslamic, includeArticles && includeIslamic),
            ("video", PerspectiveGeneral, includeVideos && includeGeneral),
            ("video", PerspectiveIslamic, includeVideos && includeIslamic)
        };

        foreach (var (format, perspective, enabled) in bucketConfigs)
        {
            if (!enabled) continue;
            var targetList = SelectBucketList(response, format, perspective);
            if (targetList.Count >= maxPerBucket) continue;

            var ranked = candidates
                .Where(c => c.Format == format && c.PerspectiveHint == perspective && !usedIds.Contains(c.Id))
                .OrderByDescending(c => ComputeCandidateScore(c))
                .ToList();

            int existingTr = targetList.Count(x => string.Equals(x.Language, "tr", StringComparison.OrdinalIgnoreCase));
            int existingForeign = targetList.Count - existingTr;

            var selected = SelectBalancedByLanguage(
                ranked,
                maxPerBucket - targetList.Count,
                includeTurkish,
                includeForeign,
                targetTotal: maxPerBucket,
                alreadySelectedTr: existingTr,
                alreadySelectedForeign: existingForeign);

            foreach (var cand in selected)
            {
                if (targetList.Count >= maxPerBucket)
                    break;
                if (!usedIds.Add(cand.Id))
                    continue;

                var reason = !string.IsNullOrWhiteSpace(cand.SuggestedReason)
                    ? cand.SuggestedReason!
                    : BuildDefaultReason(cand);

                targetList.Add(ToDto(cand, perspective, cand.EraHint, cand.DiscoveryOrigin, reason));
            }
        }
    }

    private static List<ScoutCandidate> SelectBalancedByLanguage(
        List<ScoutCandidate> rankedCandidates,
        int slotsToFill,
        bool includeTurkish,
        bool includeForeign,
        int targetTotal,
        int alreadySelectedTr = 0,
        int alreadySelectedForeign = 0)
    {
        if (slotsToFill <= 0 || rankedCandidates.Count == 0)
            return new List<ScoutCandidate>();

        if (includeTurkish && !includeForeign)
            return rankedCandidates.Where(c => IsTurkishCandidate(c)).Take(slotsToFill).ToList();

        if (!includeTurkish && includeForeign)
            return rankedCandidates.Where(c => !IsTurkishCandidate(c)).Take(slotsToFill).ToList();

        // Her iki dil de aktifse hem Türkçe hem İngilizceyi bol tut (~%56 Türkçe / ~%44 Yabancı; ör. 16'da 9 TR / 7 EN).
        int desiredTotalTr = (int)Math.Round(targetTotal * 0.56, MidpointRounding.AwayFromZero);
        int desiredTotalForeign = Math.Max(0, targetTotal - desiredTotalTr);

        int neededTr = Math.Max(0, desiredTotalTr - alreadySelectedTr);
        int neededForeign = Math.Max(0, desiredTotalForeign - alreadySelectedForeign);

        var trPool = rankedCandidates.Where(IsTurkishCandidate).ToList();
        var foreignPool = rankedCandidates.Where(c => !IsTurkishCandidate(c)).ToList();

        var chosen = new List<ScoutCandidate>(slotsToFill);
        var chosenIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var c in trPool.Take(Math.Min(neededTr, slotsToFill)))
        {
            if (chosenIds.Add(c.Id))
                chosen.Add(c);
        }

        foreach (var c in foreignPool.Take(Math.Min(neededForeign, slotsToFill - chosen.Count)))
        {
            if (chosenIds.Add(c.Id))
                chosen.Add(c);
        }

        // Kotadan eksik kalan olursa (ör. bir dilde yeterli aday yoksa) kalan yüksek puanlı adaylarla tamamla (önce TR).
        if (chosen.Count < slotsToFill)
        {
            foreach (var c in trPool.Concat(foreignPool))
            {
                if (chosen.Count >= slotsToFill)
                    break;
                if (chosenIds.Add(c.Id))
                    chosen.Add(c);
            }
        }

        return chosen;
    }

    private static bool IsTurkishCandidate(ScoutCandidate c) =>
        string.Equals(c.Language, "tr", StringComparison.OrdinalIgnoreCase);

    private async Task SafeSearchAcademicAsync(
        string query,
        string source,
        string language,
        int maxResults,
        string perspectiveHint,
        string langHint,
        ConcurrentBag<(string PerspectiveHint, string LangHint, AcademicSearchResultDto Item)> bag,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(query))
            return;

        try
        {
            var res = await _academicService.SearchAsync(query, source, language, null, false, "relevance", maxResults, ct);
            foreach (var item in res.Items)
                bag.Add((perspectiveHint, langHint, item));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogDebug(ex, "Akademik araç sorgusu başarısız oldu: {Source} / {Query}", source, query);
        }
    }

    private async Task SafeSearchYouTubeAsync(
        string query,
        int maxResults,
        string perspectiveHint,
        string langHint,
        ConcurrentBag<(string PerspectiveHint, string LangHint, YouTubeSearchItemDto Item)> bag,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(query))
            return;

        try
        {
            var res = await _youtubeService.SearchAsync(query, maxResults, "any", ct);
            foreach (var item in res.Items)
                bag.Add((perspectiveHint, langHint, item));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogDebug(ex, "YouTube araç sorgusu başarısız oldu: {Query}", query);
        }
    }

    private async Task<string?> TryVerifyEncyclopediaSlugAsync(string url, CancellationToken ct)
    {
        try
        {
            var validUrl = AcademicResearchService.ValidatePublicHttpUrl(url);
            var client = _httpClientFactory.CreateClient();
            client.Timeout = TimeSpan.FromSeconds(6);

            using var req = new HttpRequestMessage(HttpMethod.Get, validUrl);
            req.Headers.UserAgent.ParseAdd("VideoOzetAI/1.0");
            using var resp = await client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);

            if (resp.StatusCode == HttpStatusCode.OK)
                return resp.RequestMessage?.RequestUri?.ToString() ?? validUrl;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogDebug(ex, "Ansiklopedi bağlantısı doğrulanamadı: {Url}", url);
        }

        return null;
    }

    private static List<ScoutCandidate> BuildCuratorShortlist(
        List<ScoutCandidate> candidates,
        int maxTotalArticles,
        int maxTotalVideos,
        bool includeTurkish,
        bool includeForeign)
    {
        var result = new List<ScoutCandidate>();

        var articles = candidates
            .Where(c => c.Format == "article")
            .OrderByDescending(ComputeCandidateScore)
            .ToList();

        var genArticles = SelectBalancedByLanguage(
            articles.Where(a => a.PerspectiveHint == PerspectiveGeneral).ToList(),
            maxTotalArticles / 2,
            includeTurkish,
            includeForeign,
            maxTotalArticles / 2);
        var islArticles = SelectBalancedByLanguage(
            articles.Where(a => a.PerspectiveHint == PerspectiveIslamic).ToList(),
            maxTotalArticles / 2,
            includeTurkish,
            includeForeign,
            maxTotalArticles / 2);
        result.AddRange(genArticles);
        result.AddRange(islArticles);

        var videos = candidates
            .Where(c => c.Format == "video")
            .OrderByDescending(ComputeCandidateScore)
            .ToList();

        var genVideos = SelectBalancedByLanguage(
            videos.Where(v => v.PerspectiveHint == PerspectiveGeneral).ToList(),
            maxTotalVideos / 2,
            includeTurkish,
            includeForeign,
            maxTotalVideos / 2);
        var islVideos = SelectBalancedByLanguage(
            videos.Where(v => v.PerspectiveHint == PerspectiveIslamic).ToList(),
            maxTotalVideos / 2,
            includeTurkish,
            includeForeign,
            maxTotalVideos / 2);
        result.AddRange(genVideos);
        result.AddRange(islVideos);

        return result;
    }

    private static double ComputeCandidateScore(ScoutCandidate c)
    {
        double score = 0;
        if (c.DiscoveryOrigin == "both_verified") score += 45;
        else if (c.DiscoveryOrigin == "ai_knowledge") score += 25;
        else score += 10;

        if (!c.IsImportable) score -= 35;
        if (c.HasFullTextPdf) score += 22;
        if (c.SourceProvider is "tdv" or "sep") score += 24;
        if (c.SourceProvider == "wikipedia") score += 8;
        if (IsTurkishCandidate(c)) score += 8;
        score += c.TopicMatchScore;

        if (c.CitationOrViewCount.HasValue && c.CitationOrViewCount.Value > 0)
            score += Math.Min(16, Math.Log10(c.CitationOrViewCount.Value + 1) * 3.5);

        if (c.Format == "video")
        {
            if (MusicNoiseRegex.IsMatch($"{c.Title} {c.AuthorsOrChannel}"))
                score -= 70;
            if (c.DurationSeconds.HasValue)
            {
                if (c.DurationSeconds.Value is >= 240 and <= 5400) score += 10;
                else if (c.DurationSeconds.Value < 90) score -= 12;
            }
        }

        return score;
    }

    private static string DetectVideoLanguage(string langHint, string? title, string? channel)
    {
        var combined = $"{title} {channel}";
        if (Regex.IsMatch(combined, @"[ğüşıöçĞÜŞİÖÇ]|\b(nedir|hakkında|sohbet|dersleri|düşüncesi|felsefesi|islam'?da|islamda|neden|üzerine|bakışı)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))
            return "tr";

        if (Regex.IsMatch(combined, @"\b(what is|how does|explained|philosophy of|in islam|lecture|documentary|the origin of)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant) &&
            !Regex.IsMatch(combined, @"[ğüşıöçĞÜŞİÖÇ]", RegexOptions.CultureInvariant))
            return "en";

        return string.IsNullOrWhiteSpace(langHint) ? "tr" : langHint.Trim().ToLowerInvariant();
    }

    private static ScoutedSourceItemDto ToDto(
        ScoutCandidate cand,
        string perspective,
        string era,
        string origin,
        string reason) => new()
        {
            Id = cand.Id,
            Format = cand.Format,
            Perspective = perspective,
            Era = era,
            Language = cand.Language,
            Title = cand.Title,
            AuthorsOrChannel = cand.AuthorsOrChannel,
            YearOrDuration = cand.YearOrDuration,
            Year = cand.Year,
            DurationSeconds = cand.DurationSeconds,
            VenueOrPlatform = cand.VenueOrPlatform,
            CitationOrViewCount = cand.CitationOrViewCount,
            Url = cand.Url,
            PdfUrl = cand.PdfUrl,
            VideoId = cand.VideoId,
            Doi = cand.Doi,
            ThumbnailUrl = cand.ThumbnailUrl,
            SourceProvider = cand.SourceProvider,
            HasFullTextPdf = cand.HasFullTextPdf,
            IsImportable = cand.IsImportable,
            DiscoveryOrigin = origin,
            CuratorReason = reason,
            AbstractOrSnippet = cand.AbstractOrSnippet
        };

    private static List<ScoutedSourceItemDto> SelectBucketList(SourceScoutResponseDto response, string format, string perspective)
    {
        if (format == "video")
            return perspective == PerspectiveIslamic ? response.VideosIslamic : response.VideosGeneral;
        return perspective == PerspectiveIslamic ? response.ArticlesIslamic : response.ArticlesGeneral;
    }

    private static int TotalSelectedCount(SourceScoutResponseDto r) =>
        r.ArticlesGeneral.Count + r.ArticlesIslamic.Count + r.VideosGeneral.Count + r.VideosIslamic.Count;

    private static string BuildDefaultReason(ScoutCandidate c)
    {
        if (c.Format == "video")
            return $"{c.AuthorsOrChannel} kanalından konuyla doğrudan ilişkili {(c.Language == "en" ? "yabancı" : "Türkçe")} video kaynağı.";

        if (c.HasFullTextPdf)
            return $"{c.VenueOrPlatform ?? "Akademik"} üzerinden açık erişimli tam metin PDF olarak eğitime eklenebilir.";

        return $"{c.VenueOrPlatform ?? "Akademik"} veritabanından elde edilen dönem ({c.EraHint}) referans çalışması.";
    }

    private static List<string> ExtractKeyThinkersFromCandidates(List<ScoutCandidate> candidates)
    {
        var known = new List<string>();
        var joined = string.Join(" ", candidates.Select(c => $"{c.Title} {c.AbstractOrSnippet}"));

        var checks = new (string Label, string Pattern)[]
        {
            ("İbn Sînâ (Klasik)", @"ibn\s*s[iî]n[aâ]|avicenna"),
            ("Gazzâlî (Klasik)", @"gazz[aâ]l[iî]|gazali|ghazali"),
            ("Mâtürîdî (Klasik)", @"m[aâ]t[uü]r[iî]d[iî]|maturidi"),
            ("Fârâbî (Klasik)", @"f[aâ]r[aâ]b[iî]|farabi"),
            ("Said Nursî (Yakın Dönem)", @"said\s*nurs[iî]|bedi[uü]zzaman"),
            ("Nurettin Topçu (Yakın Dönem)", @"nurettin\s*top[cç]u"),
            ("Immanuel Kant (Klasik)", @"\bkant\b"),
            ("Aristoteles (Klasik)", @"aristoteles|aristotle"),
            ("Spinoza (Klasik)", @"\bspinoza\b")
        };

        foreach (var (label, pattern) in checks)
        {
            if (Regex.IsMatch(joined, pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))
                known.Add(label);
        }

        return known;
    }

    private static ScoutCandidate? FindClosestCandidate(
        List<ScoutCandidate> candidates,
        string format,
        string? title,
        string? authorOrChannel)
    {
        if (string.IsNullOrWhiteSpace(title))
            return null;

        var needleWords = NormalizeKey(title)
            .Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Where(w => w.Length >= 4)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        if (needleWords.Count == 0)
            return null;

        foreach (var c in candidates.Where(x => x.Format == format))
        {
            var candWords = NormalizeKey(c.Title)
                .Split(' ', StringSplitOptions.RemoveEmptyEntries)
                .Where(w => w.Length >= 4)
                .ToList();

            int overlap = candWords.Count(w => needleWords.Contains(w));
            if (overlap >= Math.Min(2, needleWords.Count))
                return c;

            if (!string.IsNullOrWhiteSpace(authorOrChannel) &&
                c.AuthorsOrChannel.Contains(authorOrChannel.Trim(), StringComparison.OrdinalIgnoreCase) &&
                overlap >= 1)
                return c;
        }

        return null;
    }

    private static string RefinePerspectiveHint(string initialHint, string? title, string? text, string? venueOrChannel)
    {
        var combined = $"{title} {text} {venueOrChannel}";
        if (IslamicKeywordRegex.IsMatch(combined))
            return PerspectiveIslamic;
        return initialHint;
    }

    private static string InferEra(string? title, string? text, int? year)
    {
        var combined = $"{title} {text}";
        if (ClassicalHintRegex.IsMatch(combined))
            return "Klasik";
        if (NearModernHintRegex.IsMatch(combined))
            return "YakinDonem";
        if (year.HasValue && year.Value < 1985)
            return "YakinDonem";
        return "Guncel";
    }

    private static string NormalizePerspective(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return PerspectiveGeneral;
        var norm = raw.Trim().ToLowerInvariant();
        return norm.Contains("islam", StringComparison.Ordinal) ? PerspectiveIslamic : PerspectiveGeneral;
    }

    private static bool IsPerspectiveAllowed(string perspective, bool includeGeneral, bool includeIslamic) =>
        perspective == PerspectiveIslamic ? includeIslamic : includeGeneral;

    private static string NormalizeEra(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "Guncel";
        var norm = raw.Trim().ToLowerInvariant();
        if (norm.Contains("klasik", StringComparison.Ordinal) || norm.Contains("classic", StringComparison.Ordinal))
            return "Klasik";
        if (norm.Contains("yakin", StringComparison.Ordinal) || norm.Contains("yakın", StringComparison.Ordinal) || norm.Contains("modern", StringComparison.Ordinal))
            return "YakinDonem";
        return "Guncel";
    }

    private static string NormalizeOrigin(string? raw, string fallback)
    {
        if (string.IsNullOrWhiteSpace(raw)) return fallback;
        var norm = raw.Trim().ToLowerInvariant();
        if (norm == "both_verified") return "both_verified";
        if (norm == "ai_knowledge") return "ai_knowledge";
        if (norm == "tool_search") return "tool_search";
        return fallback;
    }

    private static double ComputeTopicMatchScore(string topic, string? englishTopic, string? title, string? text)
    {
        var keywords = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var src in new[] { topic, englishTopic })
        {
            if (string.IsNullOrWhiteSpace(src)) continue;
            foreach (var word in NormalizeKey(src).Split(' ', StringSplitOptions.RemoveEmptyEntries))
            {
                if (word.Length >= 3)
                    keywords.Add(word);
            }
        }

        if (keywords.Count == 0)
            return 0;

        var normTitle = NormalizeKey(title);
        var normText = NormalizeKey(text);

        int titleHits = keywords.Count(k => normTitle.Contains(k, StringComparison.OrdinalIgnoreCase));
        if (titleHits > 0)
            return titleHits >= 2 ? 42 : 34;

        int textHits = keywords.Count(k => normText.Contains(k, StringComparison.OrdinalIgnoreCase));
        if (textHits > 0)
            return 14;

        return -24;
    }

    private static SearchQueryPlan CreateFallbackSearchPlan(string topic, string? focusNote)
    {
        var enTopic = TranslateCommonTopicFallback(topic);
        return new SearchQueryPlan
        {
            EnglishTopic = enTopic,
            ArticlesGeneralTr = new List<string> { topic, $"{topic} felsefe", $"{topic} psikoloji" },
            ArticlesGeneralEn = new List<string> { enTopic, $"{enTopic} philosophy", $"{enTopic} psychology neuroscience" },
            ArticlesIslamicTr = new List<string> { $"{topic} İslam", $"{topic} ahlak", $"{topic} kelam" },
            ArticlesIslamicEn = new List<string> { $"{enTopic} Islamic philosophy", $"{enTopic} Islam theology", $"{enTopic} Ghazali" },
            VideosGeneralTr = new List<string> { $"{topic} nedir felsefe", $"{topic} psikoloji bilim", $"{topic} konferans söyleşi" },
            VideosGeneralEn = new List<string> { $"{enTopic} philosophy lecture", $"{enTopic} science psychology", $"{enTopic} explained documentary" },
            VideosIslamicTr = new List<string> { $"{topic} İslam", $"{topic} İslam'da", $"{topic} İslam ahlak kelam" },
            VideosIslamicEn = new List<string> { $"{enTopic} Islamic philosophy lecture", $"{enTopic} Islam ethics", $"{enTopic} lecture" }
        };
    }

    private static void EnsureNonEmptyLists(SearchQueryPlan target, SearchQueryPlan fallback)
    {
        if (target.ArticlesGeneralTr.Count == 0) target.ArticlesGeneralTr = fallback.ArticlesGeneralTr;
        if (target.ArticlesGeneralEn.Count == 0) target.ArticlesGeneralEn = fallback.ArticlesGeneralEn;
        if (target.ArticlesIslamicTr.Count == 0) target.ArticlesIslamicTr = fallback.ArticlesIslamicTr;
        if (target.ArticlesIslamicEn.Count == 0) target.ArticlesIslamicEn = fallback.ArticlesIslamicEn;
        if (target.VideosGeneralTr.Count == 0) target.VideosGeneralTr = fallback.VideosGeneralTr;
        if (target.VideosGeneralEn.Count == 0) target.VideosGeneralEn = fallback.VideosGeneralEn;
        if (target.VideosIslamicTr.Count == 0) target.VideosIslamicTr = fallback.VideosIslamicTr;
        if (target.VideosIslamicEn.Count == 0) target.VideosIslamicEn = fallback.VideosIslamicEn;
    }

    private static string TranslateCommonTopicFallback(string topic)
    {
        var lower = topic.ToLower(new CultureInfo("tr-TR")).Trim();
        if (lower.Contains("özgür irade")) return "free will";
        if (lower.Contains("vicdan")) return "conscience moral philosophy";
        if (lower.Contains("nedensellik")) return "causality determinism";
        if (lower.Contains("adalet")) return "justice philosophy";
        if (lower.Contains("yaratıcı") || lower.Contains("tanrı")) return "existence of god theology";
        return topic;
    }

    private static string BuildArticleDedupKey(AcademicSearchResultDto item)
    {
        if (!string.IsNullOrWhiteSpace(item.Doi))
            return $"doi:{item.Doi.Trim().ToLowerInvariant()}";
        if (!string.IsNullOrWhiteSpace(item.LandingPageUrl))
            return $"url:{item.LandingPageUrl.Trim().TrimEnd('/').ToLowerInvariant()}";
        return $"title:{NormalizeKey(item.Title)}";
    }

    private static string NormalizeKey(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return string.Empty;
        return Regex.Replace(text.Trim().ToLowerInvariant(), @"[^\p{L}\p{N}]+", " ", RegexOptions.CultureInvariant).Trim();
    }

    private static string SanitizeSlug(string slug)
    {
        var clean = slug.Trim().ToLowerInvariant()
            .Replace("ı", "i").Replace("İ", "i")
            .Replace("ş", "s").Replace("ğ", "g")
            .Replace("ü", "u").Replace("ö", "o").Replace("ç", "c");
        return SlugSanitizeRegex.Replace(clean, "-").Trim('-');
    }

    private static string MapProviderLabel(string source) => source.ToLowerInvariant() switch
    {
        "openalex" => "OpenAlex / DergiPark",
        "arxiv" => "arXiv",
        "wikipedia" => "Wikipedia",
        _ => source
    };

    private static string TrimSnippet(string? text, int maxLen)
    {
        if (string.IsNullOrWhiteSpace(text)) return string.Empty;
        var clean = Regex.Replace(text, @"\s+", " ", RegexOptions.CultureInvariant).Trim();
        return clean.Length <= maxLen ? clean : clean[..maxLen].TrimEnd() + "…";
    }

    private static string ShortError(string msg) =>
        msg.Length <= 80 ? msg : msg[..80] + "…";

    private static T? TryDeserializeJson<T>(string raw) where T : class
    {
        if (string.IsNullOrWhiteSpace(raw))
            return null;

        var cleaned = CodeFenceRegex.Replace(raw.Trim(), string.Empty).Trim();
        int firstBrace = cleaned.IndexOf('{');
        int lastBrace = cleaned.LastIndexOf('}');
        if (firstBrace < 0 || lastBrace <= firstBrace)
            return null;

        var jsonSlice = cleaned[firstBrace..(lastBrace + 1)];
        try
        {
            return JsonSerializer.Deserialize<T>(jsonSlice, JsonOptions);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private sealed class ScoutCandidate
    {
        public string Id { get; set; } = string.Empty;
        public string Format { get; set; } = "article";
        public string PerspectiveHint { get; set; } = PerspectiveGeneral;
        public string EraHint { get; set; } = "Guncel";
        public string Language { get; set; } = "tr";
        public string Title { get; set; } = string.Empty;
        public string AuthorsOrChannel { get; set; } = string.Empty;
        public string? YearOrDuration { get; set; }
        public int? Year { get; set; }
        public int? DurationSeconds { get; set; }
        public string? VenueOrPlatform { get; set; }
        public long? CitationOrViewCount { get; set; }
        public string? Url { get; set; }
        public string? PdfUrl { get; set; }
        public string? VideoId { get; set; }
        public string? Doi { get; set; }
        public string? ThumbnailUrl { get; set; }
        public string SourceProvider { get; set; } = "openalex";
        public bool HasFullTextPdf { get; set; }
        public bool IsImportable { get; set; } = true;
        public string DiscoveryOrigin { get; set; } = "tool_search";
        public double TopicMatchScore { get; set; }
        public string? SuggestedReason { get; set; }
        public string AbstractOrSnippet { get; set; } = string.Empty;
        public string FullAbstract { get; set; } = string.Empty;
    }

    private sealed class SearchQueryPlan
    {
        [JsonPropertyName("englishTopic")] public string EnglishTopic { get; set; } = string.Empty;
        [JsonPropertyName("articlesGeneralTr")] public List<string> ArticlesGeneralTr { get; set; } = new();
        [JsonPropertyName("articlesGeneralEn")] public List<string> ArticlesGeneralEn { get; set; } = new();
        [JsonPropertyName("articlesIslamicTr")] public List<string> ArticlesIslamicTr { get; set; } = new();
        [JsonPropertyName("articlesIslamicEn")] public List<string> ArticlesIslamicEn { get; set; } = new();
        [JsonPropertyName("videosGeneralTr")] public List<string> VideosGeneralTr { get; set; } = new();
        [JsonPropertyName("videosGeneralEn")] public List<string> VideosGeneralEn { get; set; } = new();
        [JsonPropertyName("videosIslamicTr")] public List<string> VideosIslamicTr { get; set; } = new();
        [JsonPropertyName("videosIslamicEn")] public List<string> VideosIslamicEn { get; set; } = new();
    }

    private sealed class IndependentScoutPlan
    {
        [JsonPropertyName("summary")] public string Summary { get; set; } = string.Empty;
        [JsonPropertyName("keyThinkers")] public List<string> KeyThinkers { get; set; } = new();
        [JsonPropertyName("recommendedArticles")] public List<IndependentArticleSuggestion> RecommendedArticles { get; set; } = new();
        [JsonPropertyName("recommendedVideoTopics")] public List<IndependentVideoSuggestion> RecommendedVideoTopics { get; set; } = new();
    }

    private sealed class IndependentArticleSuggestion
    {
        [JsonPropertyName("title")] public string Title { get; set; } = string.Empty;
        [JsonPropertyName("author")] public string? Author { get; set; }
        [JsonPropertyName("perspective")] public string? Perspective { get; set; }
        [JsonPropertyName("era")] public string? Era { get; set; }
        [JsonPropertyName("language")] public string? Language { get; set; }
        [JsonPropertyName("searchQuery")] public string? SearchQuery { get; set; }
        [JsonPropertyName("tdvSlug")] public string? TdvSlug { get; set; }
        [JsonPropertyName("sepSlug")] public string? SepSlug { get; set; }
        [JsonPropertyName("reason")] public string Reason { get; set; } = string.Empty;
    }

    private sealed class IndependentVideoSuggestion
    {
        [JsonPropertyName("title")] public string Title { get; set; } = string.Empty;
        [JsonPropertyName("speakerOrChannel")] public string? SpeakerOrChannel { get; set; }
        [JsonPropertyName("perspective")] public string? Perspective { get; set; }
        [JsonPropertyName("era")] public string? Era { get; set; }
        [JsonPropertyName("language")] public string? Language { get; set; }
        [JsonPropertyName("searchQuery")] public string? SearchQuery { get; set; }
        [JsonPropertyName("reason")] public string Reason { get; set; } = string.Empty;
    }

    private sealed class CuratorOutput
    {
        [JsonPropertyName("researchSummary")] public string ResearchSummary { get; set; } = string.Empty;
        [JsonPropertyName("keyThinkers")] public List<string> KeyThinkers { get; set; } = new();
        [JsonPropertyName("selections")] public List<CuratorSelection> Selections { get; set; } = new();
    }

    private sealed class CuratorSelection
    {
        [JsonPropertyName("id")] public string Id { get; set; } = string.Empty;
        [JsonPropertyName("perspective")] public string? Perspective { get; set; }
        [JsonPropertyName("era")] public string? Era { get; set; }
        [JsonPropertyName("origin")] public string? Origin { get; set; }
        [JsonPropertyName("reason")] public string Reason { get; set; } = string.Empty;
    }
}
