import { Component } from '@angular/core';
import { RouterLink, RouterLinkActive, RouterOutlet } from '@angular/router';

@Component({
  selector: 'app-root',
  standalone: true,
  imports: [RouterLink, RouterLinkActive, RouterOutlet],
  template: `
    <div class="app-frame">
      <header class="topbar">
        <a class="brand" routerLink="/" aria-label="AWS security dashboard">
          <span class="brand-mark" aria-hidden="true"><span></span><span></span><span></span></span>
          <span class="brand-copy">
            <strong>J.D. Power</strong>
            <small>AWS SECURITY</small>
          </span>
        </a>
        <nav class="main-nav" aria-label="Main navigation">
          <a routerLink="/" routerLinkActive="active" [routerLinkActiveOptions]="{ exact: true }">Dashboard</a>
          <a routerLink="/attack-path-analysis" routerLinkActive="active" [routerLinkActiveOptions]="{ exact: true }">Attack path analysis</a>
          <a routerLink="/sla-status" routerLinkActive="active" [routerLinkActiveOptions]="{ exact: true }">Vulnerabilities in / out of SLA</a>
          <a routerLink="/duplicate-findings" routerLinkActive="active" [routerLinkActiveOptions]="{ exact: true }">Duplicate findings</a>
        </nav>
        <div class="topbar-meta"><span class="status-dot"></span> Local workspace</div>
      </header>
      <main class="page-shell"><router-outlet /></main>
      <footer class="app-footer"><span>Security findings intelligence</span><span>Local development environment</span></footer>
    </div>
  `
})
export class AppComponent {}
