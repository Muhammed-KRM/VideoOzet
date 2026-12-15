import { Component, OnInit, OnDestroy, inject } from '@angular/core';
import { CommonModule } from '@angular/common';
import { FormsModule } from '@angular/forms';
import { ActivatedRoute, Router } from '@angular/router';
import { ApiService } from '../../core/services/api.service';
import { SignalRService } from '../../core/services/signalr.service';
import { PlanViewerComponent } from '../plan-viewer/plan-viewer.component';
import { Subscription } from 'rxjs';

@Component({
  selector: 'app-episode-viewer',
  standalone: true,
  imports: [CommonModule, FormsModule, PlanViewerComponent],
  templateUrl: './episode-viewer.component.html'
})
export class EpisodeViewerComponent implements OnInit, OnDestroy {
  contentRequestId = '';
  planNo = 0;
  bolumNo = 0;
  
  episode: any = null;
  isLoading = true;
  isPolling = false;
  pollInterval: any;
  clockInterval: any;
  clockNowMs: number = Date.now();
  liveStatusHint = '';
  signalRErrorMessage = '';
  showActivityLog = true;

  revizyonTalimati = '';
  hedefAlan: 'VideoPlani' | 'ArastirmaOzeti' | 'Hepsi' = 'Hepsi';
  seciliRevizyonId: string | null = null;
  isRevising = false;
  isCancelling = false;
  
  private route = inject(ActivatedRoute);
  private router = inject(Router);
  private apiService = inject(ApiService);
  private signalRService = inject(SignalRService);

  private subs: Subscription[] = [];

  ngOnInit() {
    this.contentRequestId = this.route.snapshot.paramMap.get('id') || '';
    this.planNo = Number(this.route.snapshot.paramMap.get('planNo')) || 0;
    this.bolumNo = Number(this.route.snapshot.paramMap.get('bolumNo')) || 0;

    if (!this.contentRequestId || !this.planNo || !this.bolumNo) {
      this.router.navigate(['/dashboard']);
      return;
    }

    this.signalRService.startConnection();
    this.setupSignalRSubscriptions();
    this.loadData();
    this.startPolling();
  }

  private setupSignalRSubscriptions() {
    this.subs.push(
      this.signalRService.pipelineStageChanged$.subscribe((data: any) => {
        if (!data) return;
        const asamaStr = String(data.asama || '');
        if ((asamaStr === `BolumUretimi-${this.bolumNo}` || asamaStr === `BolumRevizyon-${this.bolumNo}`) && data.mesaj) {
          this.liveStatusHint = String(data.mesaj);
        }
        if (!data.contentRequestId || data.contentRequestId === this.contentRequestId) {
          this.loadData();
        }
      })
    );

    this.subs.push(
      this.signalRService.seriesVideoGenerated$.subscribe((data: any) => {
        if (!data || data.contentRequestId === this.contentRequestId) {
          this.liveStatusHint = '';
          this.signalRErrorMessage = '';
          this.loadData();
        }
      })
    );

    this.subs.push(
      this.signalRService.contentProgress$.subscribe((data: any) => {
        if (!data || data.contentRequestId === this.contentRequestId) {
          this.loadData();
        }
      })
    );

    this.subs.push(
      this.signalRService.contentError$.subscribe((data: any) => {
        if (!data || !data.contentRequestId || data.contentRequestId === this.contentRequestId) {
          this.isRevising = false;
          if (data?.hataMesaji) {
            this.signalRErrorMessage = String(data.hataMesaji);
          }
          this.loadData();
        }
      })
    );
  }

  ngOnDestroy() {
    this.stopPolling();
    this.stopClock();
    this.subs.forEach(s => s.unsubscribe());
    this.subs = [];
  }

  loadData() {
    this.apiService.getEpisodeDetails(this.contentRequestId, this.planNo, this.bolumNo).subscribe({
      next: (res) => {
        this.episode = res;
        this.isLoading = false;
        this.isRevising = false;

        if (res?.canliIlerleme?.lastError) {
          this.signalRErrorMessage = '';
        }

        // BolumDurumu API'den STRING gelir (JsonStringEnumConverter)
        const isStillWorking = this.episode.durum === 'Isleniyor' || this.episode.durum === 'Bekliyor';
        if (isStillWorking) {
          if (!this.isPolling) this.startPolling();
          this.startClock();
        } else {
          this.stopPolling();
          this.stopClock();
        }
      },
      error: (err) => {
        console.warn('Bölüm detayları yükleme hatası (arka planda periyodik olarak tekrar denenecek):', err);
        this.isLoading = false;
        // Polling'i durdurmuyoruz, geçici ağ gecikmelerinde kurtarsın
      }
    });
  }

