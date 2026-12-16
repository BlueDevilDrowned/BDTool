import { existsSync, readFileSync } from "node:fs";
import { chmod, mkdir, rename, unlink, writeFile } from "node:fs/promises";
import os from "node:os";
import path from "node:path";
import {
  isValidProviderId,
  maskApiKey,
  normalizeBaseURL,
  SUPPORTED_KEY_STRATEGIES,
  SUPPORTED_PROTOCOLS,
  type KeyHealthSummary,
  type ModelHubConfig,
  type ModelHubKeyEntry,
  type ModelHubKeyStrategy,
  type ModelHubListResult,
  type ModelHubModelEntry,
  type ModelHubProtocol,
  type ModelHubProviderDto,
  type ModelHubProviderEntry,
  type ModelHubProviderInput,
} from "./types.js";

export function resolveConfigPath(optionsConfigPath?: string): string {
  const fromOption = optionsConfigPath?.trim();
  if (fromOption) return path.resolve(fromOption);

  const fromEnv = process.env.BDTOOL_MODEL_HUB_CONFIG?.trim();
  if (fromEnv) return path.resolve(fromEnv);

  return path.join(os.homedir(), ".config", "opencode", "bdtool-model-hub.json");
}

function isProtocol(value: unknown): value is ModelHubProtocol {
  return typeof value === "string" && (SUPPORTED_PROTOCOLS as readonly string[]).includes(value);
}

function isKeyStrategy(value: unknown): value is ModelHubKeyStrategy {
  return typeof value === "string" && (SUPPORTED_KEY_STRATEGIES as readonly string[]).includes(value);
}

function normalizeHeaders(headers?: Record<string, string>): Record<string, string> | undefined {
  if (!headers || typeof headers !== "object") return undefined;
  const cleaned: Record<string, string> = {};
  for (const [k, v] of Object.entries(headers)) {
    const key = k.trim();
    if (!key || typeof v !== "string") continue;
    cleaned[key] = v;
  }
  return Object.keys(cleaned).length > 0 ? cleaned : undefined;
}

function normalizeModels(models: unknown): ModelHubModelEntry[] {
  if (!Array.isArray(models)) return [];
  const seen = new Set<string>();
  const result: ModelHubModelEntry[] = [];
  for (const raw of models) {
    if (!raw || typeof raw !== "object") continue;
    const item = raw as Partial<ModelHubModelEntry>;
    const id = typeof item.id === "string" ? item.id.trim() : "";
    if (!id || seen.has(id)) continue;
    seen.add(id);
    const entry: ModelHubModelEntry = {
      id,
      name: typeof item.name === "string" && item.name.trim() ? item.name.trim() : id,
      enabled: item.enabled !== false,
    };
    if (typeof item.contextLimit === "number" && Number.isFinite(item.contextLimit) && item.contextLimit > 0) {
      entry.contextLimit = Math.floor(item.contextLimit);
    }
    if (typeof item.outputLimit === "number" && Number.isFinite(item.outputLimit) && item.outputLimit > 0) {
      entry.outputLimit = Math.floor(item.outputLimit);
    }
    if (typeof item.reasoning === "boolean") {
      entry.reasoning = item.reasoning;
    }
    result.push(entry);
  }
  return result;
}

function normalizeStoredKeys(keys: unknown): ModelHubKeyEntry[] {
  if (!Array.isArray(keys)) return [];
  const seen = new Set<string>();
  const result: ModelHubKeyEntry[] = [];
  for (let i = 0; i < keys.length; i++) {
    const raw = keys[i];
    if (!raw || typeof raw !== "object") continue;
    const item = raw as Partial<ModelHubKeyEntry>;
    const id = typeof item.id === "string" && item.id.trim() ? item.id.trim() : `key-${i + 1}`;
    if (seen.has(id)) continue;
    seen.add(id);
    result.push({
      id,
      label: typeof item.label === "string" && item.label.trim() ? item.label.trim() : `Key ${i + 1}`,
      apiKey: typeof item.apiKey === "string" ? item.apiKey.trim() : "",
      enabled: item.enabled !== false,
    });
  }
  return result;
}

