import { CommonModule } from '@angular/common';
import { ChangeDetectorRef, Component, OnInit, inject } from '@angular/core';
import { DataService } from '../../data.service';
import { DashboardBreakdown, DashboardFindingsPage, DashboardSummary, ImportBatch } from '../../models';
import { SlaScopeService } from '../../sla-scope.service';

@Component({
  selector: 'app-home',
  standalone: true,
  imports: [CommonModule],
  template: `
    <section class="dashboard-heading">
      <div class="dashboard-title">
        <div class="eyebrow">J.D. POWER <span class="eyebrow-separator">/</span> SECURITY INTELLIGENCE</div>
        <h1>AWS findings overview</h1>
        <p>Remediation program scope and source evidence for this AWS findings snapshot.</p>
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
        <button type="button" class="icon-button" (click)="refresh()" [disabled]="loading" aria-label="Refresh dashboard" title="Refresh dashboard">
          <span [class.spinning]="loading">↻</span>
        </button>
      </div>
    </section>

    @if (error) {
      <div class="notice notice-error dashboard-error" role="alert">{{ error }}</div>
    }

    @if (loadingSnapshots) {
      <section class="dashboard-loading"><span class="button-spinner"></span><span>Loading snapshot data…</span></section>
    } @else if (completedBatches.length === 0) {
      <section class="panel dashboard-empty">
        <span class="empty-icon">⌁</span>
        <h2>No completed snapshot is available</h2>
        <p>Import a raw AWS findings CSV to start the dashboard.</p>
      </section>
    } @else if (summary; as data) {
      <div class="snapshot-context">
        <div class="snapshot-context-left"><span class="live-indicator"></span><strong>{{ data.snapshot.sourceScope }} population</strong><span class="context-divider">·</span><span>{{ data.snapshot.rowsImported | number }} raw source records</span></div>
        <div class="snapshot-context-right"><span>Source file</span><span class="source-name" [title]="data.snapshot.originalFileName">{{ data.snapshot.originalFileName }}</span>@if (data.snapshot.fileSha256) { <span class="checksum" [title]="data.snapshot.fileSha256">SHA-256 {{ data.snapshot.fileSha256.slice(0, 12) }}…</span> }</div>
      </div>

      <section class="scope-control" aria-label="Remediation program scope">
        <label><input type="checkbox" [checked]="includeWithinSla" (change)="changeSlaScope($any($event.target).checked)" [disabled]="loading || summaryLoading || findingsLoading"><span>Include findings still within their estimated patch window</span></label>
        <p>Estimate uses Created at and the snapshot date: Critical 14d, High 30d, Medium/Low 90d. Unknown, due, past, and non-CVE findings remain in scope; this is not verified SLA compliance.</p>
      </section>

      <section class="kpi-grid" aria-label="Snapshot key measures">
        <article class="kpi-card kpi-total">
          <div class="kpi-heading"><span class="kpi-icon icon-total">◫</span><span class="kpi-label">IN-SCOPE FINDING RECORDS</span></div>
          <div class="kpi-value">{{ data.totalFindings | number }}</div>
          <div class="kpi-foot"><span>Source rows in current scope</span><span class="kpi-tag">SCOPE</span></div>
        </article>
        <article class="kpi-card kpi-critical">
          <div class="kpi-heading"><span class="kpi-icon icon-critical">!</span><span class="kpi-label">CRITICAL SEVERITY</span></div>
          <div class="kpi-value">{{ data.criticalFindings | number }}</div>
          <div class="kpi-foot"><span>Source assigned severity</span><span class="severity-chip critical">Critical</span></div>
        </article>
        <article class="kpi-card kpi-high">
          <div class="kpi-heading"><span class="kpi-icon icon-high">↗</span><span class="kpi-label">HIGH SEVERITY</span></div>
          <div class="kpi-value">{{ data.highFindings | number }}</div>
          <div class="kpi-foot"><span>Source assigned severity</span><span class="severity-chip high">High</span></div>
        </article>
        <article class="kpi-card kpi-accounts">
          <div class="kpi-heading"><span class="kpi-icon icon-accounts">⌘</span><span class="kpi-label">ACCOUNTS WITH FINDINGS</span></div>
          <div class="kpi-value">{{ data.accountsWithFindings | number }}</div>
          <div class="kpi-foot"><span>{{ data.regionsWithFindings | number }} source regions represented</span><span class="kpi-tag">AWS</span></div>
        </article>
      </section>

      @if (summaryLoading) {
        <section class="dashboard-loading compact"><span class="button-spinner"></span><span>Calculating snapshot breakdowns…</span></section>
      } @else {
        <section class="analytics-grid" aria-label="Finding breakdowns">
          <article class="panel chart-panel severity-panel">
            <div class="panel-heading">
              <div><div class="eyebrow">SEVERITY</div><h2>Reported risk levels</h2></div>
              <span class="panel-caption">Source labels · {{ data.totalFindings | number }} in-scope records</span>
            </div>
            <div class="bar-list severity-bars">
              @for (item of data.severity; track item.label) {
                <div class="bar-row">
                  <div class="bar-label"><span class="legend-dot" [class]="'legend-dot sev-' + cssKey(item.label)"></span><span>{{ displayLabel(item.label) }}</span></div>
                  <div class="bar-track"><span [class]="'bar-fill sev-' + cssKey(item.label)" [style.width.%]="barWidth(item.value, data.totalFindings)"></span></div>
                  <strong class="bar-count">{{ item.value | number }}</strong>
                </div>
              } @empty { <div class="chart-empty">No severity values in this snapshot.</div> }
            </div>
          </article>

          <article class="panel chart-panel status-panel">
            <div class="panel-heading">
              <div><div class="eyebrow">SOURCE WORKFLOW</div><h2>Finding status</h2></div>
              <span class="panel-caption">In-scope records · as exported</span>
            </div>
            <div class="bar-list">
              @for (item of data.status; track item.label) {
                <div class="bar-row">
                  <div class="bar-label"><span class="status-dot-small" [class]="'status-dot-small state-' + cssKey(item.label)"></span><span class="truncate-label" [title]="displayLabel(item.label)">{{ displayLabel(item.label) }}</span></div>
                  <div class="bar-track"><span [class]="'bar-fill state-' + cssKey(item.label)" [style.width.%]="barWidth(item.value, data.totalFindings)"></span></div>
                  <strong class="bar-count">{{ item.value | number }}</strong>
                </div>
              } @empty { <div class="chart-empty">No status values in this snapshot.</div> }
            </div>
            <div class="chart-note">Status reflects the source workflow label; it does not establish remediation or risk acceptance.</div>
          </article>

          <article class="panel chart-panel region-panel">
            <div class="panel-heading">
              <div><div class="eyebrow">AWS FOOTPRINT</div><h2>Findings by region</h2></div>
              <span class="panel-caption">Top {{ data.regions.length }}</span>
            </div>
            <div class="bar-list">
              @for (item of data.regions; track item.label) {
                <div class="bar-row">
                  <div class="bar-label"><span class="region-marker">{{ regionMarker(item.label) }}</span><span class="truncate-label" [title]="displayLabel(item.label)">{{ displayLabel(item.label) }}</span></div>
                  <div class="bar-track"><span class="bar-fill region-fill" [style.width.%]="barWidth(item.value, data.totalFindings)"></span></div>
                  <strong class="bar-count">{{ item.value | number }}</strong>
                </div>
              } @empty { <div class="chart-empty">No region values in this snapshot.</div> }
            </div>
          </article>
        </section>

        <section class="panel types-panel">
          <div class="panel-heading">
            <div><div class="eyebrow">FINDING CLASSIFICATION</div><h2>Most frequent finding types</h2></div>
            <span class="panel-caption">Top 8 source labels · not unique issues</span>
          </div>
          @if (typesLoading) {
            <div class="type-loading"><span class="button-spinner"></span> Finding type totals are being calculated.</div>
          } @else if (typesError) {
            <div class="chart-empty">{{ typesError }}</div>
          } @else {
            <div class="type-grid">
              @for (item of findingTypes; track item.label) {
                <div class="type-item" [title]="item.label">
                  <span class="type-name">{{ item.label }}</span>
                  <strong>{{ item.value | number }}</strong>
                  <div class="type-track"><span [style.width.%]="barWidth(item.value, data.totalFindings)"></span></div>
                </div>
              } @empty { <div class="chart-empty">No finding type values in this snapshot.</div> }
            </div>
          }
        </section>

        <section class="panel findings-panel">
          <div class="panel-heading findings-heading">
            <div><div class="eyebrow">SOURCE RECORDS</div><h2>Findings explorer</h2><p>Filter and inspect finding and resource evidence in the current scope.</p></div>
            <span class="result-count">{{ findingsPage?.totalRows ?? 0 | number }} records</span>
          </div>
          <form class="filter-bar" (submit)="$event.preventDefault(); applyFilters()">
            <label class="filter-field"><span>Severity</span><select name="severity" [value]="severityFilter" (change)="severityFilter = $any($event.target).value"><option value="">All severities</option>@for (item of data.severity; track item.label) { <option [value]="item.label">{{ displayLabel(item.label) }}</option> }</select></label>
            <label class="filter-field"><span>Source status</span><select name="status" [value]="statusFilter" (change)="statusFilter = $any($event.target).value"><option value="">All statuses</option>@for (item of data.status; track item.label) { <option [value]="item.label">{{ displayLabel(item.label) }}</option> }</select></label>
            <label class="filter-field"><span>Region</span><select name="region" [value]="regionFilter" (change)="regionFilter = $any($event.target).value"><option value="">All regions</option>@for (item of data.regions; track item.label) { <option [value]="item.label">{{ displayLabel(item.label) }}</option> }</select></label>
            <label class="filter-field account-filter"><span>Account prefix</span><input name="accountPrefix" [value]="accountPrefix" (input)="accountPrefix = $any($event.target).value" maxlength="12" inputmode="numeric" placeholder="12 digit account"></label>
            <label class="filter-field search-filter"><span>Title or finding ID</span><input name="search" [value]="searchText" (input)="searchText = $any($event.target).value" maxlength="120" placeholder="Search source text"></label>
            <button type="submit" class="filter-button" [disabled]="findingsLoading">Apply filters</button>
            <button type="button" class="clear-button" (click)="clearFilters()" [disabled]="!hasFilters">Clear</button>
          </form>

          @if (findingsError) { <div class="notice notice-error">{{ findingsError }}</div> }
          @if (findingsLoading) {
            <div class="table-loading"><span class="button-spinner"></span>Loading finding records…</div>
          } @else if (findingsPage?.items?.length) {
            <div class="table-scroll findings-table-scroll">
              <table class="data-table findings-table">
                <thead><tr><th>Severity</th><th>Finding</th><th>Account</th><th>Region</th><th>Status</th><th>Created at</th><th>Evidence</th></tr></thead>
                <tbody>
                  @for (finding of findingsPage?.items; track finding.sourceRecordNumber) {
                    <tr>
                      <td><span [class]="'severity-chip ' + cssKey(finding.severity || 'Unspecified')">{{ displayLabel(finding.severity || 'Unspecified') }}</span></td>
                      <td class="finding-title-cell"><strong [title]="finding.findingTitle || 'Untitled finding'">{{ finding.findingTitle || 'Untitled finding' }}</strong><small>{{ finding.findingType || 'Type unspecified' }}@if (finding.findingId) { <span> · {{ finding.findingId }}</span> }</small></td>
                      <td class="account-cell">{{ finding.findingAccount || '—' }}</td>
                      <td>{{ finding.findingRegion || '—' }}</td>
                      <td><span class="table-status">{{ displayLabel(finding.sourceStatus || 'Unspecified') }}</span></td>
                      <td>{{ finding.createdAtUtc ? (finding.createdAtUtc | date:'MMM d, y') : '—' }}</td>
                      <td>
                        <details class="evidence-detail">
                          <summary>Inspect</summary>
                          <div class="evidence-popover">
                            <div><span>CSV record</span><strong>{{ finding.sourceRecordNumber | number }}</strong></div>
                            <div><span>Finding source</span><strong>{{ finding.findingsSource || 'Unspecified' }}</strong></div>
                            <div><span>Resource ID</span><code>{{ finding.resourceId || 'No resource ID supplied' }}</code></div>
                          </div>
                        </details>
                      </td>
                    </tr>
                  }
                </tbody>
              </table>
            </div>
            <div class="table-pagination">
              <span>Showing {{ pageStart | number }}–{{ pageEnd | number }} of {{ (findingsPage?.totalRows ?? 0) | number }} matching records</span>
              <div><button type="button" class="page-button" (click)="changePage(-1)" [disabled]="(findingsPage?.page ?? 1) <= 1 || findingsLoading">← Previous</button><span>Page {{ (findingsPage?.page ?? 1) | number }} / {{ totalPages | number }}</span><button type="button" class="page-button" (click)="changePage(1)" [disabled]="(findingsPage?.page ?? 1) >= totalPages || findingsLoading">Next →</button></div>
            </div>
          } @else {
            <div class="empty-state table-empty"><span class="empty-icon">⌕</span><strong>No matching source records</strong><span>Adjust the filters or search terms to broaden the results.</span></div>
          }
          <div class="table-note">Counts are source finding rows. A row, a resource, an issue group and a remediation activity are different measures.</div>
        </section>
      }
    } @else if (loading || summaryLoading) {
      <section class="dashboard-loading"><span class="button-spinner"></span><span>Loading dashboard metrics…</span></section>
    }

    <div class="dashboard-footnote"><span>Source values shown as provided in the CSV export.</span><span>Snapshot date: {{ summary ? formatSnapshotDate(summary.snapshot.snapshotDate) : '—' }}</span></div>
  `
})
export class HomeComponent implements OnInit {
  private readonly dataService = inject(DataService);
  private readonly changeDetector = inject(ChangeDetectorRef);
  private readonly slaScope = inject(SlaScopeService);
  batches: ImportBatch[] = [];
  selectedBatchId = '';
  summary: DashboardSummary | null = null;
  findingsPage: DashboardFindingsPage | null = null;
  findingTypes: DashboardBreakdown[] = [];
  loadingSnapshots = true;
  summaryLoading = false;
  findingsLoading = false;
  typesLoading = false;
  loading = true;
  error = '';
  findingsError = '';
  typesError = '';
  severityFilter = '';
  statusFilter = '';
  regionFilter = '';
  accountPrefix = '';
  searchText = '';
  includeWithinSla = this.slaScope.includeWithinSla;