  getBaglamSorunlari(): string[] {
    const raw = this.episode?.baglamSorunlariJson;
    if (!raw) return [];
    if (Array.isArray(raw)) return raw.map((x: any) => String(x));
    if (typeof raw === 'string') {
      const trimmed = raw.trim();
      if (!trimmed) return [];
      try {
        const parsed = JSON.parse(trimmed);
        if (Array.isArray(parsed)) return parsed.map((x: any) => typeof x === 'string' ? x : (x?.mesaj || x?.aciklama || JSON.stringify(x)));
        if (typeof parsed === 'object' && parsed !== null) {
          return [parsed.mesaj || parsed.aciklama || JSON.stringify(parsed)];
        }
      } catch {
        return [trimmed];
      }
    }
    return [];
  }

  startPolling() {
    if (this.isPolling) return;
    this.isPolling = true;
    this.pollInterval = setInterval(() => {
      this.loadData();
    }, 3000);
  }

  stopPolling() {
    this.isPolling = false;
    if (this.pollInterval) {
      clearInterval(this.pollInterval);
      this.pollInterval = null;
    }
  }

  private startClock() {
    if (this.clockInterval) return;
    this.clockNowMs = Date.now();
    this.clockInterval = setInterval(() => {
      this.clockNowMs = Date.now();
    }, 1000);
  }

  private stopClock() {
    if (this.clockInterval) {
      clearInterval(this.clockInterval);
      this.clockInterval = null;
    }
  }

  get liveProgress(): any {
    return this.episode?.canliIlerleme || null;
  }

  get isPaused(): boolean {
    return this.liveProgress?.status === 'Duraklatildi';
  }

  get progressPercent(): number {
    const p = Number(this.liveProgress?.overallPercent ?? 0);
    return Math.max(0, Math.min(100, isNaN(p) ? 0 : p));
  }

  get lastErrorMessage(): string {
    return String(this.liveProgress?.lastError || this.signalRErrorMessage || '').trim();
  }

  get lastWarningMessage(): string {
    return String(this.liveProgress?.lastWarning || '').trim();
  }

  get secondsSinceLastUpdate(): number | null {
    const raw = this.liveProgress?.updatedAtUtc;
    if (!raw) return null;
    const ms = new Date(raw).getTime();
    if (isNaN(ms)) return null;
    return Math.max(0, Math.floor((this.clockNowMs - ms) / 1000));
  }

  get isWaitingForLlm(): boolean {
    const sec = this.secondsSinceLastUpdate;
    return this.episode?.durum === 'Isleniyor' && sec !== null && sec >= 45;
  }

  get elapsedTimeText(): string {
    const raw = this.liveProgress?.startedAtUtc;
    if (!raw) return '0 sn';
    const startMs = new Date(raw).getTime();
    if (isNaN(startMs)) return '0 sn';
    const totalSec = Math.max(0, Math.floor((this.clockNowMs - startMs) / 1000));
    if (totalSec < 60) return `${totalSec} sn`;
    const mins = Math.floor(totalSec / 60);
    const secs = totalSec % 60;
    if (mins < 60) return secs > 0 ? `${mins} dk ${secs} sn` : `${mins} dk`;
    const hours = Math.floor(mins / 60);
    const remMins = mins % 60;
    return `${hours} sa ${remMins} dk`;
  }

  get episodeSteps(): Array<{ key: string; label: string; state: 'done' | 'active' | 'error' | 'paused' | 'pending' }> {
    const ordered = [
      { key: 'KaynakBaglami', label: '1. Kaynak Bağlamı' },
      { key: 'ArastirmaOzeti', label: '2. Araştırma Özeti' },
      { key: 'SahneYazimi', label: '3. Sahne & Prompter' },
      { key: 'DevirDefteri', label: '4. Devir Defteri' },
      { key: 'KaliteKontrol', label: '5. Kalite Kontrol' }
    ];

    const lp = this.liveProgress;
    const currentKey = lp?.stageKey || 'KaynakBaglami';
    const isCompleted = this.episode?.durum === 'Tamamlandi' || lp?.status === 'Tamamlandi';
    const isError = !this.isPaused && (this.episode?.durum === 'Hata' || lp?.status === 'Hata');

    let activeIdx = ordered.findIndex(s => s.key === currentKey);
    if (activeIdx < 0) activeIdx = 0;

    return ordered.map((s, idx) => {
      if (isCompleted) return { ...s, state: 'done' as const };
      if (idx < activeIdx) return { ...s, state: 'done' as const };
      if (idx === activeIdx) {
        if (this.isPaused) return { ...s, state: 'paused' as const };
        if (isError) return { ...s, state: 'error' as const };
        return { ...s, state: 'active' as const };
      }
      return { ...s, state: 'pending' as const };
    });
  }

  selectRevision(rev: any) {
    if (rev && rev.id) {
      this.seciliRevizyonId = rev.id;
    }
  }

  deletingRevisionNo: number | null = null;