function normalizeConfig(raw: unknown): ModelHubConfig {
  if (!raw || typeof raw !== "object") {
    return { version: 1, providers: [] };
  }
  const obj = raw as { providers?: unknown };
  if (!Array.isArray(obj.providers)) {
    return { version: 1, providers: [] };
  }

  const seen = new Set<string>();
  const providers: ModelHubProviderEntry[] = [];
  for (const item of obj.providers) {
    if (!item || typeof item !== "object") continue;
    const candidate = item as Partial<ModelHubProviderEntry>;
    const id = typeof candidate.id === "string" ? candidate.id.trim() : "";
    if (!id || !isValidProviderId(id) || seen.has(id)) continue;
    seen.add(id);

    const headers = normalizeHeaders(candidate.headers);
    providers.push({
      id,
      name: typeof candidate.name === "string" && candidate.name.trim() ? candidate.name.trim() : id,
      enabled: candidate.enabled !== false,
      protocol: isProtocol(candidate.protocol) ? candidate.protocol : "openai-compatible",
      baseURL: typeof candidate.baseURL === "string" ? normalizeBaseURL(candidate.baseURL) : "",
      keys: normalizeStoredKeys(candidate.keys),
      keyStrategy: isKeyStrategy(candidate.keyStrategy) ? candidate.keyStrategy : "failover",
      ...(headers ? { headers } : {}),
      models: normalizeModels(candidate.models),
    });
  }

  return { version: 1, providers };
}

function cloneProvider(provider: ModelHubProviderEntry): ModelHubProviderEntry {
  return {
    ...provider,
    keys: provider.keys.map((k) => ({ ...k })),
    ...(provider.headers ? { headers: { ...provider.headers } } : {}),
    models: provider.models.map((m) => ({ ...m })),
  };
}

export class ModelHubStore {
  readonly configPath: string;
  private config: ModelHubConfig = { version: 1, providers: [] };
  private lastWriteAt = 0;

  constructor(configPath?: string) {
    this.configPath = resolveConfigPath(configPath);
  }

  getLastWriteTimestamp(): number {
    return this.lastWriteAt;
  }

  load(): ModelHubConfig {
    if (!existsSync(this.configPath)) {
      this.config = { version: 1, providers: [] };
      return this.getConfig();
    }
    try {
      const content = readFileSync(this.configPath, "utf8");
      const parsed: unknown = JSON.parse(content);
      this.config = normalizeConfig(parsed);
    } catch {
      this.config = { version: 1, providers: [] };
    }
    return this.getConfig();
  }

  getConfig(): ModelHubConfig {
    return {
      version: 1,
      providers: this.config.providers.map(cloneProvider),
    };
  }

  getProvider(id: string): ModelHubProviderEntry | undefined {
    const found = this.config.providers.find((p) => p.id === id);
    return found ? cloneProvider(found) : undefined;
  }

  async save(nextConfig: ModelHubConfig): Promise<void> {
    const normalized = normalizeConfig(nextConfig);
    const dir = path.dirname(this.configPath);
    await mkdir(dir, { recursive: true });

    const tmpPath = `${this.configPath}.${process.pid}.${Date.now()}.${Math.random().toString(16).slice(2)}.tmp`;
    const serialized = `${JSON.stringify(normalized, null, 2)}\n`;

    try {
      await writeFile(tmpPath, serialized, { encoding: "utf8", mode: 0o600 });
      await rename(tmpPath, this.configPath);
      if (process.platform !== "win32") {
        await chmod(this.configPath, 0o600).catch(() => {});
      }
      this.config = normalized;
      this.lastWriteAt = Date.now();
    } catch (error) {
      await unlink(tmpPath).catch(() => {});
      throw error;
    }
  }

