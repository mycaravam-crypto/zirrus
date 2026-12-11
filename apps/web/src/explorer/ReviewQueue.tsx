import { Anchor, Button, Group, Image, Loader, Paper, Stack, Text, Title } from "@mantine/core";
import { IconCircleCheck, IconPhotoOff } from "@tabler/icons-react";
import { useInfiniteQuery, useQuery } from "@tanstack/react-query";
import type { AssetSummary, ZirrusClient } from "@zirrus/api-client";
import { useId, useRef, useState } from "react";
import { ApiError, assetPath, decisionsFor, fetchAsset } from "../api";
import { t } from "../i18n";
import { DecisionButtons, Note, ReviewBadge, useReviewActions, useSelfApprovalBlocked, type ReviewAction } from "./AssetReview";
import { assetKey, reviewQueueKey } from "./keys";

/** Small pages: each row loads its asset's details for the revision sent in If-Match. */
const pageSize = 20;

/**
 * Review queue (ADR 0013 phase 3): active assets waiting for approval, longest waiting first, with
 * cursor paging. Approvers and administrators decide from the list; everyone with access can open
 * an asset in the detail pane. A decision removes the row, so focus moves to the heading and the
 * outcome is announced.
 * @param client API client.
 * @param catalogId Catalog whose queue is shown.
 * @param canDecide Whether the user may decide (catalog access admin or approver).
 * @param allowSelfApproval Whether the catalog lets uploaders approve their own assets.
 * @param onOpen Opens an asset in the detail pane.
 */
export function ReviewQueue({
  client,
  catalogId,
  canDecide,
  allowSelfApproval,
  onOpen,
}: {
  client: ZirrusClient;
  catalogId: string;
  canDecide: boolean;
  allowSelfApproval: boolean;
  onOpen: (assetId: string) => void;
}) {
  const heading = useRef<HTMLHeadingElement>(null);
  const headingId = useId();
  const [announcement, setAnnouncement] = useState<string | null>(null);
  const queue = useInfiniteQuery({
    queryKey: reviewQueueKey(catalogId),
    initialPageParam: undefined as string | undefined,
    queryFn: async ({ pageParam }) => {
      const { data, response } = await client.GET("/api/v1/catalogs/{catalogId}/review-queue", {
        params: { path: { catalogId }, query: { cursor: pageParam, limit: pageSize } },
      });
      if (data === undefined) throw new ApiError(response.status, "Could not load the review queue");
      return data;
    },
    getNextPageParam: (page) => page.nextCursor ?? undefined,
  });

  const onDone = (name: string, action: ReviewAction) => {
    setAnnouncement(t("queue.done", { name, message: t(`review.done.${action}`) }));
    heading.current?.focus(); // the row is about to disappear
  };

  const items = queue.data?.pages.flatMap((p) => p.items) ?? [];
  return (
    <Stack gap="md">
      <div>
        <Title order={3} size="h4" ref={heading} tabIndex={-1} className="detail-title" id={headingId}>
          {t("queue.heading")}
        </Title>
        <Text size="sm" c="dimmed">
          {t("queue.intro")}
        </Text>
      </div>
      <div role="status">
        {announcement !== null && (
          <Group gap={6} className="saved-note" wrap="nowrap">
            <IconCircleCheck size={16} aria-hidden="true" />
            <Text size="sm">{announcement}</Text>
          </Group>
        )}
      </div>
      {queue.isPending && (
        <Group justify="center" p="lg">
          <Loader aria-hidden="true" />
          <Text role="status" className="sr-only">
            {t("app.loading")}
          </Text>
        </Group>
      )}
      {queue.isError && <Note tone="error">{t("queue.failed")}</Note>}
      {queue.isSuccess && items.length === 0 && (
        <Paper p="xl" radius="lg" className="empty-state">
          <Text fw={600} ta="center">
            {t("queue.empty")}
          </Text>
        </Paper>
      )}
      {items.length > 0 && (
        <ul className="plain-list review-queue" aria-labelledby={headingId}>
          {items.map((item) => (
            <QueueRow
              key={item.id}
              client={client}
              catalogId={catalogId}
              item={item}
              canDecide={canDecide}
              allowSelfApproval={allowSelfApproval}
              onOpen={onOpen}
              onDone={(action) => onDone(item.fileName, action)}
            />
          ))}
        </ul>
      )}
      {queue.hasNextPage && (
        <Group justify="center">
          <Button variant="default" onClick={() => void queue.fetchNextPage()} loading={queue.isFetchingNextPage}>
            {t("assets.more")}
          </Button>
        </Group>
      )}
    </Stack>
  );
}

