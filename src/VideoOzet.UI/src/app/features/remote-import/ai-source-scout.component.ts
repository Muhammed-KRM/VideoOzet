import { Component, EventEmitter, Input, Output, inject } from '@angular/core';
import { CommonModule } from '@angular/common';
import { FormsModule } from '@angular/forms';
import { firstValueFrom } from 'rxjs';
import { ApiService } from '../../core/services/api.service';
import {
  AcademicImportItem,
  RemoteImportItemRequestDto,
  ScoutBulkImportOutcome,
  ScoutedSourceItem,
  SourceScoutResponse
} from '../../core/models/remote-import.models';

@Component({
  selector: 'app-ai-source-scout',
  standalone: true,
  imports: [CommonModule, FormsModule],
  templateUrl: './ai-source-scout.component.html'
})
export class AiSourceScoutComponent {
  @Input() egitimId!: string;
  @Input() kullanimTuru: number = 0;
  @Input() indekslemeTuru: number = 0;
  @Output() importComplete = new EventEmitter<void>();

  private apiService = inject(ApiService);

  topic = '';
  focusNote = '';

  includeGeneralScientific = true;
  includeIslamicThought = true;
  includeArticles = true;
  includeVideos = true;
  includeTurkish = true;
  includeForeign = true;
  maxItemsPerBucket = 16;
  videoAlimModu: number = 0;

  categoryViewFilter: 'all' | 'articles' | 'videos' = 'all';

  isScouting = false;
  scoutError = '';
  scoutResult: SourceScoutResponse | null = null;

  selectedIds = new Set<string>();
  isImporting = false;
  importOutcome: ScoutBulkImportOutcome | null = null;
  importError = '';

  async runScout(): Promise<void> {
    const trimmed = this.topic.trim();
    if (!trimmed || this.isScouting) return;

    this.isScouting = true;
    this.scoutError = '';
    this.importError = '';
    this.importOutcome = null;
    this.selectedIds.clear();

    try {
      const response = await firstValueFrom(
        this.apiService.runAiSourceScout({
          topic: trimmed,
          focusNote: this.focusNote.trim() || null,
          includeGeneralScientific: this.includeGeneralScientific,
          includeIslamicThought: this.includeIslamicThought,
          includeArticles: this.includeArticles,
          includeVideos: this.includeVideos,
          includeTurkish: this.includeTurkish,
          includeForeign: this.includeForeign,
          maxItemsPerBucket: this.maxItemsPerBucket
        })
      );
      this.scoutResult = response;
    } catch (err: any) {
      this.scoutError = err?.error?.message || err?.message || 'AI kaynak araştırması sırasında hata oluştu.';
    } finally {
      this.isScouting = false;
    }
  }

  get allImportableItems(): ScoutedSourceItem[] {
    if (!this.scoutResult) return [];
    return [
      ...this.scoutResult.articlesGeneral,
      ...this.scoutResult.articlesIslamic,
      ...this.scoutResult.videosGeneral,
      ...this.scoutResult.videosIslamic
    ].filter(x => x.isImportable);
  }

  get totalArticleCount(): number {
    if (!this.scoutResult) return 0;
    return this.scoutResult.articlesGeneral.length + this.scoutResult.articlesIslamic.length;
  }

  get totalVideoCount(): number {
    if (!this.scoutResult) return 0;
    return this.scoutResult.videosGeneral.length + this.scoutResult.videosIslamic.length;
  }

  get isAllSelected(): boolean {
    const all = this.allImportableItems;
    return all.length > 0 && all.every(item => this.selectedIds.has(item.id));
  }

  get selectedCounts(): { articles: number; videos: number; total: number } {
    if (!this.scoutResult) return { articles: 0, videos: 0, total: 0 };
    const articles = [...this.scoutResult.articlesGeneral, ...this.scoutResult.articlesIslamic]
      .filter(i => this.selectedIds.has(i.id)).length;
    const videos = [...this.scoutResult.videosGeneral, ...this.scoutResult.videosIslamic]
      .filter(i => this.selectedIds.has(i.id)).length;
    return { articles, videos, total: articles + videos };
  }

  toggleItem(item: ScoutedSourceItem): void {
    if (!item.isImportable) return;
    if (this.selectedIds.has(item.id)) {
      this.selectedIds.delete(item.id);
    } else {
      this.selectedIds.add(item.id);
    }
  }

  toggleSelectAllGlobal(): void {
    const all = this.allImportableItems;
    if (all.length === 0) return;

    if (this.isAllSelected) {
      this.selectedIds.clear();
    } else {
      all.forEach(item => this.selectedIds.add(item.id));
    }
  }

