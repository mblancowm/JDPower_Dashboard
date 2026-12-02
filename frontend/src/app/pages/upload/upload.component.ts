import { CommonModule } from '@angular/common';
import { HttpClient } from '@angular/common/http';
import { ChangeDetectorRef, Component, OnDestroy, inject } from '@angular/core';
import { ImportBatchDetail, UploadAccepted, WorkbookImportDetail } from '../../models';
import { DataService } from '../../data.service';

const MAX_CSV_UPLOAD_BYTES = 2 * 1024 * 1024 * 1024;
const MAX_WORKBOOK_UPLOAD_BYTES = 300 * 1024 * 1024;

@Component({
  selector: 'app-upload',
  standalone: true,
  imports: [CommonModule],
  template: `
    <section class="page-heading upload-heading">
      <div>
        <div class="eyebrow">DATA OPERATIONS <span class="eyebrow-separator">/</span> PRIVATE ROUTE</div>
        <h1>Import findings</h1>
        <p>Load one or more weekly raw findings exports and their supplemental Excel workbook.</p>
      </div>
      <div class="upload-heading-actions">
        <button class="upload-reset-button" type="button" [disabled]="busy || resetBusy" (click)="clearDatabaseData()">
          {{ resetBusy ? 'Clearing database…' : 'Clear all database data' }}
        </button>
        <div class="upload-mark" aria-hidden="true"><span>⇧</span></div>
      </div>
    </section>

    <div class="upload-layout">
      <section class="panel upload-panel">
        <div class="panel-title-row">
          <div>
            <div class="eyebrow">WEEKLY SOURCE SNAPSHOT</div>
            <h2>Choose your data</h2>
          </div>
          <span class="step-indicator"><span>01</span> SETUP</span>
        </div>

        @if (resetMessage) { <div class="notice" [class.notice-error]="resetError" [class.notice-success]="!resetError" role="status">{{ resetMessage }}</div> }

        <div class="upload-kind-switch" role="group" aria-label="Source file type">
          <button type="button" [class.active]="uploadType === 'csv'" [disabled]="busy" (click)="selectType('csv')">
            <span class="source-type-icon">CSV</span><span><strong>Raw findings</strong><small>Security Hub export</small></span>
          </button>
          <button type="button" [class.active]="uploadType === 'workbook'" [disabled]="busy" (click)="selectType('workbook')">
            <span class="source-type-icon workbook-icon">XLSX</span><span><strong>Findings workbook</strong><small>Weekly context and tracking</small></span>
          </button>
        </div>

        <form (submit)="$event.preventDefault(); startUpload()">
          <div class="form-grid" [class.form-grid-single]="uploadType === 'workbook'">
            <label class="field-label">
              <span>Snapshot date <i>*</i></span>
              <input type="date" name="snapshotDate" required [value]="snapshotDate" (input)="snapshotDate = $any($event.target).value">
              <small>{{ uploadType === 'csv' ? 'Use the date represented by the selected CSV file or files.' : 'Use the date represented by this workbook.' }}</small>
            </label>
            @if (uploadType === 'csv') {
              <label class="field-label">
                <span>Source scope <i>*</i></span>
                <select name="scope" [value]="scope" (change)="scope = $any($event.target).value">
                  <option value="All">All environments</option>
                  <option value="US">US</option>
                  <option value="EU">EU</option>
                </select>
                <small>Choose the scope shared by the selected files.</small>
              </label>
            }
          </div>

          <div class="field-label file-label"><span>{{ uploadType === 'csv' ? 'Raw findings CSV files' : 'AWS findings workbook' }} <i>*</i></span></div>
          <div class="drop-zone" [class.dragging]="dragging" [class.has-file]="files.length > 0" [class.disabled]="busy"
               (dragover)="onDragOver($event)" (dragleave)="onDragLeave($event)" (drop)="onDrop($event)">
            <input #filePicker type="file" [accept]="uploadType === 'csv' ? '.csv,text/csv' : '.xlsx,application/vnd.openxmlformats-officedocument.spreadsheetml.sheet'"
                   [multiple]="uploadType === 'csv'" (change)="onFileChange($event)" [disabled]="busy"
                   [attr.aria-label]="uploadType === 'csv' ? 'Choose one or more raw AWS findings CSV files' : 'Choose weekly AWS findings workbook'">
            @if (files.length) {
              <div class="selected-files">
                @for (file of files; track $index) {
                  <div class="selected-file">
                    <span class="csv-icon" [class.workbook-file-icon]="uploadType === 'workbook'">{{ uploadType === 'csv' ? 'CSV' : 'XLSX' }}</span>
                    <div class="selected-file-copy"><strong>{{ file.name }}</strong><small>{{ formatSize(file.size) }} · ready for upload</small></div>
                    @if (!busy) { <button class="text-button" type="button" (click)="removeFile($index)">Remove</button> }
                  </div>
                }
                @if (files.length > 1) { <small class="selected-files-total">{{ files.length }} CSV files · {{ formatSize(totalFileSize) }} combined</small> }
              </div>
            } @else {
              <div class="drop-content">
                <span class="upload-symbol" aria-hidden="true">⇧</span>
                <strong>{{ uploadType === 'csv' ? 'Drop one or more CSV files here' : 'Drop your Excel workbook here' }}</strong>
                <span>or <button type="button" class="browse-button" (click)="filePicker.click()">browse files</button></span>
                @if (uploadType === 'csv') {
                  <small>CSV only · just under 2 GiB combined · quoted fields are supported</small>
                } @else {
                  <small>.xlsx only · up to 300 MiB · populated worksheets are retained</small>
                }
              </div>
            }
          </div>

          @if (uploadType === 'workbook') {
            <div class="upload-type-note"><strong>Supplemental workbook</strong><span>Populated rows from each worksheet are stored with their source row numbers. It stays separate from raw findings so grouped workbook rows are not counted as Security Hub findings.</span></div>
          }

          @if (error) { <div class="notice notice-error" role="alert">{{ error }}</div> }

          @if (busy) {
            <div class="upload-progress" aria-live="polite">
              <div class="progress-copy"><strong>{{ stage }}</strong><span>{{ progressLabel }}</span></div>
              <div class="progress-track"><div class="progress-fill" [style.width.%]="uploadProgress"></div></div>
              @if (progressStatus) {
                <div class="progress-meta"><span>{{ progressStatus }}</span><span>{{ progressRows | number }} rows imported</span></div>
              }
            </div>
          }

          @if (uploadComplete && uploadType === 'csv') {
            <div class="notice notice-success" role="status">
              Findings snapshot imported: {{ batchDetail?.batch?.rowsImported | number }} source rows from {{ files.length }} CSV file{{ files.length === 1 ? '' : 's' }} are ready for dashboard analysis.
            </div>
          }
          @if (uploadComplete && uploadType === 'workbook') {
            <div class="notice notice-success workbook-success" role="status">
              Workbook snapshot imported: {{ workbookDetail?.batch?.rowsImported | number }} populated rows across {{ workbookDetail?.worksheets?.length }} worksheets. Original workbook retained.
              @if (workbookDetail?.worksheets?.length) {
                <div class="sheet-list"><span *ngFor="let sheet of workbookDetail?.worksheets">{{ sheet.sheetName }} <small>{{ sheet.rowsImported | number }}</small></span></div>
              }
            </div>
          }
          @if (progressStatus === 'Failed') {
            <div class="notice notice-error" role="alert">
              {{ progressFailure || (uploadType === 'csv' ? 'The CSV could not be imported.' : 'The workbook could not be imported.') }}
              @if (uploadType === 'csv' && batchDetail?.errors?.length) { <small class="error-record">Record {{ batchDetail?.errors?.[0]?.sourceRecordNumber ?? '—' }} · {{ batchDetail?.errors?.[0]?.errorCode }}</small> }
            </div>
          }

          <div class="form-actions">
            <button class="primary-button" type="submit" [disabled]="!files.length || !snapshotDate || busy">
              @if (busy) { <span class="button-spinner"></span> Uploading and importing… } @else { <span>Start import</span><span aria-hidden="true">→</span> }
            </button>
            <span class="action-note">{{ uploadType === 'csv' ? 'Selected CSVs are imported together as one dated snapshot.' : 'The workbook is stored as supplemental snapshot context.' }}</span>
          </div>
        </form>
      </section>

      <aside class="panel upload-guide">
        <div class="eyebrow">WEEKLY UPLOADS</div>
        <h2>Use both source files</h2>
        <p>Upload one or more raw findings CSVs and the related findings workbook for the same weekly snapshot date.</p>
        <div class="guide-divider"></div>
        <div class="guide-item"><span class="guide-check">✓</span><div><strong>Raw findings CSVs</strong><small>Selected CSV files are combined into one snapshot batch and loaded into the normalized findings table.</small></div></div>
        <div class="guide-item"><span class="guide-check">✓</span><div><strong>Findings workbook</strong><small>All populated worksheets are retained in separate workbook tables, with the original file stored for lineage.</small></div></div>
        <div class="guide-item"><span class="guide-check">✓</span><div><strong>Weekly history</strong><small>Use the same snapshot date for the CSV files and workbook. Uploading creates a new batch and does not replace older data.</small></div></div>
        <div class="guide-callout"><strong>Workbook context</strong><span>Workbook sheets are stored as supplemental source data. Later dashboard views can query their ticket, remediation, KEV, project, and summary fields without treating consolidated rows as raw findings.</span></div>
      </aside>
    </div>
  `
})
export class UploadComponent implements OnDestroy {
  private readonly http = inject(HttpClient);
  private readonly dataService = inject(DataService);
  private readonly changeDetector = inject(ChangeDetectorRef);
  private pollTimer: ReturnType<typeof setInterval> | undefined;

