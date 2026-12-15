using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using VideoOzet.Business.DTOs;
using VideoOzet.Business.Helpers;
using VideoOzet.Business.Interfaces;

namespace VideoOzet.Business.Services;

/// <summary>
/// Planlama brifini ve üslup direktiflerini RAG araması, planlayıcı ve bölüm senaryo üretimiyle uyumlu hale getirir.
/// </summary>
public class PlanningBriefAssistantService : IPlanningBriefAssistantService
{
    private const int SplitTimeoutSeconds = 25;
    private const int QueryExtractTimeoutSeconds = 20;
    private const int SuggestDirectiveTimeoutSeconds = 30;
    private const int MaxRagQueries = 14;

    private static readonly Regex MetaLineRegex = new(
        @"^(?:#{1,4}\s*)?(?:rol\s+ve\s+görev|görevim|çıktı\s+formatı|format\s+kuralı|bölümleme\s*,?\s*süre|önce\s+bölümleme\s+gerekçesini|youtube\s+algoritmas|sen\s+üst\s+düzey)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex ToneSectionHeaderRegex = new(
        @"^(?:#{1,4}\s*)?(?:\d+\.\s*)?(?:üslup|ton\s+ve\s+üslup|anlatı\s+kalitesi|sunum\s+ve\s+üslup|kaynak\s+kullanım\s+kuralları|çift\s+izlenebilirlik)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex BriefSectionHeaderRegex = new(
        @"^(?:#{1,4}\s*)?(?:\d+\.\s*)?(?:ana\s+konu|ana\s+eksen|1\.\s*kısım|2\.\s*kısım|kapsam|karşılaştırma|nihai\s+tez|içerik)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly string[] MetaNoiseWords =
    {
        "youtube", "algoritma", "algoritması", "algoritmasından", "retention", "hook", "climax", "payoff",
        "senarist", "senaristi", "editör", "editörüsün", "mimar", "mimarısın", "belgesel", "video-essay",
        "videoya", "video", "videolar", "videonun", "bölüm", "bölüme", "bölümleme", "dakika", "süre",
        "dakikasında", "ağırlık", "üslup", "vaaz", "polemik", "sadece json", "json", "prompter",
        "ekrana kilitleyen", "izleyici", "izlenebilirlik", "seri bütünlüğü", "bağımsız izlenebilirlik"
    };

    private static readonly HashSet<string> MetaNoiseWordSet = new(MetaNoiseWords, StringComparer.OrdinalIgnoreCase);

    private readonly ISynthesisProvider _synthesisProvider;
    private readonly ILogger<PlanningBriefAssistantService>? _logger;

    public PlanningBriefAssistantService(
        ISynthesisProvider synthesisProvider,
        ILogger<PlanningBriefAssistantService>? logger = null)
    {
        _synthesisProvider = synthesisProvider ?? throw new ArgumentNullException(nameof(synthesisProvider));
        _logger = logger;
    }

    public async Task<SplitPromptFieldsDto> SplitRawPromptIntoFieldsAsync(string rawPrompt, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(rawPrompt))
            return new SplitPromptFieldsDto();

        var trimmed = rawPrompt.Trim();
        var prompt = $$"""
            Sen bir editoryal prompt ayrıştırıcısısın. Kullanıcının başka bir yapay zekâya yazdığı uzun video serisi promptunu sistemimizin 3 form alanına temiz biçimde ayıracaksın:

            1. `odak`: Serinin kısa, net ana konusu / başlığı (en fazla ~120 karakter; örn: "Adl-i İlahi (İlahi Adalet)").
            2. `planlamaBrifi`: Serinin içerik mimarisi, ana eksenleri, kaynak/düşünür ağırlıkları, incelenecek dinler/felsefeler/ekoller, karşılaştırma kurgusu ve savunulacak nihai tez. (Markdown başlık ve maddelerini koru.)
            3. `ekTonTalimati`: Anlatım dili, üslup, steelman adalet ilkesi, düşünürleri diyalog halinde konuşturma, seri + bağımsız izlenebilirlik ve kaynak sadakati kuralları.

            KRİTİK TEMİZLİK KURALI:
            - "ROL VE GÖREV: Sen üst düzey bir belgesel senaristisin...", "Önce bölümleme gerekçesini sun", "Sadece JSON döndür", "Kaç video olacağına sen karar ver" gibi bizim sistem şemamızla çakışabilecek meta-rol ve format direktiflerini AYIKLA.
            - Ancak kullanıcının içerik kapsamı, eksen dağılımı, düşünür listesi, karşılaştırma talimatları ve üslup beklentilerinden HİÇBİRİNİ kaybetme.

            HAM PROMPT:
            {{trimmed}}

            SADECE geçerli bir saf JSON objesi döndür (```json kod bloğu veya açıklama ekleme):
            {
              "odak": "...",
              "planlamaBrifi": "...",
              "ekTonTalimati": "..."
            }
            """;

        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(SplitTimeoutSeconds));

