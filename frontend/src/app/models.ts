export interface ImportBatch {
  importBatchId: string;
  snapshotDate: string;
  sourceScope: string;
  originalFileName: string;
  status: string;
  schemaProfile: string | null;
  fileSizeBytes: number;
  recordsRead: number;
  rowsImported: number;
  failureMessage: string | null;
  createdAtUtc: string;
  uploadedAtUtc: string | null;
  completedAtUtc: string | null;
}

export interface ImportError {
  sourceRecordNumber: number | null;
  errorCode: string;
  errorMessage: string;
  createdAtUtc: string;
}

export interface ImportBatchDetail {
  batch: ImportBatch;
  errors: ImportError[];
}

export interface WorkbookImportBatch {
  workbookImportBatchId: string;
  snapshotDate: string;
  originalFileName: string;
  status: string;
  fileSizeBytes: number;
  worksheetsRead: number;
  rowsImported: number;
  failureMessage: string | null;
  createdAtUtc: string;
  uploadedAtUtc: string | null;
  completedAtUtc: string | null;
}

export interface WorkbookSheet {
  sheetName: string;
  sheetOrdinal: number;
  headerRowNumber: number | null;
  rowsImported: number;
}

export interface WorkbookImportDetail {
  batch: WorkbookImportBatch;
  worksheets: WorkbookSheet[];
}

export interface UploadAccepted {
  importBatchId: string;
  status: string;
  statusUrl: string;
  message: string;
}

export interface DashboardBreakdown {
  label: string;
  value: number;
}

export interface DashboardSummary {
  snapshot: {
    importBatchId: string;
    snapshotDate: string;
    sourceScope: string;
    originalFileName: string;
    rowsImported: number;
    fileSha256: string | null;
  };
  totalFindings: number;
  criticalFindings: number;
  highFindings: number;
  accountsWithFindings: number;
  regionsWithFindings: number;
  severity: DashboardBreakdown[];
  status: DashboardBreakdown[];
  regions: DashboardBreakdown[];
}

export interface FindingRow {
  sourceRecordNumber: number;
  findingId: string | null;
  findingAccount: string | null;
  findingRegion: string | null;
  createdAtUtc: string | null;
  findingTitle: string | null;
  findingType: string | null;
  findingsSource: string | null;
  resourceId: string | null;
  severity: string | null;
  sourceStatus: string | null;
}

export interface DashboardFindingsPage {
  page: number;
  pageSize: number;
  totalRows: number;
  items: FindingRow[];
}

export interface AnalysisSource {
  snapshot: DashboardSummary['snapshot'];
  workbookContext: {
    available: boolean;
    snapshotDate: string | null;
    originalFileName: string | null;
    rowsImported: number;
  };
}

export interface AttackPathAnalysis {
  source: AnalysisSource;
  summary: {
    networkReachabilitySignals: number;
    exposureSignals: number;
    identityPermissionSignals: number;
    vulnerabilitySignals: number;
  };
  page: number;
  pageSize: number;
  totalRows: number;
  items: { signalCategory: string; finding: FindingRow }[];
}

export interface SlaSeveritySummary {
  severity: string;
  withinEstimatedWindow: number;
  dueOnSnapshot: number;
  pastEstimatedWindow: number;
  unknownOrNotEvaluated: number;
}

export interface SlaStatusAnalysis {
  source: AnalysisSource;
  summary: {
    totalPatchCandidates: number;
    withinEstimatedWindow: number;
    dueOnSnapshot: number;
    pastEstimatedWindow: number;
    unknownOrNotEvaluated: number;
    bySeverity: SlaSeveritySummary[];
  };
  bucketFilter: string;
  page: number;
  pageSize: number;
  totalRows: number;
  items: {
    finding: FindingRow;
    daysSinceCreated: number | null;
    estimatedWindowDays: number | null;
    estimateBucket: string;
  }[];
}

export interface DuplicateFindingsAnalysis {
  source: AnalysisSource;
  candidateGroups: number;
  extraSourceRecords: number;
  page: number;
  pageSize: number;
  totalRows: number;
  items: {
    candidateKey: string;
    duplicateRecordCount: number;
    firstSourceRecordNumber: number;
    memberSourceRecordNumbers: string;
    representative: FindingRow;
  }[];
}
