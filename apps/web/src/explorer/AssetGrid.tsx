import { Alert, AspectRatio, Badge, Button, Center, CloseButton, Group, Image, NativeSelect, Paper, SimpleGrid, Skeleton, Stack, Text, TextInput, ThemeIcon, UnstyledButton } from "@mantine/core";
import { IconAlertCircle, IconAlertTriangle, IconBan, IconCloudUpload, IconLoader2, IconPhotoOff, IconSearch, IconShieldSearch, IconStarFilled } from "@tabler/icons-react";
import { useInfiniteQuery, useQueryClient, type InfiniteData } from "@tanstack/react-query";
import type { AssetPage, AssetSummary, ZirrusClient } from "@zirrus/api-client";
import { useEffect, useState, type ReactNode } from "react";
import { ApiError, assetPath, pendingStates, ratingOf, ratingQuery, type AssetSort } from "../api";
import { formatDecimal, t, type MessageKey } from "../i18n";
import { endSession } from "../queryClient";
import { ReviewBadge, reviewStatusLabel } from "./AssetReview";
import { useCategories } from "./CategoryNav";
import { assetsKey } from "./keys";

/** Badge color per lifecycle state; shades chosen for AA contrast on filled badges. */
export const stateColor: Record<string, string> = {
  uploading: "cyan.9",
  quarantined: "yellow.5",
  processing: "blue.8",
  active: "teal.9",
  rejected: "gray.8",
  failed: "red.9",
};

const stateIcon: Record<string, ReactNode> = {
  uploading: <IconCloudUpload size={30} stroke={1.5} />,
  quarantined: <IconShieldSearch size={30} stroke={1.5} />,
  processing: <IconLoader2 size={30} stroke={1.5} className="spin" />,
  rejected: <IconBan size={30} stroke={1.5} />,
  failed: <IconAlertTriangle size={30} stroke={1.5} />,
};

/** Review statuses offered in the filter, in workflow order. */
const reviewStatuses = ["pending", "approved", "rejected", "not-required"];

/** Columns by the grid's own width (container queries), so the detail pane does not squeeze cards. */
const gridCols = { base: 2, "540px": 3, "760px": 4, "1000px": 5 };

/**
 * Search box, rating filter, sort and thumbnail grid with cursor pagination. While any loaded asset is
 * still being scanned or processed, the first page is polled every 3 s and merged into the cache, so
 * states and thumbnails appear without a reload (and without refetching every loaded page).
 * @param client API client.
 * @param catalogId Catalog to list.
 * @param search Applied search term ("" for none).
 * @param onSearch Called with a new search term.
 * @param minRating Minimum average rating (1–5), or null for any.
 * @param onMinRating Called with a new minimum rating.
 * @param sort Sort order of the list.
 * @param onSort Called with a new sort order.
 * @param reviewStatus Review status filter, or null for any.
 * @param onReviewStatus Called with a new review status filter; omitted for viewers, who get no filter.
 * @param categoryId Category filter, or null.
 * @param onClearCategory Called to remove the category filter.
 * @param selected ID of the asset open in the detail pane, if any.
 * @param onSelect Called with an asset ID when a card is chosen.
 */
