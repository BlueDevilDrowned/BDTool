import type { KeyHealthSummary, ModelHubKeyEntry, ModelHubProviderEntry } from "./types.js";

export const AUTH_COOLDOWN_MS = 300_000;
export const TRANSIENT_COOLDOWN_MS = 60_000;

export const AUTH_ERROR_STATUSES = new Set([401, 403]);
export const TRANSIENT_ERROR_STATUSES = new Set([429, 500, 502, 503, 504]);

export function isCooldownStatus(status: number): boolean {
  return AUTH_ERROR_STATUSES.has(status) || TRANSIENT_ERROR_STATUSES.has(status);
}

export function getCooldownDurationMs(status: number): number {
  if (AUTH_ERROR_STATUSES.has(status)) return AUTH_COOLDOWN_MS;
  if (TRANSIENT_ERROR_STATUSES.has(status)) return TRANSIENT_COOLDOWN_MS;
  return 0;
}

interface KeyRuntimeState {
  cooldownUntil: number;
  lastStatus?: number;
  failureCount: number;
  lastUsedAt?: number;
}

export class KeyPoolManager {
  private readonly now: () => number;
  private readonly states = new Map<string, KeyRuntimeState>();
  private readonly rrCursors = new Map<string, number>();

  constructor(options?: { now?: () => number }) {
    this.now = options?.now ?? (() => Date.now());
  }

  private stateKey(providerId: string, keyId: string): string {
    return `${providerId}::${keyId}`;
  }

  private getState(providerId: string, keyId: string): KeyRuntimeState | undefined {
    return this.states.get(this.stateKey(providerId, keyId));
  }

  private getOrCreateState(providerId: string, keyId: string): KeyRuntimeState {
    const k = this.stateKey(providerId, keyId);
    let state = this.states.get(k);
    if (!state) {
      state = { cooldownUntil: 0, failureCount: 0 };
      this.states.set(k, state);
    }
    return state;
  }

  private getUsableKeys(provider: ModelHubProviderEntry): ModelHubKeyEntry[] {
    return provider.keys.filter((k) => k.enabled && k.apiKey.trim().length > 0);
  }

  isKeyInCooldown(providerId: string, keyId: string): boolean {
    const state = this.getState(providerId, keyId);
    if (!state) return false;
    return state.cooldownUntil > this.now();
  }

  hasHealthyKey(provider: ModelHubProviderEntry): boolean {
    const usable = this.getUsableKeys(provider);
    return usable.some((k) => !this.isKeyInCooldown(provider.id, k.id));
  }

  hasOtherHealthyKey(provider: ModelHubProviderEntry, excludeKeyId: string): boolean {
    const usable = this.getUsableKeys(provider);
    return usable.some((k) => k.id !== excludeKeyId && !this.isKeyInCooldown(provider.id, k.id));
  }

  selectKey(provider: ModelHubProviderEntry): ModelHubKeyEntry | undefined {
    const usable = this.getUsableKeys(provider);
    if (usable.length === 0) return undefined;

    const currentTime = this.now();
    let chosen: ModelHubKeyEntry | undefined;

    if (provider.keyStrategy === "round-robin") {
      const start = (this.rrCursors.get(provider.id) ?? 0) % usable.length;
      for (let offset = 0; offset < usable.length; offset++) {
        const index = (start + offset) % usable.length;
        const candidate = usable[index];
        const state = this.getState(provider.id, candidate.id);
        if (!state || state.cooldownUntil <= currentTime) {
          chosen = candidate;
          this.rrCursors.set(provider.id, (index + 1) % usable.length);
          break;
        }
      }
    } else {
      for (const candidate of usable) {
        const state = this.getState(provider.id, candidate.id);
        if (!state || state.cooldownUntil <= currentTime) {
          chosen = candidate;
          break;
        }
      }
    }

    // Recovery when all keys are in cooldown: select the one whose cooldown expires earliest.
    if (!chosen) {
      let bestIndex = 0;
      let earliestUntil = Number.POSITIVE_INFINITY;
      for (let i = 0; i < usable.length; i++) {
        const state = this.getState(provider.id, usable[i].id);
        const until = state?.cooldownUntil ?? 0;
        if (until < earliestUntil) {
          earliestUntil = until;
          bestIndex = i;
        }
      }
      chosen = usable[bestIndex];
      if (provider.keyStrategy === "round-robin") {
        this.rrCursors.set(provider.id, (bestIndex + 1) % usable.length);
      }
    }

    const chosenState = this.getOrCreateState(provider.id, chosen.id);
    chosenState.lastUsedAt = currentTime;
    return chosen;
  }

  reportError(providerId: string, keyId: string, status: number): boolean {
    const durationMs = getCooldownDurationMs(status);
    if (durationMs <= 0) return false;

    const currentTime = this.now();
    const state = this.getOrCreateState(providerId, keyId);
    state.cooldownUntil = currentTime + durationMs;
    state.lastStatus = status;
    state.failureCount += 1;
    return true;
  }

  reportSuccess(providerId: string, keyId: string, status = 200): void {
    const state = this.getOrCreateState(providerId, keyId);
    state.cooldownUntil = 0;
    state.failureCount = 0;
    state.lastStatus = status;
    state.lastUsedAt = this.now();
  }

  getHealthSummary(provider: ModelHubProviderEntry): KeyHealthSummary[] {
    const currentTime = this.now();
    return provider.keys.map((key) => {
      const state = this.getState(provider.id, key.id);
      if (!key.enabled || !key.apiKey.trim()) {
        return {
          keyId: key.id,
          status: "disabled",
          failureCount: state?.failureCount ?? 0,
          ...(state?.lastStatus !== undefined ? { lastStatus: state.lastStatus } : {}),
          ...(state?.lastUsedAt !== undefined ? { lastUsedAt: state.lastUsedAt } : {}),
        };
      }

      const remaining = state ? Math.max(0, state.cooldownUntil - currentTime) : 0;
      if (remaining > 0 && state) {
        return {
          keyId: key.id,
          status: "cooldown",
          cooldownUntil: state.cooldownUntil,
          cooldownRemainingMs: remaining,
          failureCount: state.failureCount,
          ...(state.lastStatus !== undefined ? { lastStatus: state.lastStatus } : {}),
          ...(state.lastUsedAt !== undefined ? { lastUsedAt: state.lastUsedAt } : {}),
        };
      }

      return {
        keyId: key.id,
        status: "active",
        failureCount: state?.failureCount ?? 0,
        ...(state?.lastStatus !== undefined ? { lastStatus: state.lastStatus } : {}),
        ...(state?.lastUsedAt !== undefined ? { lastUsedAt: state.lastUsedAt } : {}),
      };
    });
  }

  pruneProvider(providerId: string, validKeyIds?: ReadonlySet<string>): void {
    const prefix = `${providerId}::`;
    for (const fullKey of this.states.keys()) {
      if (!fullKey.startsWith(prefix)) continue;
      if (!validKeyIds) {
        this.states.delete(fullKey);
        continue;
      }
      const keyId = fullKey.slice(prefix.length);
      if (!validKeyIds.has(keyId)) {
        this.states.delete(fullKey);
      }
    }
    if (!validKeyIds) {
      this.rrCursors.delete(providerId);
    }
  }
}
