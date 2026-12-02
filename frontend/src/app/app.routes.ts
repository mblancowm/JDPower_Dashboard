import { Routes } from '@angular/router';
import { AnalysisPageComponent } from './pages/analysis/analysis-page.component';
import { HomeComponent } from './pages/home/home.component';
import { UploadComponent } from './pages/upload/upload.component';

export const routes: Routes = [
  { path: '', component: HomeComponent, title: 'Dashboard | AWS Security' },
  {
    path: 'attack-path-analysis',
    component: AnalysisPageComponent,
    title: 'Attack path analysis | AWS Security',
    data: {
      analysisPage: {
        viewType: 'attack-path',
        title: 'Attack path analysis',
        description: 'Screen source evidence for network, exposure, identity, and vulnerability signals that merit investigation.'
      }
    }
  },
  {
    path: 'sla-status',
    component: AnalysisPageComponent,
    title: 'Vulnerabilities in / out of SLA | AWS Security',
    data: {
      analysisPage: {
        viewType: 'sla-status',
        title: 'Vulnerabilities in / out of SLA',
        description: 'Estimate CVE patch-window age by source severity and inspect the underlying finding records.'
      }
    }
  },
  {
    path: 'duplicate-findings',
    component: AnalysisPageComponent,
    title: 'Duplicate findings | AWS Security',
    data: {
      analysisPage: {
        viewType: 'duplicates',
        title: 'Duplicate findings',
        description: 'Review exact repeated source rows while preserving every original finding record.'
      }
    }
  },
  { path: 'upload', component: UploadComponent, title: 'Data intake | AWS Security' },
  { path: '**', redirectTo: '' }
];
