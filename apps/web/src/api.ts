import type { UploadResult, ZirrusClient } from "@zirrus/api-client";

/** An API failure with its HTTP status; 401 means the session ended. */
export class ApiError extends Error {
  constructor(
    readonly status: number,
    message: string,
  ) {
    super(message);
  }
}

/** Problem details title, or a generic message. */
export function problemTitle(body: unknown, fallback: string): string {
  return typeof body === "object" && body !== null && "title" in body && typeof body.title === "string" ? body.title : fallback;
}

/** Fetches the antiforgery token sent with every unsafe request (X-CSRF-TOKEN). */
export async function csrfToken(client: ZirrusClient): Promise<string> {
  const { data, response } = await client.GET("/api/v1/antiforgery");
  if (data === undefined) throw new ApiError(response.status, "Could not load the CSRF token");
  return data.token;
}

/** Base path of an asset's endpoints. */
export const assetPath = (catalogId: string, assetId: string) => `/api/v1/catalogs/${catalogId}/assets/${assetId}`;

/**
 * Uploads one file with progress (fetch has no upload progress, so this uses XMLHttpRequest).
 * Cookies are sent automatically on the same origin; the CSRF token goes in the header.
 */
export function uploadFile(
  catalogId: string,
  file: File,
  token: string,
  onProgress: (percent: number) => void,
): Promise<UploadResult> {
  return new Promise((resolve, reject) => {
    const request = new XMLHttpRequest();
    request.open("POST", `/api/v1/catalogs/${catalogId}/assets`);
    request.setRequestHeader("X-CSRF-TOKEN", token);
    request.responseType = "json";
    request.upload.onprogress = (event) => {
      if (event.lengthComputable) onProgress(Math.round((event.loaded / event.total) * 100));
    };
    request.onload = () => {
      if (request.status === 201) {
        resolve(request.response as UploadResult);
      } else {
        reject(new ApiError(request.status, problemTitle(request.response, `HTTP ${request.status}`)));
      }
    };
    request.onerror = () => reject(new ApiError(0, "network error"));
    const form = new FormData();
    form.append("file", file, file.name);
    request.send(form);
  });
}

/** Human-readable byte size. */
export function formatBytes(bytes: number | string | null | undefined): string {
  const value = typeof bytes === "string" ? Number(bytes) : bytes;
  if (value === null || value === undefined || Number.isNaN(value)) return "–";
  const units = ["B", "KiB", "MiB", "GiB"];
  let size = value;
  let unit = 0;
  while (size >= 1024 && unit < units.length - 1) {
    size /= 1024;
    unit++;
  }
  return `${size.toFixed(unit === 0 ? 0 : 1)} ${units[unit]}`;
}

/** States in which the pipeline is still working; the UI polls while any asset is in one. */
export const pendingStates = new Set(["uploading", "quarantined", "processing"]);

/** An asset's ratings (ADR 0013): count, average (null when unrated) and the caller's own stars (null in lists). */
export interface RatingSummary {
  count: number;
  average: number | null;
  mine: number | null;
}

/** Sort orders of the asset list. */
export type AssetSort = "newest" | "rating";

/**
 * The rating summary of an asset from the API, if the server sent one.
 * The generated client predates ratings, so this reads the field defensively.
 * @param asset Asset details or list item.
 * @returns The summary, or undefined for servers without ratings.
 */
export function ratingOf(asset: object): RatingSummary | undefined {
  const rating = (asset as { rating?: unknown }).rating;
  if (typeof rating !== "object" || rating === null || !("count" in rating)) return undefined;
  const value = rating as { count: unknown; average?: unknown; mine?: unknown };
  return {
    count: Number(value.count),
    average: value.average === null || value.average === undefined ? null : Number(value.average),
    mine: typeof value.mine === "number" ? value.mine : null,
  };
}

/** Query parameters for the rating filter and sort; defaults are left out of the URL. */
export function ratingQuery(minRating: number | null, sort: AssetSort = "newest") {
  return { minRating: minRating ?? undefined, sort: sort === "newest" ? undefined : sort };
}

/** Calls an endpoint the generated client does not describe yet (same runtime, same middleware). */
type UntypedCall = (
  path: string,
  init: { params: { path: Record<string, string> }; headers: Record<string, string>; body?: unknown },
) => Promise<{ data?: unknown; error?: unknown; response: Response }>;

/**
 * Sets (stars 1–5) or removes (null) the caller's rating of an asset.
 * @param client API client.
 * @param catalogId Catalog of the asset.
 * @param assetId Asset to rate.
 * @param stars New rating, or null to remove it.
 * @returns The new rating summary.
 */
export async function rateAsset(client: ZirrusClient, catalogId: string, assetId: string, stars: number | null): Promise<RatingSummary> {
  const token = await csrfToken(client);
  const path = "/api/v1/catalogs/{catalogId}/assets/{assetId}/rating";
  const init = { params: { path: { catalogId, assetId } }, headers: { "X-CSRF-TOKEN": token } };
  const { data, error, response } =
    stars === null ? await (client.DELETE as unknown as UntypedCall)(path, init) : await (client.PUT as unknown as UntypedCall)(path, { ...init, body: { stars } });
  const summary = data === undefined ? undefined : ratingOf({ rating: data });
  if (summary === undefined) throw new ApiError(response.status, problemTitle(error, `HTTP ${response.status}`));
  return summary;
}