  get completedBatches(): ImportBatch[] {
    return this.batches.filter(batch => batch.status === 'Completed');
  }

  get hasFilters(): boolean {
    return !!(this.severityFilter || this.statusFilter || this.regionFilter || this.accountPrefix || this.searchText);
  }

  get totalPages(): number {
    return Math.max(1, Math.ceil((this.findingsPage?.totalRows ?? 0) / (this.findingsPage?.pageSize ?? 25)));
  }

  get pageStart(): number {
    if (!this.findingsPage?.totalRows) return 0;
    return (this.findingsPage.page - 1) * this.findingsPage.pageSize + 1;
  }

  get pageEnd(): number {
    if (!this.findingsPage?.totalRows) return 0;
    return Math.min(this.findingsPage.page * this.findingsPage.pageSize, this.findingsPage.totalRows);
  }

  ngOnInit(): void {
    this.dataService.listImports(50).subscribe({
      next: batches => {
        this.batches = batches;
        this.loadingSnapshots = false;
        const latest = this.completedBatches[0];
        if (latest) {
          this.selectedBatchId = latest.importBatchId;
          this.loadSnapshot();
        } else {
          this.loading = false;
        }
        this.changeDetector.markForCheck();
      },
      error: () => {
        this.loadingSnapshots = false;
        this.loading = false;
        this.error = 'Could not reach the local dashboard API. Start the ASP.NET Core service and refresh this page.';
        this.changeDetector.markForCheck();
      }
    });
  }

