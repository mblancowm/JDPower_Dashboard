import { HttpClient } from '@angular/common/http';
import { Injectable, inject } from '@angular/core';
import { Observable, timeout } from 'rxjs';
import { AttackPathAnalysis, DashboardBreakdown, DashboardFindingsPage, DashboardSummary, DuplicateFindingsAnalysis, ImportBatch, ImportBatchDetail, SlaStatusAnalysis, WorkbookImportDetail } from './models';

@Injectable({ providedIn: 'root' })
export class DataService {
  private readonly http = inject(HttpClient);

  listImports(take = 10): Observable<ImportBatch[]> {
    return this.http.get<ImportBatch[]>(`/api/uploads?take=${take}`).pipe(timeout({ first: 30_000 }));
  }

  getImport(batchId: string): Observable<ImportBatchDetail> {
    return this.http.get<ImportBatchDetail>(`/api/uploads/${encodeURIComponent(batchId)}`).pipe(timeout({ first: 30_000 }));
  }

  getWorkbookImport(batchId: string): Observable<WorkbookImportDetail> {
    return this.http.get<WorkbookImportDetail>(`/api/uploads/workbooks/${encodeURIComponent(batchId)}`).pipe(timeout({ first: 30_000 }));
  }

  clearAllData(): Observable<{ message: string }> {
    return this.http.delete<{ message: string }>('/api/uploads/data').pipe(timeout({ first: 15 * 60_000 }));
  }

  getDashboardSummary(batchId: string, includeWithinSla: boolean): Observable<DashboardSummary> {
    const query = new URLSearchParams({ includeWithinSla: String(includeWithinSla) });
    return this.http.get<DashboardSummary>(`/api/dashboard/${encodeURIComponent(batchId)}/summary?${query}`).pipe(timeout({ first: 300_000 }));
  }

  getDashboardTypes(batchId: string, includeWithinSla: boolean): Observable<DashboardBreakdown[]> {
    const query = new URLSearchParams({ includeWithinSla: String(includeWithinSla) });
    return this.http.get<DashboardBreakdown[]>(`/api/dashboard/${encodeURIComponent(batchId)}/types?${query}`).pipe(timeout({ first: 300_000 }));
  }

  getDashboardFindings(batchId: string, filters: Record<string, string | number | undefined>): Observable<DashboardFindingsPage> {
    const query = new URLSearchParams();
    for (const [key, value] of Object.entries(filters)) {
      if (value !== undefined && value !== '') query.set(key, String(value));
    }
    return this.http.get<DashboardFindingsPage>(`/api/dashboard/${encodeURIComponent(batchId)}/findings?${query.toString()}`).pipe(timeout({ first: 300_000 }));
  }

  getAttackPathAnalysis(batchId: string, signal: string, page: number, includeWithinSla: boolean): Observable<AttackPathAnalysis> {
    const query = new URLSearchParams({ signal, page: String(page), pageSize: '25', includeWithinSla: String(includeWithinSla) });
    return this.http.get<AttackPathAnalysis>(`/api/analysis/${encodeURIComponent(batchId)}/attack-path?${query}`).pipe(timeout({ first: 360_000 }));
  }

  getSlaStatus(batchId: string, bucket: string, page: number, includeWithinSla: boolean): Observable<SlaStatusAnalysis> {
    const query = new URLSearchParams({ bucket, page: String(page), pageSize: '25', includeWithinSla: String(includeWithinSla) });
    return this.http.get<SlaStatusAnalysis>(`/api/analysis/${encodeURIComponent(batchId)}/sla-status?${query}`).pipe(timeout({ first: 360_000 }));
  }

  getDuplicateCandidates(batchId: string, page: number): Observable<DuplicateFindingsAnalysis> {
    const query = new URLSearchParams({ page: String(page), pageSize: '25' });
    return this.http.get<DuplicateFindingsAnalysis>(`/api/analysis/${encodeURIComponent(batchId)}/duplicates?${query}`).pipe(timeout({ first: 300_000 }));
  }
}