  isBucketAllSelected(items: ScoutedSourceItem[]): boolean {
    const importable = items.filter(x => x.isImportable);
    return importable.length > 0 && importable.every(x => this.selectedIds.has(x.id));
  }

  toggleBucket(items: ScoutedSourceItem[]): void {
    const importable = items.filter(x => x.isImportable);
    if (importable.length === 0) return;

    if (this.isBucketAllSelected(items)) {
      importable.forEach(x => this.selectedIds.delete(x.id));
    } else {
      importable.forEach(x => this.selectedIds.add(x.id));
    }
  }

  async importSelected(): Promise<void> {
    if (!this.scoutResult || this.selectedIds.size === 0 || this.isImporting) return;

    this.isImporting = true;
    this.importError = '';
    this.importOutcome = null;

    const allArticles = [...this.scoutResult.articlesGeneral, ...this.scoutResult.articlesIslamic]
      .filter(x => x.isImportable && this.selectedIds.has(x.id));
    const allVideos = [...this.scoutResult.videosGeneral, ...this.scoutResult.videosIslamic]
      .filter(x => x.isImportable && this.selectedIds.has(x.id));

    const academicItems: AcademicImportItem[] = [];
    const webUrls: string[] = [];

    for (const item of allArticles) {
      if (item.sourceProvider === 'tdv' || item.sourceProvider === 'sep' || item.sourceProvider === 'web') {
        if (item.url) {
          webUrls.push(item.url);
        }
      } else {
        academicItems.push({
          title: item.title,
          authors: item.authorsOrChannel ? [item.authorsOrChannel] : [],
          year: item.year ?? null,
          venue: item.venueOrPlatform ?? null,
          doi: item.doi ?? null,
          pdfUrl: item.pdfUrl ?? null,
          landingPageUrl: item.url ?? null,
          abstract: item.abstractOrSnippet ?? null,
          source: item.sourceProvider || 'openalex',
          language: item.language || 'tr'
        });
      }
    }

    const videoItems: RemoteImportItemRequestDto[] = allVideos
      .filter(v => !!(v.url || v.videoId))
      .map(v => ({
        kaynakUrl: v.url || `https://www.youtube.com/watch?v=${v.videoId}`,
        baslik: v.title,
        disKaynakId: v.videoId || null,
        kaynakPlatform: 1, // YouTube
        kanalAdi: v.authorsOrChannel || null,
        thumbnailUrl: v.thumbnailUrl || null,
        sureSaniye: v.durationSeconds ?? null,
        transcriptUrl: null
      }));

    try {
      const outcome = await firstValueFrom(
        this.apiService.importScoutSources(this.egitimId, {
          articles: academicItems,
          webUrls,
          videos: videoItems,
          videoAlimModu: this.videoAlimModu,
          kullanimTuru: this.kullanimTuru,
          indekslemeTuru: this.indekslemeTuru
        })
      );

      this.importOutcome = outcome;
      if (outcome.importedArticlesCount + outcome.importedVideosCount + outcome.skippedDuplicateVideosCount > 0) {
        allArticles.forEach(a => this.selectedIds.delete(a.id));
        allVideos.forEach(v => this.selectedIds.delete(v.id));
        this.importComplete.emit();
      }
    } catch (err: any) {
      this.importError = err?.error?.message || err?.message || 'Seçili kaynaklar eğitime eklenirken hata oluştu.';
    } finally {
      this.isImporting = false;
    }
  }

  getEraLabel(era: string): string {
    switch (era) {
      case 'Klasik': return '🏛️ Klasik';
      case 'YakinDonem': return '📜 Yakın Dönem';
      default: return '⚡ Güncel';
    }
  }

  getOriginLabel(origin: string): string {
    switch (origin) {
      case 'both_verified': return '✅ Araç + AI Doğrulandı';
      case 'ai_knowledge': return '🧠 AI Literatür Önerisi';
      default: return '🔍 Araç Taraması';
    }
  }

  getProviderLabel(provider: string): string {
    switch (provider) {
      case 'tdv': return '🏛️ TDV İslâm Ansiklopedisi';
      case 'sep': return '📖 Stanford Philosophy';
      case 'wikipedia': return '🌐 Wikipedia';
      case 'arxiv': return '📄 arXiv';
      case 'youtube': return '▶️ YouTube';
      case 'ai_reference': return '📚 Klasik Referans';
      default: return '📚 OpenAlex / DergiPark';
    }
  }

  countByLang(items: ScoutedSourceItem[]): { tr: number; foreign: number } {
    const tr = items.filter(x => (x.language || '').toLowerCase() === 'tr').length;
    return { tr, foreign: items.length - tr };
  }
}