  deleteRevision(event: Event, rev: any) {
    event.stopPropagation();
    if (!rev || this.deletingRevisionNo !== null) return;
    if ((this.episode?.revizyonlar?.length ?? 0) <= 1) {
      alert('Bölümdeki son kalan sürüm silinemez.');
      return;
    }
    if (!confirm(`Revizyon ${rev.revizyonNo} sürümünü kalıcı olarak silmek istediğinize emin misiniz?`)) {
      return;
    }

    this.deletingRevisionNo = rev.revizyonNo;
    this.apiService.deleteEpisodeRevision(this.contentRequestId, this.bolumNo, rev.revizyonNo, this.planNo).subscribe({
      next: () => {
        this.deletingRevisionNo = null;
        if (this.seciliRevizyonId === rev.id) {
          this.seciliRevizyonId = null;
        }
        this.loadData();
      },
      error: (err) => {
        this.deletingRevisionNo = null;
        alert('Sürüm silinemedi: ' + (err?.error?.mesaj || err?.message || 'Bilinmeyen hata'));
      }
    });
  }

  resetToLatestRevision() {
    this.seciliRevizyonId = this.episode?.aktifRevizyonId || null;
  }

  getAktifRevizyon() {
    if (!this.episode || !this.episode.revizyonlar || this.episode.revizyonlar.length === 0) return null;
    
    // Kullanıcının manuel olarak seçtiği revizyon varsa onu göster
    if (this.seciliRevizyonId) {
      const found = this.episode.revizyonlar.find((r: any) => r.id === this.seciliRevizyonId);
      if (found) return found;
    }

    // AktifRevizyonId varsa onu, yoksa en son versiyonu al
    if (this.episode.aktifRevizyonId) {
      return this.episode.revizyonlar.find((r: any) => r.id === this.episode.aktifRevizyonId) || this.episode.revizyonlar[0];
    }
    // En yüksek revizyonNo'ya sahip olanı bul
    return this.episode.revizyonlar.reduce((prev: any, current: any) => {
      return (prev.revizyonNo > current.revizyonNo) ? prev : current;
    });
  }

  requestRevision() {
    if (!this.revizyonTalimati && this.episode?.durum !== 'Hata') return;
    if (this.episode.durum === 'Isleniyor') return; // Zaten işleniyor

    const currentRev = this.getAktifRevizyon();
    this.isRevising = true;
    this.apiService.reviseEpisode(this.contentRequestId, this.bolumNo, { 
      talimat: this.revizyonTalimati || '',
      hedefAlan: this.hedefAlan,
      bazRevizyonNo: currentRev?.revizyonNo
    }, this.planNo).subscribe({
      next: () => {
        this.revizyonTalimati = '';
        this.seciliRevizyonId = null; // En son revizyon gösterilmek üzere sıfırla
        this.startPolling();
      },
      error: (err) => {
        console.error('Revizyon başarısız', err);
        this.isRevising = false;
        alert('Revizyon isteği başarısız oldu.');
      }
    });
  }

  retryEpisode() {
    if (this.episode?.durum === 'Isleniyor' || this.isRevising) return;
    this.isRevising = true;
    this.signalRErrorMessage = '';
    this.liveStatusHint = 'Bölüm üretimi yeniden başlatılıyor...';
    this.apiService.retryEpisode(this.contentRequestId, this.bolumNo, this.planNo).subscribe({
      next: () => {
        this.revizyonTalimati = '';
        this.seciliRevizyonId = null;
        if (this.episode) {
          this.episode.durum = 'Isleniyor';
        }
        this.startPolling();
        this.startClock();
        this.loadData();
      },
      error: (err) => {
        console.error('Yeniden üretim başarısız', err);
        this.isRevising = false;
        alert('Yeniden üretim isteği başarısız oldu.');
      }
    });
  }

  onReQcCompleted() {
    this.loadData();
  }

  cancelProcess() {
    if (!this.contentRequestId || this.isCancelling) return;
    if (!confirm('Devam eden bölüm üretim/revizyon işlemini durdurmak istiyor musunuz? İstediğiniz zaman "Yeniden Başlat" ile tekrar üretebilirsiniz.')) return;

    this.isCancelling = true;
    this.apiService.cancelSeriesProcess(this.contentRequestId).subscribe({
      next: () => {
        this.isCancelling = false;
        this.isRevising = false;
        this.stopPolling();
        this.stopClock();
        this.loadData();
      },
      error: (err) => {
        console.error('İşlem durdurma hatası', err);
        this.isCancelling = false;
        alert('İşlem durdurulamadı: ' + (err.error?.mesaj || err.message));
      }
    });
  }

  goBackToPlan() {
    this.router.navigate(['/series-planner', this.contentRequestId], {
      queryParams: this.planNo > 0 ? { planNo: this.planNo } : undefined
    });
  }
}
