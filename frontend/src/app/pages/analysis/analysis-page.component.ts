import { CommonModule } from '@angular/common';
import { HttpErrorResponse } from '@angular/common/http';
import { ChangeDetectorRef, Component, OnDestroy, OnInit, inject } from '@angular/core';
import { ActivatedRoute } from '@angular/router';
import { Subscription } from 'rxjs';
import { DataService } from '../../data.service';
import { AnalysisSource, AttackPathAnalysis, DuplicateFindingsAnalysis, ImportBatch, SlaStatusAnalysis } from '../../models';
import { SlaScopeService } from '../../sla-scope.service';

type AnalysisView = 'attack-path' | 'sla-status' | 'duplicates';

interface AnalysisPageDetails {
  viewType: AnalysisView;
  title: string;
  description: string;
}

@Component({
  selector: 'app-analysis-page',
  standalone: true,
  imports: [CommonModule],
  template: `
    <section class="dashboard-heading analysis-dashboard-heading">
      <div class="dashboard-title">
        <div class="eyebrow">J.D. POWER <span class="eyebrow-separator">/</span> SECURITY INTELLIGENCE</div>
        <h1>{{ page.title }}</h1>
        <p>{{ page.description }}</p>
      </div>
      <div class="dashboard-controls">
        <label class="snapshot-select">
          <span>SNAPSHOT</span>
          <select [value]="selectedBatchId" (change)="changeSnapshot($any($event.target).value)" [disabled]="loadingSnapshots || completedBatches.length === 0">
            @for (batch of completedBatches; track batch.importBatchId) {
              <option [value]="batch.importBatchId">{{ formatSnapshotDate(batch.snapshotDate) }} · {{ batch.sourceScope }}</option>
            }
          </select>
        </label>
        <button type="button" class="icon-button" (click)="refresh()" [disabled]="loadingData || loadingSnapshots" aria-label="Refresh analysis" title="Refresh analysis">
          <span [class.spinning]="loadingData">↻</span>
        </button>
      </div>
    </section>

    @if (error) { <div class="notice notice-error dashboard-error" role="alert">{{ error }}</div> }
    @if (loadingSnapshots) {
      <section class="dashboard-loading"><span class="button-spinner"></span><span>Loading completed snapshots…</span></section>
    } @else if (completedBatches.length === 0) {
      <section class="panel dashboard-empty"><span class="empty-icon">⌁</span><h2>No completed snapshot is available</h2><p>Import a raw AWS findings CSV to populate these analysis views.</p></section>
    } @else {
      @if (source) {
        <div class="snapshot-context">
          <div class="snapshot-context-left"><span class="live-indicator"></span><strong>{{ source.snapshot.sourceScope }} population</strong><span class="context-divider">·</span><span>{{ source.snapshot.rowsImported | number }} source records</span></div>
          <div class="snapshot-context-right"><span>Snapshot date</span><strong>{{ source.snapshot.snapshotDate | date:'MMM d, y' }}</strong><span class="context-divider">·</span><span class="source-name" [title]="source.snapshot.originalFileName">{{ source.snapshot.originalFileName }}</span></div>
        </div>
        @if (source.workbookContext.available) {
          <div class="analysis-workbook-note available"><strong>Workbook source archived for this snapshot</strong><span>{{ source.workbookContext.originalFileName }} · {{ source.workbookContext.rowsImported | number }} worksheet rows. Sheet fields are retained, but ticket and project mappings are not yet joined to finding records in these views.</span></div>
        } @else {
          <div class="analysis-workbook-note"><strong>Workbook context not imported for this snapshot</strong><span>Project, tracker, remediation, and exception context is unavailable here. You can add the weekly workbook from the hidden intake page at <code>/upload</code>.</span></div>
        }
      }

      @if (viewType !== 'duplicates') {
        <section class="scope-control" aria-label="Remediation program scope">
          <label><input type="checkbox" [checked]="includeWithinSla" (change)="changeSlaScope($any($event.target).checked)" [disabled]="loadingData || loadingSnapshots"><span>Include findings still within their estimated patch window</span></label>
          <p>Estimate uses Created at and the snapshot date: Critical 14d, High 30d, Medium/Low 90d. Unknown, due, past, and non-CVE findings remain in scope; this is not verified SLA compliance.</p>
        </section>
      }

      @if (loadingData) {
        <section class="dashboard-loading compact"><span class="button-spinner"></span><span>Calculating snapshot analysis… Large snapshots may take a moment.</span></section>
      } @else if (viewType === 'attack-path' && attackData; as data) {
        <div class="analysis-callout"><span class="analysis-callout-icon">i</span><span><strong>Investigation signals, not confirmed attack paths.</strong> This CSV does not include the relationships, reachability evidence, identity permissions, or event sequence needed to confirm a cross-resource path. Missing evidence remains unknown.</span></div>
        <section class="analysis-kpi-grid" aria-label="Potential attack path signals">
          <article class="analysis-kpi"><span>NETWORK REACHABILITY</span><strong>{{ data.summary.networkReachabilitySignals | number }}</strong><small>Source records with this signal</small></article>
          <article class="analysis-kpi"><span>POTENTIAL EXPOSURE / IMPACT</span><strong>{{ data.summary.exposureSignals | number }}</strong><small>Source-reported exposure signals</small></article>
          <article class="analysis-kpi"><span>IDENTITY / CREDENTIAL POSTURE</span><strong>{{ data.summary.identityPermissionSignals | number }}</strong><small>Permission and credential signals</small></article>
          <article class="analysis-kpi"><span>VULNERABILITY SIGNALS</span><strong>{{ data.summary.vulnerabilitySignals | number }}</strong><small>CVE vulnerability records</small></article>
        </section>
        <section class="panel analysis-results-panel">
          <div class="panel-heading findings-heading">
            <div><div class="eyebrow">SOURCE EVIDENCE</div><h2>Records to investigate</h2><p>Signals are classified from the source finding type; categories can overlap.</p></div>
            <span class="result-count">{{ data.totalRows | number }} records</span>
          </div>
          <div class="analysis-toolbar">
            <label class="filter-field"><span>Signal category</span><select [value]="signalFilter" (change)="changeSignal($any($event.target).value)"><option value="ALL">All signal categories</option><option value="NETWORK">Network reachability</option><option value="EXPOSURE">Potential exposure / impact</option><option value="IDENTITY">Identity / credential posture</option><option value="VULNERABILITY">Vulnerability</option></select></label>
            <span class="analysis-readonly">Read only · original finding records are preserved</span>
          </div>
          @if (data.items.length) {
            <div class="table-scroll"><table class="data-table analysis-table">
              <thead><tr><th>Signal</th><th>Severity</th><th>Finding and source type</th><th>Account / resource</th><th>Region</th><th>Source status</th><th>Record</th></tr></thead>
              <tbody>@for (item of data.items; track item.finding.sourceRecordNumber) {
                <tr><td><span class="analysis-signal-tag">{{ item.signalCategory }}</span></td><td><span [class]="'severity-chip ' + cssKey(item.finding.severity || 'Unspecified')">{{ displayLabel(item.finding.severity || 'Unspecified') }}</span></td>
                  <td class="analysis-finding-cell"><strong [title]="item.finding.findingTitle || 'Untitled finding'">{{ item.finding.findingTitle || 'Untitled finding' }}</strong><small>{{ item.finding.findingType || 'Type unspecified' }}@if (item.finding.findingId) { · {{ item.finding.findingId }} }</small></td>
                  <td class="analysis-resource" [title]="item.finding.resourceId || 'Resource not provided'"><strong>{{ item.finding.findingAccount || 'Account unspecified' }}</strong><small>{{ item.finding.resourceId || 'Resource not provided' }}</small></td><td>{{ item.finding.findingRegion || '—' }}</td><td><span class="table-status">{{ displayLabel(item.finding.sourceStatus || 'Unspecified') }}</span></td><td>#{{ item.finding.sourceRecordNumber | number }}</td>
                </tr>
              }</tbody>
            </table></div>
          } @else { <div class="chart-empty analysis-empty">No matching signal records were found in this snapshot.</div> }
          <ng-container *ngTemplateOutlet="pagination"></ng-container>
        </section>
      } @else if (viewType === 'sla-status' && slaData; as data) {
        <div class="analysis-callout analysis-callout-amber"><span class="analysis-callout-icon">!</span><span><strong>Estimated age versus patch windows; this is not verified SLA compliance.</strong> Scope is limited to CVE vulnerability finding types. The calculation uses Created at as a proxy, does not assess first-fix availability, the Critical 48-hour initiation criterion, or approved exceptions, and retains source workflow status as separate evidence.</span></div>
        <section class="analysis-kpi-grid sla-kpi-grid" aria-label="Estimated patch window status">
          <button type="button" class="analysis-kpi analysis-kpi-button" [class.selected]="slaBucketFilter === 'WITHIN'" (click)="changeSlaBucket('WITHIN')"><span>WITHIN ESTIMATED WINDOW</span><strong>{{ data.summary.withinEstimatedWindow | number }}</strong><small>Critical 14d · High 30d · Medium/Low 90d</small></button>
          <button type="button" class="analysis-kpi analysis-kpi-button due" [class.selected]="slaBucketFilter === 'DUE'" (click)="changeSlaBucket('DUE')"><span>DUE ON SNAPSHOT DATE</span><strong>{{ data.summary.dueOnSnapshot | number }}</strong><small>Age equals the estimated window</small></button>
          <button type="button" class="analysis-kpi analysis-kpi-button past" [class.selected]="slaBucketFilter === 'PAST'" (click)="changeSlaBucket('PAST')"><span>PAST ESTIMATED WINDOW</span><strong>{{ data.summary.pastEstimatedWindow | number }}</strong><small>Age exceeds the estimated window</small></button>
          <button type="button" class="analysis-kpi analysis-kpi-button unknown" [class.selected]="slaBucketFilter === 'UNKNOWN'" (click)="changeSlaBucket('UNKNOWN')"><span>UNKNOWN / NOT EVALUATED</span><strong>{{ data.summary.unknownOrNotEvaluated | number }}</strong><small>Missing date or no supported severity window</small></button>
        </section>
        <section class="panel analysis-results-panel sla-results-panel">
          <div class="panel-heading findings-heading"><div><div class="eyebrow">PATCH-CVE SCREEN</div><h2>Estimated window by source severity</h2><p>{{ data.summary.totalPatchCandidates | number }} CVE candidate records · raw records, not unique remediation issues</p></div><span class="result-count">As of {{ data.source.snapshot.snapshotDate | date:'MMM d, y' }}</span></div>
          <div class="table-scroll"><table class="data-table sla-summary-table"><thead><tr><th>Source severity</th><th>Within window</th><th>Due on date</th><th>Past window</th><th>Unknown / not evaluated</th></tr></thead><tbody>
            @for (row of data.summary.bySeverity; track row.severity) { <tr><td><span [class]="'severity-chip ' + cssKey(row.severity)">{{ displayLabel(row.severity) }}</span></td><td>{{ row.withinEstimatedWindow | number }}</td><td>{{ row.dueOnSnapshot | number }}</td><td>{{ row.pastEstimatedWindow | number }}</td><td>{{ row.unknownOrNotEvaluated | number }}</td></tr> }
          </tbody></table></div>
          <div class="analysis-toolbar"><label class="filter-field"><span>Estimate bucket</span><select [value]="slaBucketFilter" (change)="changeSlaBucket($any($event.target).value)"><option value="ALL">All buckets</option><option value="WITHIN">Within estimated window</option><option value="DUE">Due on snapshot date</option><option value="PAST">Past estimated window</option><option value="UNKNOWN">Unknown / not evaluated</option></select></label><span class="analysis-readonly">Policy windows require confirmation against the current standard</span></div>
          @if (data.items.length) {
            <div class="table-scroll"><table class="data-table analysis-table sla-evidence-table"><thead><tr><th>Estimate</th><th>Severity</th><th>Age / window</th><th>Finding</th><th>Account / resource</th><th>Source status</th><th>Created at</th><th>Record</th></tr></thead><tbody>
              @for (item of data.items; track item.finding.sourceRecordNumber) { <tr><td><span [class]="'estimate-badge estimate-' + cssKey(item.estimateBucket)">{{ estimateLabel(item.estimateBucket) }}</span></td><td><span [class]="'severity-chip ' + cssKey(item.finding.severity || 'Unspecified')">{{ displayLabel(item.finding.severity || 'Unspecified') }}</span></td><td>{{ item.daysSinceCreated === null ? 'Unknown' : (item.daysSinceCreated + ' days') }}<small class="cell-subtext">{{ item.estimatedWindowDays === null ? 'No window' : ('of ' + item.estimatedWindowDays + ' days') }}</small></td><td class="analysis-finding-cell"><strong [title]="item.finding.findingTitle || 'Untitled finding'">{{ item.finding.findingTitle || 'Untitled finding' }}</strong><small>{{ item.finding.findingType || 'Type unspecified' }}</small></td><td class="analysis-resource" [title]="item.finding.resourceId || 'Resource not provided'"><strong>{{ item.finding.findingAccount || 'Account unspecified' }}</strong><small>{{ item.finding.resourceId || 'Resource not provided' }}</small></td><td><span class="table-status">{{ displayLabel(item.finding.sourceStatus || 'Unspecified') }}</span></td><td>{{ item.finding.createdAtUtc ? (item.finding.createdAtUtc | date:'MMM d, y') : '—' }}</td><td>#{{ item.finding.sourceRecordNumber | number }}</td></tr> }
            </tbody></table></div>
          } @else { <div class="chart-empty analysis-empty">No CVE records match this estimate bucket.</div> }
          <ng-container *ngTemplateOutlet="pagination"></ng-container>
        </section>
      } @else if (viewType === 'duplicates' && duplicateData; as data) {
        <div class="analysis-callout"><span class="analysis-callout-icon">i</span><span><strong>Exact-row candidates only; no findings have been removed.</strong> This view groups records whose imported finding fields match exactly in this snapshot. It preserves all source members for audit review and will not infer duplicates from title, CVE, or account alone.</span></div>
        <section class="analysis-kpi-grid duplicate-kpi-grid" aria-label="Exact duplicate row candidates"><article class="analysis-kpi"><span>EXACT-ROW CANDIDATE GROUPS</span><strong>{{ data.candidateGroups | number }}</strong><small>Groups within this snapshot</small></article><article class="analysis-kpi"><span>EXTRA SOURCE ROWS IN GROUPS</span><strong>{{ data.extraSourceRecords | number }}</strong><small>All original rows remain available</small></article><article class="analysis-kpi"><span>SNAPSHOT RECORDS</span><strong>{{ data.source.snapshot.rowsImported | number }}</strong><small>Full source population retained</small></article></section>
        <section class="panel analysis-results-panel">
          <div class="panel-heading findings-heading"><div><div class="eyebrow">CANDIDATE MATCHES</div><h2>Exact repeated source rows</h2><p>Review each group before assigning any issue-level disposition.</p></div><span class="analysis-readonly">Read only · no delete or suppress action</span></div>
          @if (data.items.length) {
            <div class="table-scroll"><table class="data-table duplicate-table"><thead><tr><th>Rows in group</th><th>Finding</th><th>Account / region</th><th>Severity / status</th><th>Resource</th><th>Source row members</th></tr></thead><tbody>
              @for (group of data.items; track group.candidateKey) { <tr><td><strong class="duplicate-count">{{ group.duplicateRecordCount | number }}</strong><small class="cell-subtext">exact-row matches</small></td><td class="analysis-finding-cell"><strong [title]="group.representative.findingTitle || 'Untitled finding'">{{ group.representative.findingTitle || 'Untitled finding' }}</strong><small>{{ group.representative.findingType || 'Type unspecified' }}@if (group.representative.findingId) { · {{ group.representative.findingId }} }</small></td><td>{{ group.representative.findingAccount || '—' }}<small class="cell-subtext">{{ group.representative.findingRegion || 'Region unspecified' }}</small></td><td><span [class]="'severity-chip ' + cssKey(group.representative.severity || 'Unspecified')">{{ displayLabel(group.representative.severity || 'Unspecified') }}</span><small class="cell-subtext">{{ displayLabel(group.representative.sourceStatus || 'Unspecified') }}</small></td><td class="analysis-resource" [title]="group.representative.resourceId || 'Resource not provided'">{{ group.representative.resourceId || 'Resource not provided' }}</td><td class="member-records">{{ group.memberSourceRecordNumbers }}</td></tr> }
            </tbody></table></div>
          } @else { <div class="analysis-empty chart-empty">No exact repeated source rows were found in this snapshot.</div> }
          <ng-container *ngTemplateOutlet="pagination"></ng-container>
        </section>
      }
    }

    <ng-template #pagination>
      <div class="table-pagination analysis-pagination"><span>Page {{ pageNumber }} of {{ totalPages | number }} · {{ currentTotal | number }} records</span><div><button type="button" class="page-button" (click)="changePage(pageNumber - 1)" [disabled]="pageNumber <= 1 || loadingData">Previous</button><button type="button" class="page-button" (click)="changePage(pageNumber + 1)" [disabled]="pageNumber >= totalPages || loadingData">Next</button></div></div>
    </ng-template>
  `
})
export class AnalysisPageComponent implements OnInit, OnDestroy {
  private readonly route = inject(ActivatedRoute);
  private readonly dataService = inject(DataService);
  private readonly changeDetector = inject(ChangeDetectorRef);
  private readonly slaScope = inject(SlaScopeService);
  private routeDataSubscription?: Subscription;

