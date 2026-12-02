import { Injectable } from '@angular/core';

@Injectable({ providedIn: 'root' })
export class SlaScopeService {
  private value = false;

  get includeWithinSla(): boolean {
    return this.value;
  }

  setIncludeWithinSla(value: boolean): void {
    this.value = value;
  }
}