  changeSnapshot(batchId: string): void {
    if (!batchId || batchId === this.selectedBatchId) return;
    this.selectedBatchId = batchId;
    this.severityFilter = '';
    this.statusFilter = '';
    this.regionFilter = '';
    this.accountPrefix = '';
    this.searchText = '';
    this.loadSnapshot();
  }

  refresh(): void {
    if (this.loading) return;
    this.loading = true;
    this.error = '';
    this.findingsError = '';
    this.dataService.listImports(50).subscribe({
      next: batches => {
        this.batches = batches;
        if (!this.completedBatches.some(batch => batch.importBatchId === this.selectedBatchId)) {
          this.selectedBatchId = this.completedBatches[0]?.importBatchId ?? '';
        }
        if (this.selectedBatchId) this.loadSnapshot();
        else { this.summary = null; this.findingsPage = null; this.loading = false; }
        this.changeDetector.markForCheck();
      },
      error: () => {
        this.error = 'Could not refresh snapshot history. Check the local API connection.';
        this.loading = false;
        this.changeDetector.markForCheck();
      }
    });
  }

  applyFilters(): void {
    this.loadFindings(1);
  }

  clearFilters(): void {
    this.severityFilter = '';
    this.statusFilter = '';
    this.regionFilter = '';
    this.accountPrefix = '';
    this.searchText = '';
    this.loadFindings(1);
  }