  page: AnalysisPageDetails = { viewType: 'attack-path', title: 'Security analysis', description: '' };
  completedBatches: ImportBatch[] = [];
  selectedBatchId = '';
  loadingSnapshots = true;
  loadingData = false;
  error = '';
  pageNumber = 1;
  pageSize = 25;
  signalFilter = 'ALL';
  slaBucketFilter = 'ALL';
  includeWithinSla = this.slaScope.includeWithinSla;
  attackData: AttackPathAnalysis | null = null;
  slaData: SlaStatusAnalysis | null = null;
  duplicateData: DuplicateFindingsAnalysis | null = null;

  get viewType(): AnalysisView { return this.page.viewType; }
  get source(): AnalysisSource | null {
    return this.attackData?.source ?? this.slaData?.source ?? this.duplicateData?.source ?? null;
  }
  get totalPages(): number {
    const total = this.currentTotal;
    return Math.max(1, Math.ceil(total / this.pageSize));
  }
  get currentTotal(): number {
    if (this.viewType === 'attack-path') return this.attackData?.totalRows ?? 0;
    if (this.viewType === 'sla-status') return this.slaData?.totalRows ?? 0;
    return this.duplicateData?.totalRows ?? 0;
  }

  ngOnInit(): void {
    this.routeDataSubscription = this.route.data.subscribe(data => {
      this.page = data['analysisPage'] as AnalysisPageDetails;
      this.pageNumber = 1;
      this.loadSnapshots();
      this.changeDetector.markForCheck();
    });
  }