            var rawResponse = await _synthesisProvider.AskStudioQuestionAsync(prompt, timeoutCts.Token);
            if (!IsMockOrEmptyResponse(rawResponse))
            {
                var doc = LlmJson.Deserialize<JsonElement>(rawResponse);
                if (doc.ValueKind == JsonValueKind.Object)
                {
                    var odak = ReadCaseInsensitiveString(doc, "odak");
                    var brif = ReadCaseInsensitiveString(doc, "planlamaBrifi");
                    var ton = ReadCaseInsensitiveString(doc, "ekTonTalimati");

                    if (!string.IsNullOrWhiteSpace(brif) || !string.IsNullOrWhiteSpace(odak))
                    {
                        var fallback = SplitDeterministic(trimmed);
                        return new SplitPromptFieldsDto
                        {
                            Odak = !string.IsNullOrWhiteSpace(odak) ? odak.Trim() : fallback.Odak,
                            PlanlamaBrifi = !string.IsNullOrWhiteSpace(brif) ? brif.Trim() : fallback.PlanlamaBrifi,
                            EkTonTalimati = !string.IsNullOrWhiteSpace(ton) ? ton.Trim() : fallback.EkTonTalimati
                        };
                    }
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "Prompt alanlara ayrıştırılırken LLM çağrısı başarısız oldu, deterministik ayrıştırıcıya dönülüyor.");
        }

