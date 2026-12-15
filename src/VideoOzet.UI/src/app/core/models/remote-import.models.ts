export type KaynakPlatformValue =
  | 'Yerel'
  | 'YouTube'
  | 'DirectUrl'
  | 'CustomApiManifest'
  | 0
  | 1
  | 2
  | 3;

export type UzaktanAlimModuValue =
  | 'AkilliTranskriptOncelikli'
  | 'DogrudanSesStt'
  | 0
  | 1;

export type VideoIslemDurumuValue =
  | 'Bekliyor'
  | 'SesAyristirmaBasladi'
  | 'SesAyristirmaTamamlandi'
  | 'SttBasladi'
  | 'SttTamamlandi'
  | 'OzetlemeBasladi'
  | 'OzetlemeTamamlandi'
  | 'IndekslemeBasladi'
  | 'Tamamlandi'
  | 'Hata'
  | 'Indiriliyor'
  | 0
  | 1
  | 2
  | 3
  | 4
  | 5
  | 6
  | 7
  | 8
  | 9
  | 10;

export type YouTubeDurationFilter = 'any' | 'medium' | 'long';

export interface YouTubeSearchItemDto {
  videoId: string;
  baslik: string;
  kanalAdi: string;
  kanalId?: string | null;
  thumbnailUrl: string;
  sureSaniye?: number | null;
  sureMetni: string;
  yayinTarihi?: string | null;
  goruntulenmeSayisi?: number | null;
  aciklama?: string | null;
  kaynakUrl: string;
}

export interface YouTubeSearchResponseDto {
  items: YouTubeSearchItemDto[];
  kullanilanKaynak: string;
  kotaAsildiMi: boolean;
  uyariMesaji?: string | null;
}

export interface YouTubeVideoDetailDto {
  videoId: string;
  baslik: string;
  aciklama: string;
  kanalAdi: string;
  kanalId?: string | null;
  thumbnailUrl: string;
  sureSaniye?: number | null;
  sureMetni: string;
  yayinTarihi?: string | null;
  goruntulenmeSayisi?: number | null;
  manuelAltyaziDilleri: string[];
  otomatikAltyaziDilleri: string[];
  ilgiliVideolar: YouTubeSearchItemDto[];
  kaynakUrl: string;
}

export interface RemoteVideoMetadataDto {
  disKaynakId: string;
  baslik: string;
  kaynakUrl: string;
  kaynakPlatform: KaynakPlatformValue;
  kanalAdi?: string | null;
  thumbnailUrl?: string | null;
  sureSaniye?: number | null;
  transcriptUrl?: string | null;
  altyaziMevcutMu: boolean;
  mevcutAltyaziDilleri: string[];
  zatenEgitimdeVarMi: boolean;
  drmKorumaliMi?: boolean;
  hataMesaji?: string | null;
}

export interface InspectRemoteUrlRequestDto {
  url: string;
  bearerToken?: string | null;
}

export interface InspectRemoteUrlResponseDto {
  items: RemoteVideoMetadataDto[];
  errors: string[];
}

export interface RemoteImportItemRequestDto {
  kaynakUrl: string;
  baslik?: string | null;
  disKaynakId?: string | null;
  kaynakPlatform: KaynakPlatformValue;
  kanalAdi?: string | null;
  thumbnailUrl?: string | null;
  sureSaniye?: number | null;
  transcriptUrl?: string | null;
}

export interface ImportRemoteVideosRequestDto {
  items: RemoteImportItemRequestDto[];
  alimModu: UzaktanAlimModuValue;
  kullanimTuru: number | string;
  indekslemeTuru: number | string;
  tercihEdilenDil?: string;
  bearerToken?: string | null;
}

export interface VideoItem {
  id: string;
  egitimId: string;
  baslik: string;
  dosyaYolu: string;
  transkript?: string | null;
  ozet?: string | null;
  islemDurumu: VideoIslemDurumuValue;
  kullanimTuru: number | string;
  indekslemeTuru: number | string;
  orijinalDil?: string | null;
  sttModel?: string | null;
  transkriptKaliteSkoru?: number | null;
  transkriptKaynakNotu?: string | null;
  kaynakPlatform?: KaynakPlatformValue;
  kaynakUrl?: string | null;
  disKaynakId?: string | null;
  kanalAdi?: string | null;
  thumbnailUrl?: string | null;
  alimModu?: UzaktanAlimModuValue;
  olusturmaTarihi: string;
  sonAsama?: string | null;
  mesaj?: string | null;
  hataMesaji?: string | null;
  yuzde?: number | null;
  mevcutAdim?: number | null;
  toplamAdim?: number | null;
  takiliMi?: boolean;
  takilmaNedeni?: string | null;
  sonGuncellemeTarihi?: string | null;
  tip?: 'video' | 'dokuman';
  durum?: string | null;
}

