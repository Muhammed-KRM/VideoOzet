using System;

namespace VideoOzet.Business.Events;

public class TranslateSourceRequestedEvent
{
    public Guid EgitimId { get; set; }
    public Guid KaynakId { get; set; }
    public string KaynakTipi { get; set; } = "dokuman"; // "dokuman" veya "video"
    public bool ForceRetranslate { get; set; } = false;
}
