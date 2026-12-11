import { Badge, Button, Group, Modal, Stack, Text, Textarea, Title } from "@mantine/core";
import { IconAlertCircle, IconAlertTriangle, IconCircleCheck } from "@tabler/icons-react";
import { useMutation, useQuery, useQueryClient, type UseQueryResult } from "@tanstack/react-query";
import type { AssetDetails, ReviewEntry, ZirrusClient } from "@zirrus/api-client";
import { useId, useState } from "react";
import { ApiError, csrfToken, decisionsFor, problemTitle, publishedReviewStatuses, type ReviewDecision } from "../api";
import { t, tryTranslate } from "../i18n";
import { assetKey, assetsKey, catalogFacetsKey, reviewsKey } from "./keys";

/** Badge color per review status; filled shades chosen for AA contrast with white text. */
const reviewColor: Record<string, string> = {
  pending: "violet.9",
  rejected: "red.9",
  "changes-requested": "grape.9",
  approved: "teal.9",
  "not-required": "gray.7",
};

/** Decisions that need a reason, entered in a dialog. */
const needsComment = new Set<ReviewDecision>(["reject", "revoke"]);

const maxComment = 1000;

/**
 * Localized review status.
 * @param status Kebab-case status from the API, e.g. `pending`.
 * @returns The label in the UI language, or the raw status for unknown values.
 */
export function reviewStatusLabel(status: string) {
  return tryTranslate(`review.status.${status}`) ?? status;
}

/**
 * Badge for statuses that keep an asset from viewers (pending, rejected, changes requested).
 * Published statuses render nothing unless `always` is set, so tiles stay uncluttered.
 * @param status Review status from the API.
 * @param size Badge size.
 * @param always Also show published statuses (approved, no approval needed).
 */
export function ReviewBadge({ status, size = "sm", always = false }: { status: string; size?: "sm" | "md"; always?: boolean }) {
  if (!always && publishedReviewStatuses.has(status)) return null;
  return (
    <Badge size={size} variant="filled" color={reviewColor[status] ?? "gray.8"} className="asset-card-badge">
      {reviewStatusLabel(status)}
    </Badge>
  );
}

/**
 * Inline problem message. The icon carries the color and the text keeps the body color, so it
 * stays readable in both color schemes.
 * @param tone Error (red) or warning (orange).
 * @param children Message text.
 */
export function Note({ tone, children }: { tone: "error" | "warning"; children: string }) {
  return (
    <Group gap={6} wrap="nowrap" align="flex-start" className={`note note-${tone}`}>
      {tone === "error" ? <IconAlertCircle size={18} aria-hidden="true" /> : <IconAlertTriangle size={18} aria-hidden="true" />}
      <Text size="sm">{children}</Text>
    </Group>
  );
}

/**
 * Approval section of the detail pane (ADR 0013 phase 2). Approvers and administrators see the
 * decisions valid for the current status; reject and revoke ask for a reason in a dialog. Every
 * decision sends the asset's ETag in If-Match, so a decision on a stale view fails with 412 and the
 * pane reloads. Editors and up see the review history.
 * @param client API client.
 * @param catalogId Catalog of the asset.
 * @param asset Asset at the revision being shown.
 * @param canDecide Whether the user may decide (catalog access admin or approver).
 */