  ngOnDestroy(): void { this.routeDataSubscription?.unsubscribe(); }

  loadSnapshots(): void {
    this.loadingSnapshots = true;
    this.error = '';
    this.dataService.listImports(50).subscribe({
      next: batches => {
        this.completedBatches = batches.filter(batch => batch.status.toUpperCase() === 'COMPLETED');
        if (!this.completedBatches.some(batch => batch.importBatchId === this.selectedBatchId))
          this.selectedBatchId = this.completedBatches[0]?.importBatchId ?? '';
        this.loadingSnapshots = false;
        if (this.selectedBatchId) this.loadAnalysis();
        this.changeDetector.markForCheck();
      },
      error: () => {
        this.error = 'Could not load completed snapshots. Confirm the API is running and can connect to AWSDashboardDb.';
        this.loadingSnapshots = false;
        this.changeDetector.markForCheck();
      }
    });
  }

  changeSnapshot(batchId: string): void {
    if (!batchId || batchId === this.selectedBatchId) return;
    this.selectedBatchId = batchId;
    this.pageNumber = 1;
    this.loadAnalysis();
  }

  refresh(): void { this.loadSnapshots(); }

  changeSignal(signal: string): void { this.signalFilter = signal; this.pageNumber = 1; this.loadAnalysis(); }
  changeSlaBucket(bucket: string): void { this.slaBucketFilter = bucket; this.pageNumber = 1; this.loadAnalysis(); }
  changeSlaScope(includeWithinSla: boolean): void {
    if (includeWithinSla === this.includeWithinSla) return;
    this.includeWithinSla = includeWithinSla;
    this.slaScope.setIncludeWithinSla(includeWithinSla);
    this.pageNumber = 1;
    this.loadAnalysis();
  }
  changePage(page: number): void {
    if (page < 1 || page > this.totalPages || page === this.pageNumber) return;
    this.pageNumber = page;
    this.loadAnalysis();
  }

