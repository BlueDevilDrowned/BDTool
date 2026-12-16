export type ModelHubProtocol = "openai-compatible" | "openai" | "anthropic" | "google";

export type ModelHubKeyStrategy = "round-robin" | "failover";

export interface ModelHubKeyEntry {
  id: string;
  label: string;
  apiKey: string;
  enabled: boolean;
}

export interface ModelHubKeyInput {
  id: string;
  label: string;
  apiKey?: string;
  keepExisting?: boolean;
  enabled: boolean;
}

export interface KeyHealthSummary {
  keyId: string;
  status: "active" | "cooldown" | "disabled";
  cooldownUntil?: number;
  cooldownRemainingMs?: number;
  lastStatus?: number;
  failureCount: number;
  lastUsedAt?: number;
}

export interface ModelHubMaskedKeyEntry {
  id: string;
  label: string;
  maskedKey: string;
  hasKey: boolean;
  enabled: boolean;
  health?: KeyHealthSummary;
}

export interface ModelHubModelEntry {
  id: string;
  name: string;
  enabled: boolean;
  contextLimit?: number;
  outputLimit?: number;
  reasoning?: boolean;
}

export interface ModelHubProviderEntry {
  id: string;
  name: string;
  enabled: boolean;
  protocol: ModelHubProtocol;
  baseURL: string;
  keys: ModelHubKeyEntry[];
  keyStrategy: ModelHubKeyStrategy;
  headers?: Record<string, string>;
  models: ModelHubModelEntry[];
}

export interface ModelHubProviderInput {
  id: string;
  name: string;
  enabled: boolean;
  protocol: ModelHubProtocol;
  baseURL: string;
  keys: ModelHubKeyInput[];
  keyStrategy: ModelHubKeyStrategy;
  headers?: Record<string, string>;
  models: ModelHubModelEntry[];
}

export interface ModelHubProviderDto {
  id: string;
  name: string;
  enabled: boolean;
  protocol: ModelHubProtocol;
  baseURL: string;
  keys: ModelHubMaskedKeyEntry[];
  keyStrategy: ModelHubKeyStrategy;
  headers?: Record<string, string>;
  models: ModelHubModelEntry[];
  keyHealth: KeyHealthSummary[];
}

export interface ModelHubConfig {
  version: 1;
  providers: ModelHubProviderEntry[];
}

export interface DiscoveredModel {
  id: string;
  name: string;
  ownedBy?: string;
}

export interface FetchModelsInput {
  protocol: ModelHubProtocol;
  baseURL: string;
  apiKey?: string;
  providerId?: string;
  headers?: Record<string, string>;
}

export interface FetchModelsResult {
  models: DiscoveredModel[];
  status: number;
  latencyMs: number;
}

export interface TestConnectionInput {
  protocol: ModelHubProtocol;
  baseURL: string;
  apiKey?: string;
  providerId?: string;
  headers?: Record<string, string>;
}

export interface TestConnectionResult {
  ok: boolean;
  status: number;
  latencyMs: number;
  modelCount: number;
  message: string;
}

export interface ModelHubListResult {
  configPath: string;
  providers: ModelHubProviderDto[];
}

export interface ModelHubUpdatedEvent {
  reason: string;
  providerId?: string;
  timestamp: number;
}

export const PLUGIN_ID = "bdtool-model-hub" as const;

export const PROVIDER_ID_REGEX = /^[a-z0-9][a-z0-9-_]*$/;

export const SUPPORTED_PROTOCOLS: readonly ModelHubProtocol[] = [
  "openai-compatible",
  "openai",
  "anthropic",
  "google",
] as const;

export const SUPPORTED_KEY_STRATEGIES: readonly ModelHubKeyStrategy[] = [
  "failover",
  "round-robin",
] as const;

export const PROTOCOL_PACKAGES: Readonly<Record<ModelHubProtocol, string>> = {
  "openai-compatible": "@opencode/ai/providers/openai-compatible",
  openai: "@opencode/ai/providers/openai",
  anthropic: "@opencode/ai/providers/anthropic",
  google: "@opencode/ai/providers/google",
};

export function isValidProviderId(id: string): boolean {
  return PROVIDER_ID_REGEX.test(id);
}

export function normalizeBaseURL(url: string): string {
  return url.trim().replace(/\/+$/, "");
}

export function maskApiKey(rawKey: string): string {
  const trimmed = rawKey.trim();
  if (!trimmed) return "";
  if (trimmed.length <= 4) return "***";
  if (trimmed.length <= 8) {
    return `${trimmed.slice(0, 2)}...${trimmed.slice(-2)}`;
  }
  return `${trimmed.slice(0, 3)}...${trimmed.slice(-4)}`;
}