  snapshotDate = '';
  scope = 'All';
  uploadType: 'csv' | 'workbook' = 'csv';
  files: File[] = [];
  dragging = false;
  busy = false;
  resetBusy = false;
  resetError = false;
  resetMessage = '';
  stage = 'Uploading source file';
  uploadProgress = 0;
  error = '';
  progressStatus = '';
  progressRows = 0;
  progressFailure = '';
  batchDetail: ImportBatchDetail | null = null;
  workbookDetail: WorkbookImportDetail | null = null;

  get uploadComplete(): boolean {
    return this.progressStatus === 'Completed';
  }

  get totalFileSize(): number {
    return this.files.reduce((total, file) => total + file.size, 0);
  }

  get progressLabel(): string {
    if (this.stage === 'Uploading source file') return `${Math.round(this.uploadProgress)}%`;
    if (this.progressRows) return `${this.progressRows.toLocaleString()} rows imported`;
    return 'Preparing import';
  }

  selectType(type: 'csv' | 'workbook'): void {
    if (this.busy || this.uploadType === type) return;
    this.uploadType = type;
    this.clearFiles();
  }

  onFileChange(event: Event): void {
    const input = event.target as HTMLInputElement;
    this.setFiles(Array.from(input.files ?? []));
    input.value = '';
  }

