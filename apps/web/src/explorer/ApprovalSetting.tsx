import { Button, Group, Modal, Stack, Switch, Text } from "@mantine/core";
import { IconCircleCheck } from "@tabler/icons-react";
import { useMutation, useQueryClient } from "@tanstack/react-query";
import type { CatalogSummary, ZirrusClient } from "@zirrus/api-client";
import { useState } from "react";
import { ApiError, csrfToken, problemTitle } from "../api";
import { t } from "../i18n";
import { Note } from "./AssetReview";
import { assetsKey, catalogFacetsKey } from "./keys";

/**
 * "Require approval" switch for administrators (ADR 0013). Turning approval off publishes every
 * held asset at once, so it asks for confirmation first and then reports how many were published.
 * @param client API client.
 * @param catalog Catalog whose setting is shown.
 */
export function ApprovalSetting({ client, catalog }: { client: ZirrusClient; catalog: CatalogSummary }) {
  const queryClient = useQueryClient();
  const [confirming, setConfirming] = useState(false);
  const [result, setResult] = useState<{ requiresApproval: boolean; published: number } | null>(null);
  const save = useMutation({
    mutationFn: async (requiresApproval: boolean) => {
      const token = await csrfToken(client);
      const { data, error, response } = await client.PATCH("/api/v1/catalogs/{catalogId}", {
        params: { path: { catalogId: catalog.id } },
        headers: { "X-CSRF-TOKEN": token },
        body: { requiresApproval },
      });
      if (data === undefined) throw new ApiError(response.status, problemTitle(error, `HTTP ${response.status}`));
      return data;
    },
    onMutate: () => setResult(null),
    onSuccess: async (data) => {
      setConfirming(false);
      setResult({ requiresApproval: data.requiresApproval, published: Number(data.publishedAssets) });
      queryClient.setQueryData<CatalogSummary[]>(["catalogs"], (old) =>
        old?.map((c) => (c.id === catalog.id ? { ...c, requiresApproval: data.requiresApproval } : c)),
      );
      await Promise.all([
        queryClient.invalidateQueries({ queryKey: assetsKey(catalog.id) }),
        queryClient.invalidateQueries({ queryKey: catalogFacetsKey(catalog.id) }),
        queryClient.invalidateQueries({ queryKey: ["asset", catalog.id] }),
        queryClient.invalidateQueries({ queryKey: ["reviews", catalog.id] }),
      ]);
    },
  });

  return (
    <Stack gap={6}>
      <Switch
        label={t("approval.setting")}
        description={t("approval.settingHint")}
        checked={catalog.requiresApproval}
        disabled={save.isPending}
        onChange={(event) => {
          if (event.currentTarget.checked) save.mutate(true);
          else setConfirming(true);
        }}
      />
      <div role="status">
        {result !== null && (
          <Group gap={6} className="saved-note" wrap="nowrap">
            <IconCircleCheck size={16} aria-hidden="true" />
            <Text size="sm">{result.requiresApproval ? t("approval.on") : t("approval.off", { count: result.published })}</Text>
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
            <Button color="red.9" onClick={() => save.mutate(false)} loading={save.isPending}>
              {t("approval.confirm")}
            </Button>
          </Group>
        </Stack>
      </Modal>
    </Stack>
  );
}
