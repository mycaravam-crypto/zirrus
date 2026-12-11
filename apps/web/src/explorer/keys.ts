/** Query key of a catalog's asset list; uploads and edits invalidate it. */
export const assetsKey = (catalogId: string) => ["assets", catalogId] as const;

/** Query key of one asset; the metadata editor refreshes it after a conflict. */
export const assetKey = (catalogId: string, assetId: string) => ["asset", catalogId, assetId] as const;

/** Query key of a catalog's category tree. */
export const categoriesKey = (catalogId: string) => ["categories", catalogId] as const;

/** Query key of the categories one asset is assigned to. */
export const assetCategoriesKey = (catalogId: string, assetId: string) => ["asset-categories", catalogId, assetId] as const;

/** Query key prefix of all facet counts of a catalog; rating changes invalidate it. */
export const catalogFacetsKey = (catalogId: string) => ["facets", catalogId] as const;

/** Query key of facet counts for a catalog, search term, minimum rating and review status. */
export const facetsKey = (catalogId: string, search: string, minRating: number | null, reviewStatus: string | null) =>
  [...catalogFacetsKey(catalogId), search, minRating, reviewStatus] as const;

/** Query key of an asset's review history. */
export const reviewsKey = (catalogId: string, assetId: string) => ["reviews", catalogId, assetId] as const;

/** Query key of a catalog's metadata schema. */
export const schemaKey = (catalogId: string) => ["schema", catalogId] as const;

/** Query key prefix of a catalog's review queue pages. */
export const reviewQueueKey = (catalogId: string) => ["review-queue", catalogId] as const;

/** Members of a catalog (administrators). */
export const membersKey = (catalogId: string) => ["members", catalogId] as const;