        return SplitDeterministic(trimmed);
    }

    public async Task<IReadOnlyList<string>> ExtractRagSearchQueriesAsync(
        string? odak,
        string? planlamaBrifi,
        IReadOnlyCollection<string>? courseLanguages = null,
        CancellationToken ct = default)
    {
        var deterministic = ExtractDeterministicQueries(odak, planlamaBrifi);
        if (string.IsNullOrWhiteSpace(planlamaBrifi))
        {
            return deterministic;
        }

        var langList = (courseLanguages ?? Array.Empty<string>())
            .Where(l => !string.IsNullOrWhiteSpace(l))
            .Select(l => l.Trim().ToLowerInvariant())
            .Distinct()
            .ToList();

        bool hasForeign = langList.Any(l => !string.Equals(l, "tr", StringComparison.OrdinalIgnoreCase));
        var langNote = hasForeign
            ? $"Kaynak havuzunda şu diller de var: {string.Join(", ", langList)}. Yabancı kaynaklarla eşleşmesi için kritik kavram ve düşünür isimlerinin İngilizce/özgün karşılıklarını da ekle."
            : "Sorguları Türkçe kavramsal arama için üret.";

        var compactBrief = planlamaBrifi.Trim();
        if (compactBrief.Length > 6000)
            compactBrief = compactBrief[..6000];

        var prompt = $$"""
            Sen hibrit vektör + kelime (RAG) arama sorgusu çıkarıcısısın.
            Aşağıdaki kullanıcı odak konusu ve araştırma/planlama brifinden; "senarist, belgesel, YouTube, retention, hook, %70 ağırlık, iki ana eksen, üslup, vaaz, bölüm sayısı, süre" gibi prodüksiyon/yapı jargonu kelimelerini tamamen TEMİZLEYEREK, arşivdeki kitap/makale/derslerden doğrudan ilgili pasajları çekecek **8 ile 14 arasında saf kavramsal arama sorgusu** üret.

            ODAK KONU: {{(string.IsNullOrWhiteSpace(odak) ? "(Belirtilmedi)" : odak.Trim())}}
            DİL NOTU: {{langNote}}

            ARAŞTIRMA VE PLANLAMA BRİFİ:
            {{compactBrief}}

            SADECE geçerli bir saf JSON objesi döndür:
            {
              "queries": [
                "kısa kavramsal arama sorgusu 1",
                "kısa kavramsal arama sorgusu 2"
              ]
            }
            """;

        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(QueryExtractTimeoutSeconds));

            var rawResponse = await _synthesisProvider.AskStudioQuestionAsync(prompt, timeoutCts.Token);
            if (!IsMockOrEmptyResponse(rawResponse))
            {
                var doc = LlmJson.Deserialize<JsonElement>(rawResponse);
                if (doc.ValueKind == JsonValueKind.Object)
                {
                    var extracted = ReadCaseInsensitiveStringArray(doc, "queries");
                    if (extracted.Count > 0)
                    {
                        var merged = new List<string>();
                        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                        if (!string.IsNullOrWhiteSpace(odak) && seen.Add(odak.Trim()))
                            merged.Add(odak.Trim());

                        foreach (var q in extracted)
                        {
                            var cleaned = StripMetaNoise(q);
                            if (cleaned.Length >= 4 && seen.Add(cleaned))
                                merged.Add(cleaned);
                            if (merged.Count >= MaxRagQueries)
                                break;
                        }

                        if (merged.Count > 0)
                            return merged;
                    }
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "Planlama brifinden RAG sorgu çıkarımı başarısız oldu, deterministik sorgulara dönülüyor.");
        }

        return deterministic;
    }

    public async Task<string> SuggestEpisodeProductionDirectiveAsync(
        string? odak,
        string? planlamaBrifi,
        string? ekTonTalimati,
        string? hedefKitle,
        IReadOnlyList<SuggestedDirectiveEpisodeSummaryDto> episodes,
        CancellationToken ct = default)
    {
        var epList = episodes ?? Array.Empty<SuggestedDirectiveEpisodeSummaryDto>();
        var epSb = new StringBuilder();
        foreach (var ep in epList.OrderBy(e => e.BolumNo).Take(16))
        {
            var topics = ep.Konular != null && ep.Konular.Count > 0
                ? string.Join(", ", ep.Konular.Take(5))
                : string.Empty;
            epSb.AppendLine($"- Bölüm {ep.BolumNo} (~{ep.HedefSureDk} dk): {ep.CalismaBasligi} | Ana Fikir: {Truncate(ep.AnaFikir, 220)} | Konular: {Truncate(topics, 200)}");
        }

        var compactBrief = Truncate(planlamaBrifi?.Trim() ?? string.Empty, 4500);
        var prompt = $$"""
            Sen kıdemli bir belgesel / video-essay seri yapımcısı ve baş editörüsün.
            Kullanıcı seri planını oluşturdu. Şimdi serideki bölümlerin **Araştırma Özeti** ve **Prompter/Çekim Video Planı** dökümanlarını üretecek yapay zekâya verilecek olan **"Video Üretim Direktifi"** kutusu için kullanıcıya hazır, düzenlenebilir, nokta atışı bir öneri yazacaksın.

            AMAÇ:
            - Kullanıcının odak konusunu, araştırma/planlama brifini, ek ton talebini ve ortaya çıkan bölüm haritasını birlikte düşün.
            - Tüm bölümlerin hem akademik araştırma özetini hem prompter konuşma metnini üretirken yapay zekânın uyması gereken **5–7 maddelik somut, uygulanabilir, net bir Türkçe üretim direktifi** oluştur.
            - Vaaz dili yerine entelektüel belgesel/video-essay ritmi, kaynak sadakati, karşılaştırmalı diyalog kurgusu, açılış kancası ve seri + bağımsız izlenebilirlik dengesini kullanıcının konusuna özel biçimde tarif et.

            SERİ BİLGİLERİ:
            - Ana Konu / Odak: {{(string.IsNullOrWhiteSpace(odak) ? "Genel Seri" : odak.Trim())}}
            - Hedef Kitle: {{(string.IsNullOrWhiteSpace(hedefKitle) ? "Genel" : hedefKitle.Trim())}}
            - Ek Ton Talimatı: {{(string.IsNullOrWhiteSpace(ekTonTalimati) ? "(Belirtilmedi)" : ekTonTalimati.Trim())}}
            - Araştırma ve Planlama Brifi:
            {{(string.IsNullOrWhiteSpace(compactBrief) ? "(Belirtilmedi)" : compactBrief)}}

            OLUŞTURULAN BÖLÜM HARİTASI ({{epList.Count}} Bölüm):
            {{(epSb.Length > 0 ? epSb.ToString().Trim() : "(Henüz bölüm özetleri yok)")}}

            SADECE geçerli bir saf JSON objesi döndür (```json sarmalaması olmadan):
            {
              "onerilenUretimTalimati": "1) ...\n2) ...\n3) ..."
            }
            """;

        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(SuggestDirectiveTimeoutSeconds));

            var rawResponse = await _synthesisProvider.AskStudioQuestionAsync(prompt, timeoutCts.Token);
            if (!IsMockOrEmptyResponse(rawResponse))
            {
                var doc = LlmJson.Deserialize<JsonElement>(rawResponse);
                if (doc.ValueKind == JsonValueKind.Object)
                {
                    var suggested = ReadCaseInsensitiveString(doc, "onerilenUretimTalimati");
                    if (!string.IsNullOrWhiteSpace(suggested))
                        return suggested.Trim();
                }

                var trimmedRaw = rawResponse.Trim();
                if (!trimmedRaw.StartsWith("{", StringComparison.Ordinal) &&
                    !trimmedRaw.StartsWith("[", StringComparison.Ordinal) &&
                    trimmedRaw.Length >= 80)
                {
                    return trimmedRaw;
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "Üretim direktifi önerisi oluşturulurken LLM çağrısı başarısız oldu, deterministik öneriye dönülüyor.");
        }

        return BuildDeterministicProductionDirective(odak, planlamaBrifi, ekTonTalimati, hedefKitle, epList);
    }

    public static SplitPromptFieldsDto SplitDeterministic(string rawPrompt)
    {
        if (string.IsNullOrWhiteSpace(rawPrompt))
            return new SplitPromptFieldsDto();

        var lines = rawPrompt.Replace("\r\n", "\n").Split('\n');
        var briefLines = new List<string>();
        var toneLines = new List<string>();

        bool inMetaIntro = false;
        bool inToneSection = false;
        string detectedOdak = string.Empty;

        var quotedMatch = Regex.Match(rawPrompt, @"\*\*""([^""]{3,120})""\*\*|""([^""]{4,100})""");
        if (quotedMatch.Success)
        {
            var q = !string.IsNullOrWhiteSpace(quotedMatch.Groups[1].Value)
                ? quotedMatch.Groups[1].Value
                : quotedMatch.Groups[2].Value;
            if (!string.IsNullOrWhiteSpace(q))
                detectedOdak = q.Trim();
        }

        foreach (var rawLine in lines)
        {
            var trimmed = rawLine.Trim();

            if (MetaLineRegex.IsMatch(trimmed))
            {
                inMetaIntro = true;
                inToneSection = false;
                continue;
            }

            if (ToneSectionHeaderRegex.IsMatch(trimmed))
            {
                inToneSection = true;
                inMetaIntro = false;
                toneLines.Add(rawLine);
                continue;
            }

            if (BriefSectionHeaderRegex.IsMatch(trimmed))
            {
                inMetaIntro = false;
                inToneSection = false;
            }

            if (inMetaIntro)
            {
                if (string.IsNullOrWhiteSpace(trimmed) || trimmed == "---")
                    inMetaIntro = false;
                continue;
            }

            if (inToneSection)
            {
                if (trimmed == "---")
                {
                    inToneSection = false;
                    continue;
                }
                toneLines.Add(rawLine);
            }
            else
            {
                briefLines.Add(rawLine);
            }
        }

        var cleanBrief = string.Join("\n", briefLines).Trim();
        var cleanTone = string.Join("\n", toneLines).Trim();

        if (string.IsNullOrWhiteSpace(detectedOdak))
        {
            var firstMeaningful = briefLines
                .Select(l => Regex.Replace(l.Trim(), @"^[#*\->\d.\s]+", string.Empty).Trim())
                .FirstOrDefault(l => l.Length >= 4);
            detectedOdak = Truncate(firstMeaningful ?? string.Empty, 120);
        }

        if (string.IsNullOrWhiteSpace(cleanBrief))
            cleanBrief = rawPrompt.Trim();

        return new SplitPromptFieldsDto
        {
            Odak = detectedOdak,
            PlanlamaBrifi = cleanBrief,
            EkTonTalimati = cleanTone
        };
    }

    public static IReadOnlyList<string> ExtractDeterministicQueries(string? odak, string? planlamaBrifi)
    {
        var results = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (!string.IsNullOrWhiteSpace(odak))
        {
            var cleanOdak = odak.Trim();
            if (seen.Add(cleanOdak))
                results.Add(cleanOdak);
        }

        if (string.IsNullOrWhiteSpace(planlamaBrifi))
            return results;

        var lines = planlamaBrifi.Replace("\r\n", "\n").Split('\n');
        foreach (var rawLine in lines)
        {
            var trimmed = rawLine.Trim();
            if (trimmed.Length < 4 || MetaLineRegex.IsMatch(trimmed))
                continue;

            var clean = Regex.Replace(trimmed, @"[*_`#\[\]]+", " ");
            clean = Regex.Replace(clean, @"^\s*(?:[-•+]|\d+[.)])\s*", string.Empty);
            clean = StripMetaNoise(clean);

            if (clean.Length < 6)
                continue;

            if (clean.Length > 180)
            {
                var subClauses = Regex.Split(clean, @"[;:—|]+")
                    .Select(s => s.Trim())
                    .Where(s => s.Length >= 8 && s.Length <= 160);
                foreach (var sub in subClauses)
                {
                    if (seen.Add(sub))
                        results.Add(sub);
                    if (results.Count >= MaxRagQueries)
                        return results;
                }
            }
            else if (seen.Add(clean))
            {
                results.Add(clean);
            }

            if (results.Count >= MaxRagQueries)
                return results;
        }

        return results;
    }

    public static string BuildDeterministicProductionDirective(
        string? odak,
        string? planlamaBrifi,
        string? ekTonTalimati,
        string? hedefKitle,
        IReadOnlyList<SuggestedDirectiveEpisodeSummaryDto>? episodes)
    {
        var topic = string.IsNullOrWhiteSpace(odak) ? "Seri konusu" : odak.Trim();
        var audience = string.IsNullOrWhiteSpace(hedefKitle) ? "Genel" : hedefKitle.Trim();
        int epCount = episodes?.Count ?? 0;

        var sb = new StringBuilder();
        sb.AppendLine($"1. Konu ve Tez Odağı: \"{topic}\" ekseninde ({audience} izleyici profiline uygun) her bölümde temel kavramsal tezi somut argümanlar ve neden-sonuç zinciriyle işle.");
        if (!string.IsNullOrWhiteSpace(planlamaBrifi))
            sb.AppendLine("2. Karşılaştırma ve Kaynak Dengesi: Planlama brifinde belirtilen birincil düşünür ve eser omurgasını merkezde tut; farklı dinler, ekoller veya eleştirilerle yüzleşirken tek yönlü özet yerine karşılıklı diyalog ve dürüst (steelman) karşılaştırmalar kur.");
        else
            sb.AppendLine("2. Kaynak Derinliği: Her bölümde atanan temel kaynakları ve düşünür görüşlerini yüzeyselleştirmeden, orijinal kavramlarıyla ve somut vaka/örneklerle açıkla.");

        sb.AppendLine("3. Anlatım Tonu ve Prompter Ritim: Vaaz veya ders notu üslubundan kaçın; merak uyandıran güçlü bir açılış kancası, soru → gerilim → çoklu perspektif → sentez akışıyla belgesel / video-essay ritmi koru.");
        if (!string.IsNullOrWhiteSpace(ekTonTalimati))
            sb.AppendLine($"4. Özel Üslup Kuralı: {Truncate(ekTonTalimati.Trim(), 240)}");
        else
            sb.AppendLine("4. Çift İzlenebilirlik: Her bölüm seri içi devir defteriyle önceki bölümün bıraktığı soruyu devralsın; aynı zamanda tek başına tıklandığında da bağımsız anlaşılacak kavramsal özet sunsun.");

        sb.AppendLine($"5. Bütçe ve Görsel Kurgu ({(epCount > 0 ? $"{epCount} bölümlük seri" : "seri")}): Prompter konuşma metnini bölümün hedef dakika bütçesine tam sığdır; her kritik kavramsal dönüşümde metni boğmayan kısa alt yazı/şema/B-roll yönergeleri ekle ve kaynakta olmayan hiçbir bilgi/oran uydurma.");
        return sb.ToString().Trim();
    }

    private static string StripMetaNoise(string input)
    {
        if (string.IsNullOrWhiteSpace(input))
            return string.Empty;

        var withoutPercents = Regex.Replace(input, @"%\s*\d+(?:\s*[-–]\s*\d+)?", " ");
        var tokens = Regex.Split(withoutPercents, @"\s+")
            .Where(t => !string.IsNullOrWhiteSpace(t))
            .Where(t =>
            {
                var bare = t.Trim(',', '.', ';', ':', '(', ')', '"', '\'', '!', '?');
                return !MetaNoiseWordSet.Contains(bare);
            });

        return Regex.Replace(string.Join(" ", tokens), @"\s{2,}", " ").Trim(' ', '-', '•', ':', ';', ',');
    }

    private static bool IsMockOrEmptyResponse(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return true;

        return raw.Contains("[Mock", StringComparison.OrdinalIgnoreCase)
            || raw.Contains("Mock Özet", StringComparison.OrdinalIgnoreCase)
            || raw.Contains("Mock Baslik", StringComparison.OrdinalIgnoreCase);
    }

    private static string ReadCaseInsensitiveString(JsonElement obj, string propertyName)
    {
        foreach (var prop in obj.EnumerateObject())
        {
            if (string.Equals(prop.Name, propertyName, StringComparison.OrdinalIgnoreCase))
            {
                return prop.Value.ValueKind == JsonValueKind.String
                    ? (prop.Value.GetString() ?? string.Empty)
                    : prop.Value.ToString();
            }
        }
        return string.Empty;
    }

    private static List<string> ReadCaseInsensitiveStringArray(JsonElement obj, string propertyName)
    {
        var list = new List<string>();
        foreach (var prop in obj.EnumerateObject())
        {
            if (string.Equals(prop.Name, propertyName, StringComparison.OrdinalIgnoreCase) &&
                prop.Value.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in prop.Value.EnumerateArray())
                {
                    var s = item.ValueKind == JsonValueKind.String ? item.GetString() : item.ToString();
                    if (!string.IsNullOrWhiteSpace(s))
                        list.Add(s.Trim());
                }
                break;
            }
        }
        return list;
    }

    private static string Truncate(string value, int maxLen)
    {
        if (string.IsNullOrEmpty(value) || value.Length <= maxLen)
            return value;
        return value[..maxLen].TrimEnd() + "...";
    }
}
