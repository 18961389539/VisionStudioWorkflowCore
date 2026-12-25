import { apiJson } from './apiClient';
import { production } from './endpoints';
import { readStoredJson, STORAGE_KEYS, writeStoredJson } from './storage';

export type StationSummary = { id: string; name: string };

const VALID_STATION_ID = /^[A-Za-z0-9][A-Za-z0-9._-]{0,63}$/;

let memoryStations: StationSummary[] | undefined;
let inFlightStations: Promise<StationSummary[]> | undefined;

export function validateStationId(raw?: string | null): string | undefined {
  if (typeof raw !== 'string') return undefined;
  const trimmed = raw.trim();
  if (!trimmed || trimmed === 'undefined' || trimmed === 'null') return undefined;
  if (trimmed.includes('..')) return undefined;
  if (!VALID_STATION_ID.test(trimmed)) return undefined;
  return trimmed;
}

export function canAccessStation(
  stationId: string | undefined,
  user: { role?: string } | undefined,
  securityEnabled: boolean,
): boolean {
  if (stationId !== undefined && validateStationId(stationId) === undefined) return false;
  if (!securityEnabled) return true;
  const role = user?.role;
  return role === 'Operator' || role === 'Engineer' || role === 'Administrator';
}

function parseStationList(raw: unknown): StationSummary[] {
  const rawList = Array.isArray(raw)
    ? raw
    : (typeof raw === 'object' && raw !== null && 'stations' in raw && Array.isArray((raw as { stations: unknown }).stations))
      ? (raw as { stations: unknown[] }).stations
      : [];
  const deduped = new Map<string, StationSummary>();
  for (const item of rawList) {
    if (typeof item !== 'object' || item === null) continue;
    const record = item as { stationId?: unknown; id?: unknown; displayName?: unknown; name?: unknown };
    const rawId = typeof record.stationId === 'string'
      ? record.stationId
      : typeof record.id === 'string'
        ? record.id
        : undefined;
    const id = validateStationId(rawId);
    if (!id) continue;
    const rawName = typeof record.displayName === 'string'
      ? record.displayName
      : typeof record.name === 'string'
        ? record.name
        : id;
    const name = rawName.trim() || id;
    if (!deduped.has(id)) deduped.set(id, { id, name });
  }
  return [...deduped.values()];
}

function isStationSummaryArray(value: unknown): value is StationSummary[] {
  return Array.isArray(value) && value.every(
    (item) => typeof item === 'object' && item !== null
      && typeof (item as { id?: unknown }).id === 'string'
      && typeof (item as { name?: unknown }).name === 'string',
  );
}

export function getCachedStations(): StationSummary[] {
  if (memoryStations) return memoryStations;
  const stored = readStoredJson<StationSummary[]>(STORAGE_KEYS.productionStations, (v) => (isStationSummaryArray(v) ? v : undefined), []);
  if (stored.length > 0) memoryStations = stored;
  return stored;
}

export async function loadStationsOnDemand(options: { force?: boolean; signal?: AbortSignal } = {}): Promise<StationSummary[]> {
  const { force = false, signal } = options;
  const cached = getCachedStations();

  if (!force && memoryStations && memoryStations.length > 0) {
    return memoryStations;
  }

  if (typeof navigator !== 'undefined' && navigator.onLine === false) {
    return cached;
  }

  if (inFlightStations && !force) {
    return inFlightStations;
  }

  const request = (async () => {
    try {
      const data = await apiJson<unknown>(production.stations, { signal });
      const parsed = parseStationList(data);
      memoryStations = parsed;
      writeStoredJson(STORAGE_KEYS.productionStations, parsed);
      return parsed;
    } catch {
      return cached;
    } finally {
      inFlightStations = undefined;
    }
  })();

  inFlightStations = request;
  return request;
}

/** 仅用于测试重置内存缓存。 */
export function resetStationCatalogCache(): void {
  memoryStations = undefined;
  inFlightStations = undefined;
}