  changeSlaScope(includeWithinSla: boolean): void {
    if (includeWithinSla === this.includeWithinSla) return;
    this.includeWithinSla = includeWithinSla;
    this.slaScope.setIncludeWithinSla(includeWithinSla);
    this.loadSnapshot();
  }

  changePage(direction: number): void {
    if (!this.findingsPage) return;
    this.loadFindings(this.findingsPage.page + direction);
  }

  formatSnapshotDate(value: string): string {
    const [year, month, day] = value.split('-').map(Number);
    return new Date(year, month - 1, day).toLocaleDateString(undefined, { month: 'short', day: 'numeric', year: 'numeric' });
  }

  displayLabel(value: string): string {
    if (value.toUpperCase() === 'UNSPECIFIED') return 'Unspecified';
    return value.toLowerCase().replace(/\b\w/g, character => character.toUpperCase());
  }

  cssKey(value: string): string {
    return value.toLowerCase().replace(/[^a-z0-9]+/g, '-').replace(/(^-|-$)/g, '') || 'unspecified';
  }

  barWidth(value: number, total: number): number {
    return total > 0 ? Math.max(1, Math.min(100, value / total * 100)) : 0;
  }

  regionMarker(value: string): string {
    const text = value.toLowerCase();
    if (text.includes('us-')) return 'US';
    if (text.includes('eu-')) return 'EU';
    return '•';
  }

