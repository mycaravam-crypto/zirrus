import { Badge, Button, Group, Modal, Paper, Stack, Text, Textarea, Title } from "@mantine/core";
import { IconAlertCircle, IconAlertTriangle, IconCircleCheck, IconMessage } from "@tabler/icons-react";
import { useMutation, useQuery, useQueryClient, type UseQueryResult } from "@tanstack/react-query";
import type { AssetDetails, CurrentUserInfo, ReviewEntry, ZirrusClient } from "@zirrus/api-client";
import { useId, useState } from "react";
import { ApiError, csrfToken, decisionsFor, problemTitle, publishedReviewStatuses, uploaderOf, type ReviewDecision } from "../api";
import { t, tryTranslate } from "../i18n";
import { assetKey, assetsKey, catalogFacetsKey, reviewQueueKey, reviewsKey } from "./keys";

/** Badge color per review status; filled shades chosen for AA contrast with white text. */
const reviewColor: Record<string, string> = {
  pending: "violet.9",
  rejected: "red.9",
  "changes-requested": "grape.9",
  approved: "teal.9",
  "not-required": "gray.7",
};

/** A decision, or an editor's resubmission after changes were requested. */
export type ReviewAction = ReviewDecision | "resubmit";

/** Actions that need a reason, entered in a dialog. */
const needsComment = new Set<ReviewAction>(["reject", "revoke", "request-changes"]);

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
 * Review actions on one asset: approver decisions (POST …/review) and resubmission (POST
 * …/review/submit). Both send the shown revision in If-Match, so acting on a stale view fails with
 * 412; the asset is then reloaded and the conflict reported. Actions that need a reason open the
 * reason dialog first.
 * @param client API client.
 * @param catalogId Catalog of the asset.
 * @param asset Asset at the revision being shown.
 * @param onDone Called after a successful action (the review queue announces it).
 * @returns State and handlers for buttons and the reason dialog.
 */
export function useReviewActions(client: ZirrusClient, catalogId: string, asset: AssetDetails, onDone?: (action: ReviewAction) => void) {
  const queryClient = useQueryClient();
  const [dialog, setDialog] = useState<ReviewAction | null>(null);
  const [comment, setComment] = useState("");
  const [commentError, setCommentError] = useState<string | null>(null);
  const [done, setDone] = useState<ReviewAction | null>(null);
  const [conflict, setConflict] = useState(false);

  const mutation = useMutation({
    mutationFn: async ({ action, comment }: { action: ReviewAction; comment?: string }) => {
      const token = await csrfToken(client);
      const params = { path: { catalogId, assetId: asset.id }, header: { "If-Match": `"${asset.revision}"` } };
      const headers = { "X-CSRF-TOKEN": token };
      const { data, error, response } =
        action === "resubmit"
          ? await client.POST("/api/v1/catalogs/{catalogId}/assets/{assetId}/review/submit", { params, headers })
          : await client.POST("/api/v1/catalogs/{catalogId}/assets/{assetId}/review", { params, headers, body: { decision: action, comment } });
      if (data === undefined) throw new ApiError(response.status, problemTitle(error, `HTTP ${response.status}`));
      return data;
    },
    onMutate: () => {
      setDone(null);
      setConflict(false);
    },
    onSuccess: async (data, { action }) => {
      setDone(action);
      closeDialog();
      queryClient.setQueryData(assetKey(catalogId, asset.id), data);
      onDone?.(action);
      await Promise.all([
        queryClient.invalidateQueries({ queryKey: assetsKey(catalogId) }),
        queryClient.invalidateQueries({ queryKey: catalogFacetsKey(catalogId) }),
        queryClient.invalidateQueries({ queryKey: reviewQueueKey(catalogId) }),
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
          queryClient.invalidateQueries({ queryKey: reviewQueueKey(catalogId) }),
        ]);
      }
    },
  });

  function closeDialog() {
    setDialog(null);
    setComment("");
    setCommentError(null);
  }

  return {
    asset,
    mutation,
    dialog,
    comment,
    commentError,
    done,
    conflict,
    failure: mutation.isError && !conflict ? mutation.error.message : null,
    choose(action: ReviewAction) {
      if (needsComment.has(action)) {
        mutation.reset();
        setDialog(action);
      } else {
        mutation.mutate({ action });
      }
    },
    setComment(value: string) {
      setComment(value);
      setCommentError(null);
    },
    submitComment() {
      if (dialog === null) return;
      const trimmed = comment.trim();
      if (trimmed === "") {
        setCommentError(t("review.commentMissing"));
        return;
      }
      mutation.mutate({ action: dialog, comment: trimmed });
    },
    cancel() {
      closeDialog();
      mutation.reset();
    },
  };
}