  onDragOver(event: DragEvent): void {
    event.preventDefault();
    if (!this.busy) this.dragging = true;
  }

  onDragLeave(event: DragEvent): void {
    event.preventDefault();
    this.dragging = false;
  }

  onDrop(event: DragEvent): void {
    event.preventDefault();
    this.dragging = false;
    if (!this.busy) this.setFiles(Array.from(event.dataTransfer?.files ?? []));
  }

  clearFiles(): void {
    this.files = [];
    this.error = '';
    this.batchDetail = null;
    this.workbookDetail = null;
    this.progressStatus = '';
    this.progressRows = 0;
    this.progressFailure = '';
  }

  removeFile(index: number): void {
    const remaining = this.files.filter((_, fileIndex) => fileIndex !== index);
    this.clearFiles();
    this.files = remaining;
  }

  formatSize(bytes: number): string {
    if (bytes >= 1024 ** 3) return `${(bytes / 1024 ** 3).toFixed(2)} GB`;
    if (bytes >= 1024 ** 2) return `${(bytes / 1024 ** 2).toFixed(1)} MB`;
    return `${(bytes / 1024).toFixed(0)} KB`;
  }

  startUpload(): void {
    if (!this.files.length || !this.snapshotDate || this.busy) return;

    this.error = '';
    this.batchDetail = null;
    this.workbookDetail = null;
    this.progressStatus = '';
    this.progressRows = 0;
    this.progressFailure = '';
    this.busy = true;
    this.stage = 'Uploading source file';
    this.uploadProgress = 0;

    const query = new URLSearchParams({ snapshotDate: this.snapshotDate });
    const multipleCsvFiles = this.uploadType === 'csv' && this.files.length > 1;
    const endpoint = this.uploadType === 'csv'
      ? multipleCsvFiles ? 'findings/multiple' : 'findings'
      : 'workbooks';
    if (this.uploadType === 'csv') query.set('scope', this.scope);
    const request = new XMLHttpRequest();
    request.open('POST', `/api/uploads/${endpoint}?${query.toString()}`);
    if (!multipleCsvFiles) {
      request.setRequestHeader('Content-Type', this.uploadType === 'csv'
        ? 'text/csv'
        : 'application/vnd.openxmlformats-officedocument.spreadsheetml.sheet');
      request.setRequestHeader('X-File-Name', encodeURIComponent(this.files[0].name));
    }
    request.upload.onprogress = event => {
      if (event.lengthComputable) {
        this.uploadProgress = (event.loaded / event.total) * 100;
        this.changeDetector.markForCheck();
      }
    };
    request.onerror = () => this.failUpload('The upload connection was interrupted. Check the API service and try again.');
    request.onabort = () => this.failUpload('The upload was canceled.');
    request.onload = () => {
      const payload = this.parseResponse(request.responseText);
      if (request.status < 200 || request.status >= 300) {
        this.failUpload(payload?.['message'] ?? payload?.['detail'] ?? 'The server could not receive this file.');
        return;
      }
      const accepted = payload as unknown as UploadAccepted;
      this.stage = 'Validating and importing rows';
      this.uploadProgress = 100;
      this.changeDetector.markForCheck();
      this.pollStatus(accepted.importBatchId, this.uploadType === 'workbook');
    };
    if (multipleCsvFiles) {
      const formData = new FormData();
      this.files.forEach(file => formData.append('files', file, file.name));
      request.send(formData);
    } else {
      request.send(this.files[0]);
    }
  }