export function AssetGrid({
  client,
  catalogId,
  search,
  onSearch,
  minRating,
  onMinRating,
  sort,
  onSort,
  reviewStatus,
  onReviewStatus,
  categoryId,
  onClearCategory,
  selected,
  onSelect,
}: {
  client: ZirrusClient;
  catalogId: string;
  search: string;
  onSearch: (search: string) => void;
  minRating: number | null;
  onMinRating: (minRating: number | null) => void;
  sort: AssetSort;
  onSort: (sort: AssetSort) => void;
  reviewStatus: string | null;
  onReviewStatus?: (reviewStatus: string | null) => void;
  categoryId: string | null;
  onClearCategory: () => void;
  selected: string | null;
  onSelect: (assetId: string) => void;
}) {
  const [draft, setDraft] = useState(search);
  const assets = useAssetPages(client, catalogId, search, categoryId, minRating, sort, reviewStatus);
  const categories = useCategories(client, catalogId);
  const category = categories.data?.find((c) => c.id === categoryId);

  return (
    <Stack gap="lg">
      <form
        role="search"
        onSubmit={(event) => {
          event.preventDefault();
          onSearch(draft.trim());
        }}
      >
        <Group gap="sm" align="flex-end" wrap="nowrap">
          <TextInput
            id="asset-search"
            type="search"
            label={t("assets.search")}
            maxLength={200}
            value={draft}
            onChange={(event) => setDraft(event.currentTarget.value)}
            leftSection={<IconSearch size={16} aria-hidden="true" />}
            style={{ flex: 1 }}
          />
          <Button type="submit" variant="default">
            {t("assets.searchSubmit")}
          </Button>
        </Group>
        {/* Filter and sort apply as soon as they change; the search term still needs Search. */}
        <Group gap="sm" mt="sm" align="flex-end" className="search-options">
          <NativeSelect
            id="asset-min-rating"
            label={t("rating.minimum")}
            value={minRating === null ? "" : String(minRating)}
            onChange={(event) => onMinRating(event.currentTarget.value === "" ? null : Number(event.currentTarget.value))}
            data={[
              { value: "", label: t("rating.minAny") },
              ...[5, 4, 3, 2, 1].map((stars) => ({ value: String(stars), label: t("rating.minAtLeast", { stars }) })),
            ]}
          />
          <NativeSelect
            id="asset-sort"
            label={t("assets.sort")}
            value={sort}
            onChange={(event) => onSort(event.currentTarget.value === "rating" ? "rating" : "newest")}
            data={[
              { value: "newest", label: t("assets.sortNewest") },
              { value: "rating", label: t("assets.sortRating") },
            ]}
          />
          {onReviewStatus !== undefined && (
            <NativeSelect
              id="asset-review-status"
              label={t("review.filter")}
              value={reviewStatus ?? ""}
              onChange={(event) => onReviewStatus(event.currentTarget.value === "" ? null : event.currentTarget.value)}
              data={[
                { value: "", label: t("review.filterAny") },
                ...reviewStatuses.map((status) => ({ value: status, label: reviewStatusLabel(status) })),
              ]}
            />
          )}
        </Group>
      </form>
      {category !== undefined && (
        <Group gap={6}>
          <Badge size="lg" variant="light" radius="sm" tt="none" rightSection={<CloseButton size="xs" aria-label={t("categories.clear")} onClick={onClearCategory} />}>
            {t("categories.filtered", { name: category.name })}
          </Badge>
        </Group>
      )}
      <AssetResults assets={assets} catalogId={catalogId} selected={selected} onSelect={onSelect} searching={search !== "" || categoryId !== null || minRating !== null || reviewStatus !== null} />
    </Stack>
  );
}

/**
 * Pages of a catalog's assets, newest or highest rated first, optionally filtered by a search term,
 * category and minimum rating.
 * While any loaded asset is pending, polls only the first page and merges it into the cached pages:
 * known assets get their new state, and an unknown asset (a new upload) triggers one full refresh.
 * @param client API client.
 * @param catalogId Catalog to list.
 * @param search Search term, or empty for all assets.
 * @param categoryId Category filter, or null.
 * @param minRating Minimum average rating, or null.
 * @param sort Sort order; cursors are only valid with the sort they came from, so it is part of the key.
 * @param reviewStatus Review status filter, or null.
 * @returns The infinite query.
 */
function useAssetPages(
  client: ZirrusClient,
  catalogId: string,
  search: string,
  categoryId: string | null,
  minRating: number | null,
  sort: AssetSort,
  reviewStatus: string | null,
) {
  const queryClient = useQueryClient();
  const queryKey = [...assetsKey(catalogId), search, categoryId, minRating, sort, reviewStatus] as const;
  const fetchPage = async (cursor: string | undefined) => {
    const query = { cursor, q: search || undefined, categoryId: categoryId ?? undefined, ...ratingQuery(minRating, sort), reviewStatus: reviewStatus ?? undefined };
    const { data, response } = await client.GET("/api/v1/catalogs/{catalogId}/assets", {
      params: { path: { catalogId }, query },
    });
    if (data === undefined) throw new ApiError(response.status, "Could not load assets");
    return data;
  };
  const query = useInfiniteQuery({
    queryKey,
    initialPageParam: undefined as string | undefined,
    queryFn: ({ pageParam }) => fetchPage(pageParam),
    getNextPageParam: (page) => page.nextCursor ?? undefined,
  });

  const pending = query.data?.pages.some((p) => p.items.some((a) => pendingStates.has(a.state))) ?? false;
  useEffect(() => {
    if (!pending) return undefined;
    const timer = window.setInterval(() => {
      void fetchPage(undefined)
        .then((fresh) => {
          const current = queryClient.getQueryData<InfiniteData<AssetPage>>(queryKey);
          if (current === undefined) return;
          const known = new Set(current.pages.flatMap((p) => p.items.map((a) => a.id)));
          if (fresh.items.some((a) => !known.has(a.id))) {
            void queryClient.invalidateQueries({ queryKey });
            return;
          }
          const byId = new Map(fresh.items.map((a) => [a.id, a]));
          queryClient.setQueryData<InfiniteData<AssetPage>>(queryKey, {
            ...current,
            pages: current.pages.map((p) => ({ ...p, items: p.items.map((a) => byId.get(a.id) ?? a) })),
          });
        })
        .catch((error: unknown) => {
          if (error instanceof ApiError && error.status === 401) endSession(queryClient); // otherwise the next tick retries
        });
    }, 3000);
    return () => window.clearInterval(timer);
    // eslint-disable-next-line react-hooks/exhaustive-deps -- queryKey and fetchPage are derived from these values
  }, [pending, catalogId, search, categoryId, minRating, sort, reviewStatus, queryClient]);

  return query;
}