type ReviewActions = ReturnType<typeof useReviewActions>;

/**
 * Whether the four-eyes rule blocks the signed-in user from approving this asset: they uploaded it
 * and the catalog does not allow self-approval. The server enforces the rule too (403).
 * @param asset Asset details.
 * @param allowSelfApproval The catalog's setting.
 * @returns True when Approve should be disabled.
 */
export function useSelfApprovalBlocked(asset: AssetDetails, allowSelfApproval: boolean) {
  const me = useQueryClient().getQueryData<CurrentUserInfo | null>(["me"]);
  const uploader = uploaderOf(asset);
  return !allowSelfApproval && me != null && uploader !== undefined && uploader === me.subject;
}

/**
 * Buttons for the actions valid in the asset's status, the four-eyes explanation, and feedback.
 * @param review Review actions of the asset.
 * @param actions Actions to offer.
 * @param selfBlocked Whether Approve is disabled by the four-eyes rule.
 * @param showDone Whether to show the success message here (the queue announces it itself).
 */
export function DecisionButtons({ review, actions, selfBlocked, showDone = true }: { review: ReviewActions; actions: ReviewAction[]; selfBlocked: boolean; showDone?: boolean }) {
  const ownUploadId = useId();
  const busy = review.mutation.isPending;
  return (
    <Stack gap="xs">
      {actions.length > 0 && (
        <Group gap="sm">
          {actions.map((action) => {
            const blocked = action === "approve" && selfBlocked;
            return (
              <Button
                key={action}
                variant={action === "approve" ? "filled" : "default"}
                color={action === "approve" ? "teal.9" : undefined}
                onClick={() => review.choose(action)}
                loading={busy && review.mutation.variables.action === action}
                disabled={busy || blocked}
                aria-describedby={blocked ? ownUploadId : undefined}
              >
                {t(`review.${action}`)}
              </Button>
            );
          })}
        </Group>
      )}
      {selfBlocked && actions.includes("approve") && (
        <Text size="sm" c="dimmed" id={ownUploadId}>
          {t("review.ownUpload")}
        </Text>
      )}
      {showDone && (
        <div role="status">
          {review.done !== null && (
            <Group gap={6} className="saved-note" wrap="nowrap">
              <IconCircleCheck size={16} aria-hidden="true" />
              <Text size="sm">{t(`review.done.${review.done}`)}</Text>
            </Group>
          )}
        </div>
      )}
      <div role="alert">
        {review.conflict && <Note tone="warning">{t("review.conflict")}</Note>}
        {review.failure !== null && review.dialog === null && <Note tone="error">{t("review.failed", { reason: review.failure })}</Note>}
      </div>
      <ReasonDialog review={review} />
    </Stack>
  );
}

/**
 * Dialog asking for the reason of a reject, revoke or change request. Focus starts in the reason
 * field and returns to the button that opened it.
 * @param review Review actions of the asset.
 */
