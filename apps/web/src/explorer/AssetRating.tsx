import { Alert, Button, Group, Stack, Text, Title } from "@mantine/core";
import { IconAlertCircle, IconStar, IconStarFilled } from "@tabler/icons-react";
import { useMutation, useQueryClient } from "@tanstack/react-query";
import type { AssetDetails, ZirrusClient } from "@zirrus/api-client";
import { useId, useRef, useState, type KeyboardEvent } from "react";
import { rateAsset, type RatingSummary } from "../api";
import { formatDecimal, t } from "../i18n";
import { assetKey, assetsKey, catalogFacetsKey } from "./keys";

const starValues = [1, 2, 3, 4, 5] as const;

/**
 * Average, count and the caller's own star rating of an asset (ADR 0013). The stars are a radio
 * group: Tab moves into it, arrow keys, Home and End change the rating, Enter or Space sets the
 * focused star. Any user who can see an active asset may rate it.
 * @param client API client.
 * @param catalogId Catalog of the asset.
 * @param assetId Asset to rate.
 * @param rating Current rating summary from the asset details.
 */
export function AssetRating({ client, catalogId, assetId, rating }: { client: ZirrusClient; catalogId: string; assetId: string; rating: RatingSummary }) {
  const queryClient = useQueryClient();
  const headingId = useId();
  const hintId = useId();
  const stars = useRef<(HTMLButtonElement | null)[]>([]);
  const [hovered, setHovered] = useState<number | null>(null);
  const rate = useMutation({
    // One queue per asset, so quick changes reach the server in order and the last one wins.
    scope: { id: `rating-${catalogId}-${assetId}` },
    mutationFn: (value: number | null) => rateAsset(client, catalogId, assetId, value),
    onSuccess: async (summary) => {
      queryClient.setQueryData<AssetDetails>(assetKey(catalogId, assetId), (old) => (old === undefined ? old : { ...old, rating: summary }));
      await Promise.all([
        queryClient.invalidateQueries({ queryKey: assetsKey(catalogId) }), // tile averages, rating sort and filter
        queryClient.invalidateQueries({ queryKey: catalogFacetsKey(catalogId) }), // counts under a minimum rating
      ]);
    },
  });

  const mine = rate.isPending ? rate.variables : rating.mine;
  const shown = hovered ?? mine ?? 0;

  const choose = (value: number | null) => {
    if (value !== mine) rate.mutate(value);
  };

  const onKeyDown = (event: KeyboardEvent<HTMLButtonElement>, value: number) => {
    const next = { ArrowRight: value + 1, ArrowUp: value + 1, ArrowLeft: value - 1, ArrowDown: value - 1, Home: 1, End: 5 }[event.key];
    if (next === undefined) return;
    event.preventDefault();
    const clamped = Math.min(5, Math.max(1, next));
    stars.current[clamped - 1]?.focus();
    choose(clamped);
  };

  return (
    <Stack gap="xs" component="section" aria-labelledby={headingId}>
      <Title order={3} size="h5" id={headingId}>
        {t("rating.heading")}
      </Title>
      <Text size="sm" aria-live="polite">
        {rating.count > 0 && rating.average !== null
          ? t(rating.count === 1 ? "rating.summaryOne" : "rating.summaryMany", { average: formatDecimal(rating.average), count: rating.count })
          : t("rating.none")}
      </Text>
      <Group gap="sm" align="center" wrap="wrap">
        <div role="radiogroup" aria-label={t("rating.yours")} aria-describedby={hintId} className="star-group" onMouseLeave={() => setHovered(null)}>
          {starValues.map((value) => (
            <button
              key={value}
              ref={(element) => {
                stars.current[value - 1] = element;
              }}
              type="button"
              role="radio"
              aria-checked={mine === value}
              aria-label={t("rating.star", { stars: value })}
              tabIndex={value === (mine ?? 1) ? 0 : -1}
              className={`star${value <= shown ? " filled" : ""}`}
              onClick={() => choose(value)}
              onKeyDown={(event) => onKeyDown(event, value)}
              onMouseEnter={() => setHovered(value)}
            >
              {value <= shown ? <IconStarFilled size={24} aria-hidden="true" /> : <IconStar size={24} stroke={1.6} aria-hidden="true" />}
            </button>
          ))}
        </div>
        {mine !== null && mine !== undefined && (
          <Button size="xs" variant="default" onClick={() => choose(null)}>
            {t("rating.clear")}
          </Button>
        )}
      </Group>
      <Text size="sm" c="dimmed" id={hintId}>
        {mine !== null && mine !== undefined ? t("rating.mine", { stars: mine }) : t("rating.notRated")} {t("rating.hint")}
      </Text>
      {rate.isError && (
        <Alert color="red.9" variant="light" icon={<IconAlertCircle />} p="xs">
          <Text size="sm">{t("rating.failed", { reason: rate.error.message })}</Text>
        </Alert>
      )}
    </Stack>
  );
}