/**
 * One waiting asset: thumbnail, name, upload time and, for approvers, the decisions.
 * @param client API client.
 * @param catalogId Catalog of the asset.
 * @param item Queue entry.
 * @param canDecide Whether the user may decide.
 * @param allowSelfApproval Whether the catalog lets uploaders approve their own assets.
 * @param onOpen Opens the asset in the detail pane.
 * @param onDone Called after a successful decision.
 */
function QueueRow({
  client,
  catalogId,
  item,
  canDecide,
  allowSelfApproval,
  onOpen,
  onDone,
}: {
  client: ZirrusClient;
  catalogId: string;
  item: AssetSummary;
  canDecide: boolean;
  allowSelfApproval: boolean;
  onOpen: (assetId: string) => void;
  onDone: (action: ReviewAction) => void;
}) {
  return (
    <li>
      <Paper p="sm" radius="md" className="queue-row">
        <Group gap="md" wrap="nowrap" align="flex-start">
          <div className="queue-thumb">
            {item.state === "active" ? (
              <Image src={`${assetPath(catalogId, item.id)}/renditions/thumbnail`} alt="" w={72} h={72} fit="cover" radius="sm" loading="lazy" />
            ) : (
              <IconPhotoOff size={28} stroke={1.5} aria-hidden="true" />
            )}
          </div>
          <Stack gap={6} style={{ flex: 1, minWidth: 0 }}>
            <Group gap="xs" wrap="wrap">
              <Anchor component="button" type="button" fw={600} className="queue-name" onClick={() => onOpen(item.id)} aria-label={t("queue.open", { name: item.fileName })}>
                {item.fileName}
              </Anchor>
              <ReviewBadge status={item.reviewStatus} />
            </Group>
            <Text size="sm" c="dimmed">
              {t("queue.uploaded", { time: new Date(item.createdAt).toLocaleString() })}
            </Text>
            {canDecide && <QueueDecisions client={client} catalogId={catalogId} assetId={item.id} allowSelfApproval={allowSelfApproval} onDone={onDone} />}
          </Stack>
        </Group>
      </Paper>
    </li>
  );
}

/**
 * Decisions for a queue row. Loads the asset's details (shared with the detail pane's cache) for
 * the revision sent in If-Match, so a decision on an asset changed since the queue was shown fails
 * with 412 instead of applying to content the approver has not seen.
 */
function QueueDecisions({
  client,
  catalogId,
  assetId,
  allowSelfApproval,
  onDone,
}: {
  client: ZirrusClient;
  catalogId: string;
  assetId: string;
  allowSelfApproval: boolean;
  onDone: (action: ReviewAction) => void;
}) {
  const asset = useQuery({ queryKey: assetKey(catalogId, assetId), queryFn: () => fetchAsset(client, catalogId, assetId) });
  if (asset.isPending) return <Loader size="sm" aria-label={t("app.loading")} />;
  if (asset.isError) return <Note tone="error">{t("queue.assetFailed")}</Note>;
  return <LoadedDecisions client={client} catalogId={catalogId} asset={asset.data} allowSelfApproval={allowSelfApproval} onDone={onDone} />;
}

function LoadedDecisions({
  client,
  catalogId,
  asset,
  allowSelfApproval,
  onDone,
}: {
  client: ZirrusClient;
  catalogId: string;
  asset: Parameters<typeof useReviewActions>[2];
  allowSelfApproval: boolean;
  onDone: (action: ReviewAction) => void;
}) {
  const review = useReviewActions(client, catalogId, asset, onDone);
  const selfBlocked = useSelfApprovalBlocked(asset, allowSelfApproval);
  const actions = asset.state === "active" ? decisionsFor(asset.reviewStatus) : [];
  return <DecisionButtons review={review} actions={actions} selfBlocked={selfBlocked} showDone={false} />;
}