function ReasonDialog({ review }: { review: ReviewActions }) {
  const action = review.dialog;
  const name = review.asset.fileName;
  const note = action === null ? undefined : tryTranslate(`review.${action}Note`);
  return (
    <Modal
      opened={action !== null}
      onClose={review.cancel}
      title={action === null ? "" : (tryTranslate(`review.${action}Title`, { name }) ?? name)}
      centered
      closeButtonProps={{ "aria-label": t("review.cancel") }}
    >
      {/* noValidate: the field stays marked required, but the inline message replaces the browser bubble. */}
      <form
        noValidate
        onSubmit={(event) => {
          event.preventDefault();
          review.submitComment();
        }}
      >
        <Stack gap="sm">
          {note !== undefined && <Text size="sm">{note}</Text>}
          <Textarea
            label={t("review.comment")}
            description={t("review.commentHint")}
            required
            autosize
            minRows={3}
            maxLength={maxComment}
            value={review.comment}
            error={review.commentError}
            onChange={(event) => review.setComment(event.currentTarget.value)}
            data-autofocus
          />
          <div role="alert">{review.failure !== null && <Note tone="error">{t("review.failed", { reason: review.failure })}</Note>}</div>
          <Group justify="flex-end" gap="sm">
            <Button variant="default" onClick={review.cancel}>
              {t("review.cancel")}
            </Button>
            <Button type="submit" color={action === "request-changes" ? undefined : "red.9"} loading={review.mutation.isPending}>
              {action === null ? "" : t(`review.${action}`)}
            </Button>
          </Group>
        </Stack>
      </form>
    </Modal>
  );
}

/**
 * Approval section of the detail pane (ADR 0013). Editors and up see the status, the history and,
 * when changes were requested, the approver's reason with a resubmit button. Approvers and
 * administrators also get the decisions valid for the status.
 * @param client API client.
 * @param catalogId Catalog of the asset.
 * @param asset Asset at the revision being shown.
 * @param canDecide Whether the user may decide (catalog access admin or approver).
 * @param allowSelfApproval Whether the catalog lets uploaders approve their own assets.
 */
export function AssetReview({
  client,
  catalogId,
  asset,
  canDecide,
  allowSelfApproval,
}: {
  client: ZirrusClient;
  catalogId: string;
  asset: AssetDetails;
  canDecide: boolean;
  allowSelfApproval: boolean;
}) {
  const headingId = useId();
  const review = useReviewActions(client, catalogId, asset);
  const selfBlocked = useSelfApprovalBlocked(asset, allowSelfApproval);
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

  const active = asset.state === "active";
  const changesRequested = active && asset.reviewStatus === "changes-requested";
  const actions: ReviewAction[] = canDecide && active ? decisionsFor(asset.reviewStatus) : [];
  if (changesRequested) actions.push("resubmit");
  const request = changesRequested ? history.data?.find((entry) => entry.decision === "request-changes") : undefined;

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

      {request !== undefined && (
        <Paper p="sm" radius="md" className="change-request">
          <Group gap={8} wrap="nowrap" align="flex-start">
            <IconMessage size={18} aria-hidden="true" className="change-request-icon" />
            <Stack gap={2}>
              <Text size="sm" fw={600}>
                {t("review.changesRequestedBy", { name: subjectLabel(request.subject) })}
              </Text>
              <Text size="sm" className="review-comment">
                {request.comment ?? ""}
              </Text>
              <Text size="sm" c="dimmed">
                {t("review.resubmitHint")}
              </Text>
            </Stack>
          </Group>
        </Paper>
      )}

      {canDecide && active && actions.length === 0 && (
        <Text size="sm" c="dimmed">
          {t("review.noDecisions")}
        </Text>
      )}
      <DecisionButtons review={review} actions={actions} selfBlocked={selfBlocked} />

      <ReviewHistory history={history} />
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
                <strong>{decisionLabel(entry.decision)}</strong> {t("review.by", { name: subjectLabel(entry.subject) })} ·{" "}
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

/** Reviewer name for display; the system subject is translated. */
function subjectLabel(subject: string) {
  return subject === "system" ? t("review.system") : subject;
}

/**
 * Localized history decision.
 * @param decision Kebab-case decision from the API, e.g. `request-changes`.
 * @returns The label, or the raw value for unknown decisions.
 */
function decisionLabel(decision: string) {
  return tryTranslate(`review.decision.${decision}`) ?? decision;
}