  private loadSnapshot(): void {
    if (!this.selectedBatchId) return;
    this.loading = true;
    this.summaryLoading = true;
    this.findingsLoading = true;
    this.summary = null;
    this.findingsPage = null;
    this.findingTypes = [];
    this.typesLoading = false;
    this.error = '';
    this.findingsError = '';
    this.typesError = '';
    this.dataService.getDashboardSummary(this.selectedBatchId, this.includeWithinSla).subscribe({
      next: summary => {
        this.summary = summary;
        this.summaryLoading = false;
        this.loadFindingTypes();
        this.changeDetector.markForCheck();
      },
      error: () => {
        this.error = 'Could not load the snapshot breakdown. Check the API and database connection.';
        this.summaryLoading = false;
        this.changeDetector.markForCheck();
      }
    });
    this.loadFindings(1, true);
  }

  private loadFindingTypes(): void {
    if (!this.selectedBatchId) return;
    this.findingTypes = [];
    this.typesLoading = true;
    this.typesError = '';
    this.dataService.getDashboardTypes(this.selectedBatchId, this.includeWithinSla).subscribe({
      next: values => {
        this.findingTypes = values;
        this.typesLoading = false;
        this.changeDetector.markForCheck();
      },
      error: () => {
        this.typesError = 'Finding type totals could not be loaded.';
        this.typesLoading = false;
        this.changeDetector.markForCheck();
      }
    });
  }

  private loadFindings(page: number, initial = false): void {
    if (!this.selectedBatchId) return;
    this.findingsLoading = true;
    this.findingsError = '';
    const filters = {
      page,
      pageSize: 25,
      severity: this.severityFilter,
      status: this.statusFilter,
      region: this.regionFilter,
      accountPrefix: this.accountPrefix.trim(),
      search: this.searchText.trim(),
      includeWithinSla: this.includeWithinSla
    };
    this.dataService.getDashboardFindings(this.selectedBatchId, filters).subscribe({
      next: result => {
        this.findingsPage = result;
        this.findingsLoading = false;
        if (initial) this.loading = false;
        this.changeDetector.markForCheck();
      },
      error: () => {
        this.findingsError = 'Could not load the source finding rows. Check the local API and try again.';
        this.findingsLoading = false;
        if (initial) this.loading = false;
        this.changeDetector.markForCheck();
      }
    });
  }
}
