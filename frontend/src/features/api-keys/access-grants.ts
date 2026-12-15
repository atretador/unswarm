import type {
  ApiKeyAccess,
  ProviderModelCatalogEntry,
} from "../../lib/api/types";

// ─── Selection-state model ───────────────────────────────────────

export interface ProviderSelection {
  kind: ProviderModelCatalogEntry["kind"];
  /** Grant every model of this provider. */
  all: boolean;
  /** Individually granted models (catalog-local ids; only meaningful when all=false). */
  models: Set<string>;
}

export interface AccessDraft {
  fullAccess: boolean;
  providers: Map<string, ProviderSelection>;
  /** Saved grants referencing models absent from the catalog. */
  unmatchedModels: string[];
}

/**
 * Catalog cloud entries expose bare upstream model ids (e.g. "gpt-4o") because
 * the provider/model pickers reuse that shape, but /v1 and key access grants
 * identify cloud models as "cloud/<provider>/<model>".
 */
function catalogModelGrantId(
  providerName: string,
  kind: ProviderModelCatalogEntry["kind"],
  model: string,
): string {
  return kind === "cloud" ? `cloud/${providerName}/${model}` : model;
}

export function emptyDraft(catalog: ProviderModelCatalogEntry[]): AccessDraft {
  const providers = new Map<string, ProviderSelection>();
  for (const entry of catalog) {
    providers.set(entry.name, {
      kind: entry.kind,
      all: false,
      models: new Set(),
    });
  }
  return { fullAccess: false, providers, unmatchedModels: [] };
}

/** Wire shape: providers[] grant all their models; models[] are flat grants. */
export function serializeDraft(draft: AccessDraft): ApiKeyAccess {
  if (draft.fullAccess) return { providers: [], models: [] };
  const providers: string[] = [];
  const models = new Set<string>();
  for (const [name, sel] of draft.providers) {
    if (sel.all) {
      providers.push(name);
      continue;
    }
    for (const m of sel.models) {
      models.add(catalogModelGrantId(name, sel.kind, m));
    }
  }
  for (const m of draft.unmatchedModels) models.add(m);
  return { providers, models: [...models] };
}

export function parseAccess(
  access: ApiKeyAccess,
  catalog: ProviderModelCatalogEntry[],
): AccessDraft {
  const draft = emptyDraft(catalog);
  const isEmpty =
    (access.providers?.length ?? 0) === 0 && (access.models?.length ?? 0) === 0;
  if (isEmpty) return { ...draft, fullAccess: true };

  for (const name of access.providers ?? []) {
    const sel = draft.providers.get(name);
    if (!sel) continue; // provider no longer in catalog — stale reference, skip
    sel.all = true;
  }

  type CatalogModelRef = { owner: string; model: string };
  const refsByGrantId = new Map<string, CatalogModelRef[]>();
  // Legacy saves stored bare cloud model ids from the catalog instead of
  // cloud/<provider>/<model>; match those so the selection survives the fix.
  const refsByLegacyCloudModel = new Map<string, CatalogModelRef[]>();
  const addRef = (
    map: Map<string, CatalogModelRef[]>,
    key: string,
    ref: CatalogModelRef,
  ) => {
    const refs = map.get(key) ?? [];
    refs.push(ref);
    map.set(key, refs);
  };
  for (const entry of catalog) {
    for (const model of entry.models) {
      const ref = { owner: entry.name, model };
      const grantId = catalogModelGrantId(entry.name, entry.kind, model);
      addRef(refsByGrantId, grantId, ref);
      if (entry.kind === "cloud") {
        addRef(refsByLegacyCloudModel, model, ref);
      }
    }
  }
  for (const model of access.models ?? []) {
    const refs =
      refsByGrantId.get(model) ?? refsByLegacyCloudModel.get(model) ?? [];
    if (refs.length === 0) {
      draft.unmatchedModels.push(model);
      continue;
    }
    for (const ref of refs) {
      draft.providers.get(ref.owner)?.models.add(ref.model);
    }
  }
  return draft;
}
