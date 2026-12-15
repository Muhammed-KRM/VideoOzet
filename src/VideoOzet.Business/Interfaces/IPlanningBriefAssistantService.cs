using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using VideoOzet.Business.DTOs;

namespace VideoOzet.Business.Interfaces;

/// <summary>
/// Kullanıcının ham planlama promptunu yapılandırılmış alanlara ayıran,
/// araştırma brifinden temiz RAG arama sorguları çıkaran ve oluşan seri haritasına göre
/// video dökümanı üretim direktifi öneren yardımcı servis sözleşmesi.
/// </summary>
public interface IPlanningBriefAssistantService
{
    Task<SplitPromptFieldsDto> SplitRawPromptIntoFieldsAsync(string rawPrompt, CancellationToken ct = default);

    Task<IReadOnlyList<string>> ExtractRagSearchQueriesAsync(
        string? odak,
        string? planlamaBrifi,
        IReadOnlyCollection<string>? courseLanguages = null,
        CancellationToken ct = default);

    Task<string> SuggestEpisodeProductionDirectiveAsync(
        string? odak,
        string? planlamaBrifi,
        string? ekTonTalimati,
        string? hedefKitle,
        IReadOnlyList<SuggestedDirectiveEpisodeSummaryDto> episodes,
        CancellationToken ct = default);

    Task<SuggestEpisodeEditResponseDto> SuggestEpisodeEditAsync(
        string? courseTopic,
        string? toneInstruction,
        SuggestEpisodeEditRequestDto request,
        CancellationToken ct = default)
        => throw new System.NotSupportedException("Bölüm düzenleme önerisi desteklenmiyor.");
}
