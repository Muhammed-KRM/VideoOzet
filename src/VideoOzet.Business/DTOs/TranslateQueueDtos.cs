using System;

namespace VideoOzet.Business.DTOs;

public sealed record TranslateSingleResultDto(
    bool KuyrugaAlindi,
    string Tip,
    Guid Id,
    string Mesaj);

public sealed record TranslateBatchResultDto(
    int KuyrugaAlinanToplam,
    int KuyrugaAlinanDokumanSayisi,
    int KuyrugaAlinanVideoSayisi,
    string Mesaj);
