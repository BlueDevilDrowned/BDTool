import {
  normalizeBaseURL,
  type DiscoveredModel,
  type FetchModelsResult,
  type ModelHubProtocol,
  type TestConnectionResult,
} from "./types.js";

const DEFAULT_TIMEOUT_MS = 12_000;

export function buildModelsEndpoint(protocol: ModelHubProtocol, baseURL: string): string {
  const normalized = normalizeBaseURL(baseURL);
  if (!normalized) {
    throw new Error("Base URL is required.");
  }

  if (protocol === "anthropic") {
    if (normalized.endsWith("/models")) return normalized;
    if (normalized.endsWith("/v1")) return `${normalized}/models`;
    return `${normalized}/v1/models`;
  }

  if (protocol === "google") {
    if (normalized.endsWith("/models")) return normalized;
    if (/\/v1(beta)?$/.test(normalized)) return `${normalized}/models`;
    return `${normalized}/v1beta/models`;
  }

  if (normalized.endsWith("/models")) return normalized;
  return `${normalized}/models`;
}

export function buildDiscoveryHeaders(
  protocol: ModelHubProtocol,
  apiKey?: string,
  extraHeaders?: Record<string, string>,
): Record<string, string> {
  const headers: Record<string, string> = {
    Accept: "application/json",
    ...(extraHeaders ?? {}),
  };

  const trimmedKey = apiKey?.trim();
  if (protocol === "anthropic") {
    if (!Object.keys(headers).some((k) => k.toLowerCase() === "anthropic-version")) {
      headers["anthropic-version"] = "2023-06-01";
    }
    if (trimmedKey) {
      headers["x-api-key"] = trimmedKey;
    }
  } else if (protocol === "google") {
    if (trimmedKey) {
      headers["x-goog-api-key"] = trimmedKey;
    }
  } else {
    if (trimmedKey) {
      headers["Authorization"] = `Bearer ${trimmedKey}`;
    }
  }

  return headers;
}

export function parseDiscoveredModels(payload: unknown): DiscoveredModel[] {
  const rawList: unknown[] = Array.isArray(payload)
    ? payload
    : payload && typeof payload === "object"
      ? Array.isArray((payload as { data?: unknown }).data)
        ? ((payload as { data: unknown[] }).data)
        : Array.isArray((payload as { models?: unknown }).models)
          ? ((payload as { models: unknown[] }).models)
          : []
      : [];

  const seen = new Set<string>();
  const models: DiscoveredModel[] = [];

  for (const item of rawList) {
    if (!item || typeof item !== "object") continue;
    const obj = item as Record<string, unknown>;

    let rawId = "";
    if (typeof obj.id === "string" && obj.id.trim()) {
      rawId = obj.id.trim();
    } else if (typeof obj.name === "string" && obj.name.trim()) {
      // Google Gemini models endpoint returns { name: "models/gemini-2.5-pro", displayName: "..." }
      rawId = obj.name.trim().replace(/^models\//, "");
    }

    if (!rawId || seen.has(rawId)) continue;
    seen.add(rawId);

    const displayName =
      typeof obj.display_name === "string" && obj.display_name.trim()
        ? obj.display_name.trim()
        : typeof obj.displayName === "string" && obj.displayName.trim()
          ? obj.displayName.trim()
          : typeof obj.name === "string" && obj.name.trim() && obj.name.trim() !== `models/${rawId}`
            ? obj.name.trim()
            : rawId;

    const ownedBy =
      typeof obj.owned_by === "string" && obj.owned_by.trim() ? obj.owned_by.trim() : undefined;

    models.push({
      id: rawId,
      name: displayName,
      ...(ownedBy ? { ownedBy } : {}),
    });
  }

  models.sort((a, b) => a.id.localeCompare(b.id));
  return models;
}

export interface RemoteRequestOptions {
  protocol: ModelHubProtocol;
  baseURL: string;
  apiKey?: string;
  headers?: Record<string, string>;
  timeoutMs?: number;
  fetchImpl?: typeof fetch;
  signal?: AbortSignal;
}

export async function fetchRemoteModels(options: RemoteRequestOptions): Promise<FetchModelsResult> {
  const endpoint = buildModelsEndpoint(options.protocol, options.baseURL);
  const headers = buildDiscoveryHeaders(options.protocol, options.apiKey, options.headers);
  const fetchFn = options.fetchImpl ?? globalThis.fetch;
  const timeoutMs = options.timeoutMs ?? DEFAULT_TIMEOUT_MS;

  const controller = new AbortController();
  const onParentAbort = () => controller.abort();
  if (options.signal) {
    if (options.signal.aborted) {
      controller.abort();
    } else {
      options.signal.addEventListener("abort", onParentAbort, { once: true });
    }
  }

  const timer = setTimeout(() => controller.abort(), timeoutMs);
  const startedAt = Date.now();

  try {
    const response = await fetchFn(endpoint, {
      method: "GET",
      headers,
      signal: controller.signal,
    });
    const latencyMs = Date.now() - startedAt;

    if (!response.ok) {
      const bodyText = await response.text().catch(() => "");
      const preview = bodyText.trim().slice(0, 200);
      const err = new Error(
        `HTTP ${response.status} ${response.statusText || ""}${preview ? `: ${preview}` : ""}`.trim(),
      ) as Error & { status?: number; latencyMs?: number };
      err.status = response.status;
      err.latencyMs = latencyMs;
      throw err;
    }

    const payload: unknown = await response.json();
    const models = parseDiscoveredModels(payload);
    return {
      models,
      status: response.status,
      latencyMs,
    };
  } finally {
    clearTimeout(timer);
    options.signal?.removeEventListener("abort", onParentAbort);
  }
}

export async function testRemoteConnection(
  options: RemoteRequestOptions,
): Promise<TestConnectionResult> {
  const startedAt = Date.now();
  try {
    const result = await fetchRemoteModels(options);
    return {
      ok: true,
      status: result.status,
      latencyMs: result.latencyMs,
      modelCount: result.models.length,
      message: `连接成功，发现 ${result.models.length} 个模型 (${result.latencyMs}ms)`,
    };
  } catch (error) {
    const err = error as Error & { status?: number; latencyMs?: number };
    const latencyMs = err.latencyMs ?? Date.now() - startedAt;
    const status = err.status ?? 0;
    const isAbort = err.name === "AbortError";
    const message = isAbort
      ? `请求超时 (${options.timeoutMs ?? DEFAULT_TIMEOUT_MS}ms)`
      : err.message || "连接失败";
    return {
      ok: false,
      status,
      latencyMs,
      modelCount: 0,
      message,
    };
  }
}