  clearDatabaseData(): void {
    const confirmed = window.confirm(
      'Permanently delete all AWS findings, workbook rows, and upload history from AWSDashboardDb? Local source files will remain in upload storage.'
    );
    if (!confirmed || this.resetBusy) return;

    this.resetBusy = true;
    this.resetError = false;
    this.resetMessage = '';
    this.dataService.clearAllData().subscribe({
      next: result => {
        this.resetMessage = result.message;
        this.batchDetail = null;
        this.workbookDetail = null;
        this.progressStatus = '';
        this.progressRows = 0;
        this.progressFailure = '';
        this.resetBusy = false;
        this.changeDetector.markForCheck();
      },
      error: response => {
        this.resetError = true;
        this.resetMessage = response?.error?.message ?? 'The database data could not be cleared.';
        this.resetBusy = false;
        this.changeDetector.markForCheck();
      }
    });
  }

  ngOnDestroy(): void {
    if (this.pollTimer) clearInterval(this.pollTimer);
  }

  private setFiles(files: File[]): void {
    this.clearFiles();
    if (!files.length) return;
    const isWorkbook = this.uploadType === 'workbook';
    const expectedExtension = isWorkbook ? '.xlsx' : '.csv';
    const maxBytes = isWorkbook ? MAX_WORKBOOK_UPLOAD_BYTES : MAX_CSV_UPLOAD_BYTES;
    const selectedFiles = isWorkbook ? files.slice(0, 1) : files;
    if (selectedFiles.some(file => !file.name.toLowerCase().endsWith(expectedExtension))) {
      this.error = isWorkbook ? 'Choose the weekly AWS findings .xlsx workbook.' : 'Choose only raw AWS findings CSV files.';
      return;
    }
    if (selectedFiles.some(file => file.size > maxBytes)) {
      this.error = `This file exceeds the ${isWorkbook ? '300 MiB' : '2 GiB'} upload limit.`;
      return;
    }
    const selectedBytes = selectedFiles.reduce((total, file) => total + file.size, 0);
    const multipartLimit = maxBytes - 1024 * 1024;
    if (!isWorkbook && selectedBytes > (selectedFiles.length > 1 ? multipartLimit : maxBytes)) {
      this.error = selectedFiles.length > 1
        ? 'The selected CSV files must total just under 2 GiB to allow for upload formatting.'
        : 'The selected CSV file exceeds the 2 GiB upload limit.';
      return;
    }
    this.files = selectedFiles;
  }

  private pollStatus(batchId: string, isWorkbook: boolean): void {
    if (this.pollTimer) clearInterval(this.pollTimer);
    const readStatus = (): void => {
      if (isWorkbook) {
        this.dataService.getWorkbookImport(batchId).subscribe({
          next: detail => {
            this.workbookDetail = detail;
            this.progressStatus = detail.batch.status;
            this.progressRows = detail.batch.rowsImported;
            this.progressFailure = detail.batch.failureMessage ?? '';
            this.finishIfComplete(detail.batch.status);
          },
          error: () => this.statusReadFailed()
        });
      } else {
        this.dataService.getImport(batchId).subscribe({
          next: detail => {
            this.batchDetail = detail;
            this.progressStatus = detail.batch.status;
            this.progressRows = detail.batch.rowsImported;
            this.progressFailure = detail.batch.failureMessage ?? '';
            this.finishIfComplete(detail.batch.status);
          },
          error: () => this.statusReadFailed()
        });
      }
    };
    readStatus();
    this.pollTimer = setInterval(readStatus, 3000);
  }

  private finishIfComplete(status: string): void {
    if (['Completed', 'Failed'].includes(status)) {
      if (this.pollTimer) clearInterval(this.pollTimer);
      this.busy = false;
      this.stage = status === 'Completed' ? 'Import complete' : 'Import needs attention';
    }
    this.changeDetector.markForCheck();
  }

  private statusReadFailed(): void {
    if (this.pollTimer) clearInterval(this.pollTimer);
    this.failUpload('Upload was accepted, but import status could not be checked. Refresh and review the database batch status.');
  }

  private failUpload(message: string): void {
    this.error = message;
    this.busy = false;
    this.stage = 'Upload stopped';
    this.changeDetector.markForCheck();
  }

  private parseResponse(response: string): Record<string, string> | null {
    try { return JSON.parse(response) as Record<string, string>; } catch { return null; }
  }
}