/**
 * Loading, error, empty and grid states of the asset list.
 * @param assets The query of asset pages.
 * @param catalogId Catalog being listed.
 * @param selected ID of the asset open in the detail pane, if any.
 * @param onSelect Called with an asset ID when a card is chosen.
 * @param searching Whether a search term is applied (changes the empty message).
 */
function AssetResults({
  assets,
  catalogId,
  selected,
  onSelect,
  searching,
}: {
  assets: ReturnType<typeof useAssetPages>;
  catalogId: string;
  selected: string | null;
  onSelect: (assetId: string) => void;
  searching: boolean;
}) {
  if (assets.isPending) {
    return (
      <>
        <Text role="status" className="sr-only">
          {t("app.loading")}
        </Text>
        <div className="asset-grid-container">
          <SimpleGrid type="container" cols={gridCols} spacing="md" aria-hidden="true">
            {Array.from({ length: 8 }, (_, i) => (
              <Skeleton key={i} radius="md" className="card-skeleton" />
            ))}
          </SimpleGrid>
        </div>
      </>
    );
  }
  if (assets.isError) {
    return (
      <Alert color="red.9" variant="light" icon={<IconAlertCircle />}>
        {t("assets.failed")}
      </Alert>
    );
  }
  const items = assets.data.pages.flatMap((p) => p.items);
  if (items.length === 0) {
    return (
      <Paper p="xl" radius="lg" className="empty-state">
        <Stack align="center" gap="xs">
          <ThemeIcon size={52} radius="xl" variant="light" color="gray" aria-hidden="true">
            {searching ? <IconSearch size={28} stroke={1.5} /> : <IconPhotoOff size={28} stroke={1.5} />}
          </ThemeIcon>
          <Text fw={600}>{t(searching ? "assets.searchEmpty" : "assets.empty")}</Text>
        </Stack>
      </Paper>
    );
  }

  return (
    <Stack gap="lg" align="center">
      <div className="asset-grid-container">
        <SimpleGrid type="container" component="ul" cols={gridCols} spacing="md" className="plain-list asset-grid">
          {items.map((asset) => (
            <li key={asset.id}>
              <UnstyledButton className="asset-card" aria-pressed={asset.id === selected} onClick={() => onSelect(asset.id)}>
                <Thumbnail catalogId={catalogId} asset={asset} />
                <span className="asset-card-body">
                  {/* The accessible name contains the visible text (WCAG 2.5.3): "Open <name> [state]". */}
                  <span className="asset-card-name">
                    <span className="sr-only">{t("assets.openPrefix")}</span> {asset.fileName}
                  </span>
                  <TileRating asset={asset} />
                  {asset.state === "active" && <ReviewBadge status={asset.reviewStatus} />}
                  {asset.state !== "active" && (
                    <Badge size="sm" variant="filled" color={stateColor[asset.state] ?? "gray.8"} className="asset-card-badge">
                      {stateLabel(asset.state)}
                    </Badge>
                  )}
                </span>
              </UnstyledButton>
            </li>
          ))}
        </SimpleGrid>
      </div>
      {assets.hasNextPage && (
        <Button variant="default" onClick={() => void assets.fetchNextPage()} loading={assets.isFetchingNextPage}>
          {t("assets.more")}
        </Button>
      )}
    </Stack>
  );
}

/**
 * Compact average and count on a tile, when the asset has ratings. The visible "4.3 (12)" is
 * spelled out for screen readers.
 * @param asset Asset to show.
 */
function TileRating({ asset }: { asset: AssetSummary }) {
  const rating = ratingOf(asset);
  if (rating.count === 0 || rating.average === null) return null;
  const average = formatDecimal(rating.average);
  return (
    <span className="asset-card-rating">
      <IconStarFilled size={14} aria-hidden="true" />
      <span aria-hidden="true">
        {average} ({rating.count})
      </span>
      <span className="sr-only">{t("rating.tile", { average, count: rating.count })}</span>
    </span>
  );
}

/**
 * Thumbnail of an active asset, or a state icon while it is processed.
 * @param catalogId Catalog of the asset.
 * @param asset Asset to show.
 */
function Thumbnail({ catalogId, asset }: { catalogId: string; asset: AssetSummary }) {
  return (
    <AspectRatio ratio={1} className="asset-card-thumb">
      {asset.state === "active" ? (
        <Image src={`${assetPath(catalogId, asset.id)}/renditions/thumbnail`} alt="" loading="lazy" width={160} height={160} fit="cover" />
      ) : (
        <Center className={`thumb-placeholder state-${asset.state}`} aria-hidden="true">
          {stateIcon[asset.state] ?? <IconPhotoOff size={30} stroke={1.5} />}
        </Center>
      )}
    </AspectRatio>
  );
}

/**
 * Localized lifecycle state.
 * @param state Lowercase state from the API, e.g. `processing`.
 * @returns The label in the UI language.
 */
export function stateLabel(state: string) {
  return t(`state.${state}` as MessageKey);
}
