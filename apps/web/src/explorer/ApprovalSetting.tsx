import { Button, Group, Modal, Stack, Switch, Text } from "@mantine/core";
import { IconCircleCheck } from "@tabler/icons-react";
import { useMutation, useQueryClient } from "@tanstack/react-query";
import type { CatalogSummary, ZirrusClient } from "@zirrus/api-client";
import { useState } from "react";
import { ApiError, csrfToken, problemTitle } from "../api";
import { t } from "../i18n";
import { Note } from "./AssetReview";
import { assetsKey, catalogFacetsKey, reviewQueueKey } from "./keys";

/** One setting change; PATCH leaves omitted fields unchanged. */
type Change = { requiresApproval: boolean } | { allowSelfApproval: boolean };

/**
 * Approval settings for administrators (ADR 0013): "Require approval" and "Uploaders may approve
 * their own images". Turning approval off publishes every held asset at once, so it asks for
 * confirmation first and then reports how many were published.
 * @param client API client.
 * @param catalog Catalog whose settings are shown.
 */
export function ApprovalSetting({ client, catalog }: { client: ZirrusClient; catalog: CatalogSummary }) {
  const queryClient = useQueryClient();
  const [confirming, setConfirming] = useState(false);
  const [message, setMessage] = useState<string | null>(null);
  const save = useMutation({
    mutationFn: async (change: Change) => {
      const token = await csrfToken(client);
      const { data, error, response } = await client.PATCH("/api/v1/catalogs/{catalogId}", {
        params: { path: { catalogId: catalog.id } },
        headers: { "X-CSRF-TOKEN": token },
        body: change,
      });
      if (data === undefined) throw new ApiError(response.status, problemTitle(error, `HTTP ${response.status}`));
      return data;
    },
    onMutate: () => setMessage(null),
    onSuccess: async (data, change) => {
      setConfirming(false);
      if ("requiresApproval" in change) {
        setMessage(data.requiresApproval ? t("approval.on") : t("approval.off", { count: Number(data.publishedAssets) }));
      } else {
        setMessage(data.allowSelfApproval ? t("approval.selfOn") : t("approval.selfOff"));
      }
      queryClient.setQueryData<CatalogSummary[]>(["catalogs"], (old) =>
        old?.map((c) => (c.id === catalog.id ? { ...c, requiresApproval: data.requiresApproval, allowSelfApproval: data.allowSelfApproval } : c)),
      );
      if ("requiresApproval" in change && !data.requiresApproval) {
        // Held assets were published: lists, counts, the queue and open details change.
        await Promise.all([
          queryClient.invalidateQueries({ queryKey: assetsKey(catalog.id) }),
          queryClient.invalidateQueries({ queryKey: catalogFacetsKey(catalog.id) }),
          queryClient.invalidateQueries({ queryKey: reviewQueueKey(catalog.id) }),
          queryClient.invalidateQueries({ queryKey: ["asset", catalog.id] }),
          queryClient.invalidateQueries({ queryKey: ["reviews", catalog.id] }),
        ]);
      }
    },
  });

  return (
    <Stack gap="xs">
      <Switch
        label={t("approval.setting")}
        description={t("approval.settingHint")}
        checked={catalog.requiresApproval}
        disabled={save.isPending}
        onChange={(event) => {
          if (event.currentTarget.checked) save.mutate({ requiresApproval: true });
          else setConfirming(true);
        }}
      />
      <Switch
        label={t("approval.selfSetting")}
        description={t("approval.selfHint")}
        checked={catalog.allowSelfApproval}
        disabled={save.isPending}
        onChange={(event) => save.mutate({ allowSelfApproval: event.currentTarget.checked })}
      />
      <div role="status">
        {message !== null && (
          <Group gap={6} className="saved-note" wrap="nowrap">
            <IconCircleCheck size={16} aria-hidden="true" />
            <Text size="sm">{message}</Text>
          </Group>
        )}
      </div>
      <div role="alert">{save.isError && !confirming && <Note tone="error">{t("approval.failed", { reason: save.error.message })}</Note>}</div>
      <Modal
        opened={confirming}
        onClose={() => setConfirming(false)}
        title={t("approval.confirmTitle")}
        centered
        closeButtonProps={{ "aria-label": t("review.cancel") }}
      >
        <Stack gap="sm">
          <Text size="sm">{t("approval.confirmText")}</Text>
          <div role="alert">{save.isError && <Note tone="error">{t("approval.failed", { reason: save.error.message })}</Note>}</div>
          <Group justify="flex-end" gap="sm">
            <Button variant="default" onClick={() => setConfirming(false)} data-autofocus>
              {t("review.cancel")}
            </Button>
            <Button color="red.9" onClick={() => save.mutate({ requiresApproval: false })} loading={save.isPending}>
              {t("approval.confirm")}
            </Button>
          </Group>
        </Stack>
      </Modal>
    </Stack>
  );
}