export function AssetReview({ client, catalogId, asset, canDecide }: { client: ZirrusClient; catalogId: string; asset: AssetDetails; canDecide: boolean }) {
  const queryClient = useQueryClient();
  const headingId = useId();
  const [dialog, setDialog] = useState<ReviewDecision | null>(null);
  const [comment, setComment] = useState("");
  const [commentError, setCommentError] = useState<string | null>(null);
  const [done, setDone] = useState<ReviewDecision | null>(null);
  const [conflict, setConflict] = useState(false);

  const history = useQuery({
    queryKey: reviewsKey(catalogId, asset.id),
    queryFn: async () => {
      const { data, response } = await client.GET("/api/v1/catalogs/{catalogId}/assets/{assetId}/reviews", {
        params: { path: { catalogId, assetId: asset.id } },
      });
      if (data === undefined) throw new ApiError(response.status, "Could not load the review history");
      return data;
    },
  });

  const decide = useMutation({
    mutationFn: async (body: { decision: ReviewDecision; comment?: string }) => {
      const token = await csrfToken(client);
      const { data, error, response } = await client.POST("/api/v1/catalogs/{catalogId}/assets/{assetId}/review", {
        params: { path: { catalogId, assetId: asset.id }, header: { "If-Match": `"${asset.revision}"` } },
        headers: { "X-CSRF-TOKEN": token },
        body,
      });
      if (data === undefined) throw new ApiError(response.status, problemTitle(error, `HTTP ${response.status}`));
      return data;
    },
    onMutate: () => {
      setDone(null);
      setConflict(false);
    },
    onSuccess: async (data, body) => {
      setDone(body.decision);
      closeDialog();
      queryClient.setQueryData(assetKey(catalogId, asset.id), data);
      await Promise.all([
        queryClient.invalidateQueries({ queryKey: assetsKey(catalogId) }),
        queryClient.invalidateQueries({ queryKey: catalogFacetsKey(catalogId) }),
        queryClient.invalidateQueries({ queryKey: reviewsKey(catalogId, asset.id) }),
      ]);
    },
    onError: async (error) => {
      if (error instanceof ApiError && error.status === 412) {
        setConflict(true);
        closeDialog();
        await Promise.all([
          queryClient.invalidateQueries({ queryKey: assetKey(catalogId, asset.id) }),
          queryClient.invalidateQueries({ queryKey: reviewsKey(catalogId, asset.id) }),
        ]);
      }
    },
  });

  function closeDialog() {
    setDialog(null);
    setComment("");
    setCommentError(null);
  }

  const cancel = () => {
    closeDialog();
    decide.reset();
  };

  const choose = (decision: ReviewDecision) => {
    if (needsComment.has(decision)) {
      decide.reset();
      setDialog(decision);
    } else {
      decide.mutate({ decision });
    }
  };

  const submitComment = () => {
    if (dialog === null) return;
    const trimmed = comment.trim();
    if (trimmed === "") {
      setCommentError(t("review.commentMissing"));
      return;
    }
    decide.mutate({ decision: dialog, comment: trimmed });
  };

  const decisions = canDecide && asset.state === "active" ? decisionsFor(asset.reviewStatus) : [];
  const failure = decide.isError && !conflict ? decide.error.message : null;

  return (
    <Stack gap="sm" component="section" aria-labelledby={headingId}>
      <Group justify="space-between" align="center">
        <Title order={3} size="h5" id={headingId}>
          {t("review.heading")}
        </Title>
        <span>
          <span className="sr-only">{t("review.current")}: </span>
          <ReviewBadge status={asset.reviewStatus} size="md" always />
        </span>
      </Group>

      {canDecide && asset.state === "active" && decisions.length === 0 && (
        <Text size="sm" c="dimmed">
          {t("review.noDecisions")}
        </Text>
      )}
      {decisions.length > 0 && (
        <Group gap="sm">
          {decisions.map((decision) => (
            <Button
              key={decision}
              variant={decision === "approve" ? "filled" : "default"}
              color={decision === "approve" ? "teal.9" : undefined}
              onClick={() => choose(decision)}
              loading={decide.isPending && decide.variables.decision === decision}
              disabled={decide.isPending}
            >
              {t(`review.${decision}`)}
            </Button>
          ))}
        </Group>
      )}

      <div role="status">
        {done !== null && (
          <Group gap={6} className="saved-note" wrap="nowrap">
            <IconCircleCheck size={16} aria-hidden="true" />
            <Text size="sm">{t(`review.done.${done}`)}</Text>
          </Group>
        )}
      </div>
      <div role="alert">
        {conflict && <Note tone="warning">{t("review.conflict")}</Note>}
        {failure !== null && dialog === null && <Note tone="error">{t("review.failed", { reason: failure })}</Note>}
      </div>

      <ReviewHistory history={history} />

      <Modal
        opened={dialog !== null}
        onClose={cancel}
        title={dialog === "revoke" ? t("review.revokeTitle", { name: asset.fileName }) : t("review.rejectTitle", { name: asset.fileName })}
        centered
        closeButtonProps={{ "aria-label": t("review.cancel") }}
      >
        {/* noValidate: the field stays marked required, but the inline message replaces the browser bubble. */}
        <form
          noValidate
          onSubmit={(event) => {
            event.preventDefault();
            submitComment();
          }}
        >
          <Stack gap="sm">
            {dialog === "revoke" && <Text size="sm">{t("review.revokeNote")}</Text>}
            <Textarea
              label={t("review.comment")}
              description={t("review.commentHint")}
              required
              autosize
              minRows={3}
              maxLength={maxComment}
              value={comment}
              error={commentError}
              onChange={(event) => {
                setComment(event.currentTarget.value);
                setCommentError(null);
              }}
              data-autofocus
            />
            <div role="alert">{failure !== null && <Note tone="error">{t("review.failed", { reason: failure })}</Note>}</div>
            <Group justify="flex-end" gap="sm">
              <Button variant="default" onClick={cancel}>
                {t("review.cancel")}
              </Button>
              <Button type="submit" color="red.9" loading={decide.isPending}>
                {dialog === "revoke" ? t("review.revoke") : t("review.reject")}
              </Button>
            </Group>
          </Stack>
        </form>
      </Modal>
    </Stack>
  );
}

/**
 * Compact review history: decision, reviewer, time and comment, newest first.
 * @param history The history query.
 */
function ReviewHistory({ history }: { history: UseQueryResult<ReviewEntry[]> }) {
  const headingId = useId();
  return (
    <Stack gap={6} component="section" aria-labelledby={headingId}>
      <Title order={4} size="sm" id={headingId}>
        {t("review.history")}
      </Title>
      {history.isError && (
        <Text size="sm" c="dimmed">
          {t("review.historyFailed")}
        </Text>
      )}
      {history.isSuccess && history.data.length === 0 && (
        <Text size="sm" c="dimmed">
          {t("review.historyEmpty")}
        </Text>
      )}
      {history.isSuccess && history.data.length > 0 && (
        <ol className="plain-list review-history">
          {history.data.map((entry) => (
            <li key={`${entry.createdAt}-${entry.decision}`}>
              <Text size="sm">
                <strong>{decisionLabel(entry.decision)}</strong> {t("review.by", { name: entry.subject === "system" ? t("review.system") : entry.subject })} ·{" "}
                <time dateTime={entry.createdAt}>{new Date(entry.createdAt).toLocaleString()}</time>
              </Text>
              {entry.comment && (
                <Text size="sm" c="dimmed" className="review-comment">
                  {entry.comment}
                </Text>
              )}
            </li>
          ))}
        </ol>
      )}
    </Stack>
  );
}

/**
 * Localized history decision.
 * @param decision Kebab-case decision from the API, e.g. `approval-disabled`.
 * @returns The label, or the raw value for unknown decisions.
 */
function decisionLabel(decision: string) {
  return tryTranslate(`review.decision.${decision}`) ?? decision;
}