  displayLabel(value: string): string {
    return value.toLowerCase().split(/\s+/).map(part => part ? part[0].toUpperCase() + part.slice(1) : '').join(' ');
  }
  cssKey(value: string): string { return value.toLowerCase().replace(/[^a-z0-9]+/g, '-').replace(/^-|-$/g, ''); }
  estimateLabel(bucket: string): string {
    return ({ WITHIN: 'Within estimate', DUE: 'Due on date', PAST: 'Past estimate', UNKNOWN: 'Unknown' } as Record<string, string>)[bucket] ?? bucket;
  }
  formatSnapshotDate(value: string): string { return new Date(`${value}T00:00:00`).toLocaleDateString(undefined, { year: 'numeric', month: 'short', day: 'numeric' }); }

  private loadAnalysis(): void {
    if (!this.selectedBatchId) return;
    this.loadingData = true;
    this.error = '';
    this.attackData = null;
    this.slaData = null;
    this.duplicateData = null;
    const batchId = this.selectedBatchId;
    const failed = (error: HttpErrorResponse) => {
      this.error = error.error?.message || error.error?.title || 'Analysis could not be loaded. Check the API and database connection.';
      this.loadingData = false;
      this.changeDetector.markForCheck();
    };
    if (this.viewType === 'attack-path') {
      this.dataService.getAttackPathAnalysis(batchId, this.signalFilter, this.pageNumber, this.includeWithinSla).subscribe({
        next: value => { this.attackData = value; this.slaData = null; this.duplicateData = null; this.loadingData = false; this.changeDetector.markForCheck(); }, error: failed
      });
    } else if (this.viewType === 'sla-status') {
      this.dataService.getSlaStatus(batchId, this.slaBucketFilter, this.pageNumber, this.includeWithinSla).subscribe({
        next: value => { this.slaData = value; this.attackData = null; this.duplicateData = null; this.loadingData = false; this.changeDetector.markForCheck(); }, error: failed
      });
    } else {
      this.dataService.getDuplicateCandidates(batchId, this.pageNumber).subscribe({
        next: value => { this.duplicateData = value; this.attackData = null; this.slaData = null; this.loadingData = false; this.changeDetector.markForCheck(); }, error: failed
      });
    }
  }
}