export interface ImportRemoteVideosResponseDto {
  eklenenVideolar: VideoItem[];
  atlananDuplicateIdler: string[];
  hatalar: string[];
  mesaj: string;
}

export interface AcademicSearchResult {
  id: string;
  source: 'openalex' | 'arxiv' | 'wikipedia' | string;
  title: string;
  authors: string[];
  year?: number | null;
  venue?: string | null;
  citationCount?: number | null;
  language: string;
  abstract: string;
  doi?: string | null;
  landingPageUrl?: string | null;
  pdfUrl?: string | null;
  isOpenAccess: boolean;
  hasFullTextPdf: boolean;
}

export interface AcademicSearchResponse {
  query: string;
  source: string;
  totalCount: number;
  items: AcademicSearchResult[];
}

export interface AcademicImportItem {
  title: string;
  authors?: string[];
  year?: number | null;
  venue?: string | null;
  doi?: string | null;
  pdfUrl?: string | null;
  landingPageUrl?: string | null;
  abstract?: string | null;
  source: string;
  language: string;
}

export interface AcademicImportRequest {
  items: AcademicImportItem[];
  kullanimTuru: number;
  indekslemeTuru: number;
}

export interface WebArticleImportRequest {
  urls: string[];
  kullanimTuru: number;
  indekslemeTuru: number;
}

export interface AcademicImportedEntry {
  dokumanId: string;
  title: string;
  format: string;
  method: string;
  sourceUrl?: string | null;
}

export interface AcademicImportOutcome {
  importedCount: number;
  failedCount: number;
  imported: AcademicImportedEntry[];
  errors: string[];
}

export interface SourceScoutRequest {
  topic: string;
  focusNote?: string | null;
  includeGeneralScientific: boolean;
  includeIslamicThought: boolean;
  includeArticles: boolean;
  includeVideos: boolean;
  includeTurkish: boolean;
  includeForeign: boolean;
  maxItemsPerBucket?: number;
}

export interface ScoutedSourceItem {
  id: string;
  format: 'article' | 'video' | string;
  perspective: 'general_scientific' | 'islamic_thought' | string;
  era: 'Klasik' | 'YakinDonem' | 'Guncel' | string;
  language: string;
  title: string;
  authorsOrChannel: string;
  yearOrDuration?: string | null;
  year?: number | null;
  durationSeconds?: number | null;
  venueOrPlatform?: string | null;
  citationOrViewCount?: number | null;
  url?: string | null;
  pdfUrl?: string | null;
  videoId?: string | null;
  doi?: string | null;
  thumbnailUrl?: string | null;
  sourceProvider: string;
  hasFullTextPdf: boolean;
  isImportable: boolean;
  discoveryOrigin: 'tool_search' | 'ai_knowledge' | 'both_verified' | string;
  curatorReason: string;
  abstractOrSnippet: string;
}

export interface SourceScoutResponse {
  topic: string;
  researchSummary: string;
  keyThinkers: string[];
  usedLlmForPlanning: boolean;
  usedLlmForIndependentScout: boolean;
  usedLlmForCuration: boolean;
  totalToolCandidatesScanned: number;
  warnings: string[];
  articlesGeneral: ScoutedSourceItem[];
  articlesIslamic: ScoutedSourceItem[];
  videosGeneral: ScoutedSourceItem[];
  videosIslamic: ScoutedSourceItem[];
}

export interface ScoutBulkImportRequest {
  articles: AcademicImportItem[];
  webUrls: string[];
  videos: RemoteImportItemRequestDto[];
  videoAlimModu: number;
  kullanimTuru: number;
  indekslemeTuru: number;
}

export interface ScoutBulkImportOutcome {
  importedArticlesCount: number;
  importedVideosCount: number;
  skippedDuplicateVideosCount: number;
  failedCount: number;
  importedTitles: string[];
  errors: string[];
}
