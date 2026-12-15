import { Component, EventEmitter, Input, Output, inject } from '@angular/core';
import { CommonModule } from '@angular/common';
import { FormsModule } from '@angular/forms';
import { HttpErrorResponse } from '@angular/common/http';
import { ApiService } from '../../core/services/api.service';
import {
  AcademicImportItem,
  AcademicImportOutcome,
  AcademicSearchResult
} from '../../core/models/remote-import.models';

@Component({
  selector: 'app-academic-browser',
  standalone: true,
  imports: [CommonModule, FormsModule],
  templateUrl: './academic-browser.component.html'
})
export class AcademicBrowserComponent {
  @Input() egitimId!: string;
  @Input() kullanimTuru: number = 0;
  @Input() indekslemeTuru: number = 0;
  @Output() importComplete = new EventEmitter<void>();

  private readonly apiService = inject(ApiService);

  subMode: 'search' | 'url' = 'search';

  // Arama parametreleri
  searchQuery = '';
  sourceFilter: 'all' | 'arxiv' | 'wikipedia' = 'all';
  languageFilter: 'all' | 'tr' | 'en' = 'all';
  sortFilter: 'relevance' | 'citations' | 'newest' = 'relevance';
  openAccessOnly = false;
  yearFrom: number | null = null;

  // Arama durumları
  isSearching = false;
  hasSearched = false;
  searchError = '';
  totalCount = 0;
  results: AcademicSearchResult[] = [];

  // Seçim ve genişletilmiş özet takibi
  selectedMap = new Map<string, AcademicSearchResult>();
  expandedAbstractIds = new Set<string>();

  // URL / DOI yapıştırma alanı
  urlsText = '';

  // İçe aktarma durumları
  isImporting = false;
  importingSingleId = '';
  importOutcome: AcademicImportOutcome | null = null;
  importError = '';

  get selectedCount(): number {
    return this.selectedMap.size;
  }

  search(): void {
    const q = this.searchQuery.trim();
    if (!q || this.isSearching) return;

    this.isSearching = true;
    this.hasSearched = true;
    this.searchError = '';
    this.importOutcome = null;
    this.importError = '';

    this.apiService.searchAcademicPapers({
      q,
      source: this.sourceFilter,
      language: this.languageFilter,
      yearFrom: this.yearFrom,
      openAccessOnly: this.openAccessOnly,
      sort: this.sortFilter,
      maxResults: 15
    }).subscribe({
      next: (res) => {
        this.isSearching = false;
        this.results = res?.items || [];
        this.totalCount = res?.totalCount || this.results.length;
      },
      error: (err: HttpErrorResponse) => {
        this.isSearching = false;
        this.results = [];
        this.searchError = this.extractError(err, 'Akademik arama sırasında hata oluştu.');
      }
    });
  }

  isSelected(item: AcademicSearchResult): boolean {
    return this.selectedMap.has(item.id);
  }

  toggleSelection(item: AcademicSearchResult): void {
    if (this.selectedMap.has(item.id)) {
      this.selectedMap.delete(item.id);
    } else {
      this.selectedMap.set(item.id, item);
    }
  }

  clearSelection(): void {
    this.selectedMap.clear();
  }

  toggleAbstract(item: AcademicSearchResult): void {
    if (this.expandedAbstractIds.has(item.id)) {
      this.expandedAbstractIds.delete(item.id);
    } else {
      this.expandedAbstractIds.add(item.id);
    }
  }

  isAbstractExpanded(item: AcademicSearchResult): boolean {
    return this.expandedAbstractIds.has(item.id);
  }

  importSingle(item: AcademicSearchResult): void {
    if (this.isImporting) return;
    this.importingSingleId = item.id;
    this.executePaperImport([item]);
  }

  importSelected(): void {
    if (this.isImporting || this.selectedMap.size === 0) return;
    this.importingSingleId = '';
    this.executePaperImport(Array.from(this.selectedMap.values()));
  }

  importFromUrls(): void {
    const lines = this.urlsText
      .split(/\r?\n/)
      .map(l => l.trim())
      .filter(l => l.length > 0);

    if (lines.length === 0 || this.isImporting) return;

    this.isImporting = true;
    this.importOutcome = null;
    this.importError = '';

    this.apiService.importWebArticles(this.egitimId, {
      urls: lines,
      kullanimTuru: this.kullanimTuru,
      indekslemeTuru: this.indekslemeTuru
    }).subscribe({
      next: (outcome) => {
        this.isImporting = false;
        this.importOutcome = outcome;
        if (outcome.importedCount > 0) {
          this.urlsText = '';
          this.importComplete.emit();
        }
      },
      error: (err: HttpErrorResponse) => {
        this.isImporting = false;
        this.importError = this.extractError(err, 'Bağlantılar içe aktarılırken hata oluştu.');
      }
    });
  }

  formatSourceBadge(source: string): string {
    switch ((source || '').toLowerCase()) {
      case 'openalex': return 'OpenAlex / DergiPark';
      case 'arxiv': return 'arXiv';
      case 'wikipedia': return 'Vikipedi';
      default: return source || 'Web';
    }
  }

  private executePaperImport(items: AcademicSearchResult[]): void {
    this.isImporting = true;
    this.importOutcome = null;
    this.importError = '';

    const payloadItems: AcademicImportItem[] = items.map(i => ({
      title: i.title,
      authors: i.authors,
      year: i.year,
      venue: i.venue,
      doi: i.doi,
      pdfUrl: i.pdfUrl,
      landingPageUrl: i.landingPageUrl,
      abstract: i.abstract,
      source: i.source,
      language: i.language
    }));

    this.apiService.importAcademicPapers(this.egitimId, {
      items: payloadItems,
      kullanimTuru: this.kullanimTuru,
      indekslemeTuru: this.indekslemeTuru
    }).subscribe({
      next: (outcome) => {
        this.isImporting = false;
        this.importingSingleId = '';
        this.importOutcome = outcome;
        if (outcome.importedCount > 0) {
          for (const item of items) {
            this.selectedMap.delete(item.id);
          }
          this.importComplete.emit();
        }
      },
      error: (err: HttpErrorResponse) => {
        this.isImporting = false;
        this.importingSingleId = '';
        this.importError = this.extractError(err, 'Makale aktarımı sırasında hata oluştu.');
      }
    });
  }

  private extractError(err: HttpErrorResponse, fallback: string): string {
    if (err.error && typeof err.error === 'object' && typeof err.error.message === 'string') {
      return err.error.message;
    }
    if (typeof err.error === 'string' && err.error.trim()) {
      return err.error.trim();
    }
    return fallback;
  }
}