  async upsertProvider(input: ModelHubProviderInput): Promise<ModelHubProviderEntry> {
    const id = input.id.trim();
    if (!isValidProviderId(id)) {
      throw new Error(`Invalid provider ID "${input.id}". Must match /^[a-z0-9][a-z0-9-_]*$/.`);
    }

    const existing = this.config.providers.find((p) => p.id === id);
    const existingKeysById = new Map<string, ModelHubKeyEntry>();
    if (existing) {
      for (const k of existing.keys) {
        existingKeysById.set(k.id, k);
      }
    }

    const seenKeyIds = new Set<string>();
    const resolvedKeys: ModelHubKeyEntry[] = [];
    for (let i = 0; i < (input.keys ?? []).length; i++) {
      const k = input.keys[i];
      const keyId = k.id?.trim() || `key-${i + 1}`;
      if (seenKeyIds.has(keyId)) continue;
      seenKeyIds.add(keyId);

      const previousKey = existingKeysById.get(keyId);
      const providedKey = typeof k.apiKey === "string" ? k.apiKey.trim() : "";
      const shouldPreserve = k.keepExisting === true || (!providedKey && previousKey !== undefined);
      const finalApiKey = shouldPreserve ? (previousKey?.apiKey ?? providedKey) : providedKey;

      resolvedKeys.push({
        id: keyId,
        label: k.label?.trim() || previousKey?.label || `Key ${i + 1}`,
        apiKey: finalApiKey,
        enabled: k.enabled !== false,
      });
    }

    const headers = normalizeHeaders(input.headers);
    const nextEntry: ModelHubProviderEntry = {
      id,
      name: input.name?.trim() || id,
      enabled: input.enabled !== false,
      protocol: isProtocol(input.protocol) ? input.protocol : "openai-compatible",
      baseURL: normalizeBaseURL(input.baseURL ?? ""),
      keys: resolvedKeys,
      keyStrategy: isKeyStrategy(input.keyStrategy) ? input.keyStrategy : "failover",
      ...(headers ? { headers } : {}),
      models: normalizeModels(input.models),
    };

    const providers = this.config.providers.map(cloneProvider);
    const index = providers.findIndex((p) => p.id === id);
    if (index >= 0) {
      providers[index] = nextEntry;
    } else {
      providers.push(nextEntry);
    }

    await this.save({ version: 1, providers });
    return cloneProvider(nextEntry);
  }

  async deleteProvider(id: string): Promise<boolean> {
    const exists = this.config.providers.some((p) => p.id === id);
    if (!exists) return false;
    const providers = this.config.providers.filter((p) => p.id !== id).map(cloneProvider);
    await this.save({ version: 1, providers });
    return true;
  }

  async toggleProvider(id: string, enabled: boolean): Promise<ModelHubProviderEntry | undefined> {
    const providers = this.config.providers.map(cloneProvider);
    const target = providers.find((p) => p.id === id);
    if (!target) return undefined;
    target.enabled = enabled;
    await this.save({ version: 1, providers });
    return cloneProvider(target);
  }

  toMaskedProvider(
    provider: ModelHubProviderEntry,
    keyHealth: KeyHealthSummary[] = [],
  ): ModelHubProviderDto {
    const healthByKeyId = new Map(keyHealth.map((h) => [h.keyId, h]));
    return {
      id: provider.id,
      name: provider.name,
      enabled: provider.enabled,
      protocol: provider.protocol,
      baseURL: provider.baseURL,
      keyStrategy: provider.keyStrategy,
      ...(provider.headers ? { headers: { ...provider.headers } } : {}),
      models: provider.models.map((m) => ({ ...m })),
      keys: provider.keys.map((k) => {
        const health = healthByKeyId.get(k.id);
        return {
          id: k.id,
          label: k.label,
          maskedKey: maskApiKey(k.apiKey),
          hasKey: k.apiKey.trim().length > 0,
          enabled: k.enabled,
          ...(health ? { health } : {}),
        };
      }),
      keyHealth: keyHealth.map((h) => ({ ...h })),
    };
  }

  toMaskedList(
    getHealth?: (provider: ModelHubProviderEntry) => KeyHealthSummary[],
  ): ModelHubListResult {
    return {
      configPath: this.configPath,
      providers: this.config.providers.map((provider) =>
        this.toMaskedProvider(provider, getHealth ? getHealth(provider) : []),
      ),
    };
  }
}
