import { Button, Group, NativeSelect, Stack, Table, Text, TextInput, Title, VisuallyHidden } from "@mantine/core";
import { IconCircleCheck } from "@tabler/icons-react";
import { useMutation, useQuery, useQueryClient } from "@tanstack/react-query";
import type { CatalogMember, ZirrusClient } from "@zirrus/api-client";
import { useState } from "react";
import { ApiError, csrfToken, problemTitle } from "../api";
import { t, type MessageKey } from "../i18n";
import { Note } from "./AssetReview";
import { membersKey } from "./keys";

/** Roles an administrator can grant, least to most privileged. */
const roles = ["viewer", "editor", "approver"] as const;
type Role = (typeof roles)[number];

const roleOptions = () => roles.map((role) => ({ value: role, label: t(`members.role.${role}` as MessageKey) }));

/**
 * Catalog members and their roles, for organization administrators (ADR 0013 adds the approver
 * role). Lists members, changes a role in place, grants a role to a new subject, and removes members.
 * @param client API client.
 * @param catalogId Catalog.
 */
export function CatalogMembers({ client, catalogId }: { client: ZirrusClient; catalogId: string }) {
  const queryClient = useQueryClient();
  const [subject, setSubject] = useState("");
  const [role, setRole] = useState<Role>("viewer");
  const [message, setMessage] = useState<string | null>(null);

  const members = useQuery({
    queryKey: membersKey(catalogId),
    queryFn: async () => {
      const { data, error, response } = await client.GET("/api/v1/catalogs/{catalogId}/members", { params: { path: { catalogId } } });
      if (data === undefined) throw new ApiError(response.status, problemTitle(error, `HTTP ${response.status}`));
      return data;
    },
  });

  const grant = useMutation({
    mutationFn: async ({ subject, role }: { subject: string; role: Role; added: boolean }) => {
      const token = await csrfToken(client);
      const { data, error, response } = await client.PUT("/api/v1/catalogs/{catalogId}/members/{subject}", {
        params: { path: { catalogId, subject } },
        headers: { "X-CSRF-TOKEN": token },
        body: { role },
      });
      if (data === undefined) throw new ApiError(response.status, problemTitle(error, `HTTP ${response.status}`));
      return data;
    },
    onMutate: () => setMessage(null),
    onSuccess: async (member, { added }) => {
      const role = t(`members.role.${member.role}` as MessageKey);
      setMessage(t(added ? "members.added" : "members.changed", { subject: member.subject, role }));
      if (added) setSubject("");
      await queryClient.invalidateQueries({ queryKey: membersKey(catalogId) });
    },
  });

  const remove = useMutation({
    mutationFn: async (subject: string) => {
      const token = await csrfToken(client);
      const { error, response } = await client.DELETE("/api/v1/catalogs/{catalogId}/members/{subject}", {
        params: { path: { catalogId, subject } },
        headers: { "X-CSRF-TOKEN": token },
      });
      if (!response.ok) throw new ApiError(response.status, problemTitle(error, `HTTP ${response.status}`));
    },
    onMutate: () => setMessage(null),
    onSuccess: async (_, subject) => {
      setMessage(t("members.removed", { subject }));
      await queryClient.invalidateQueries({ queryKey: membersKey(catalogId) });
    },
  });

  const busy = grant.isPending || remove.isPending;
  const failure = grant.error ?? remove.error;
  const trimmed = subject.trim();
  const list: CatalogMember[] = members.data ?? [];

  return (
    <Stack gap="md" aria-labelledby="members-heading" component="section">
      <div>
        <Title order={3} id="members-heading">
          {t("members.heading")}
        </Title>
        <Text c="dimmed" size="sm">
          {t("members.intro")}
        </Text>
      </div>

      <Stack gap={4} component="ul" className="role-legend" aria-label={t("members.legend")}>
        {roles.map((r) => (
          <Text component="li" size="sm" key={r}>
            <strong>{t(`members.role.${r}` as MessageKey)}</strong>: {t(`members.roleHint.${r}` as MessageKey)}
          </Text>
        ))}
      </Stack>

      {members.isError ? (
        <div role="alert">
          <Note tone="error">{t("members.failed")}</Note>
        </div>
      ) : members.isPending ? (
        <Text size="sm" c="dimmed">
          {t("members.loading")}
        </Text>
      ) : list.length === 0 ? (
        <Text size="sm">{t("members.empty")}</Text>
      ) : (
        <Table verticalSpacing="xs" aria-labelledby="members-heading">
          <Table.Thead>
            <Table.Tr>
              <Table.Th scope="col">{t("members.subject")}</Table.Th>
              <Table.Th scope="col">{t("members.role")}</Table.Th>
              <Table.Th scope="col">
                <VisuallyHidden>{t("members.actions")}</VisuallyHidden>
              </Table.Th>
            </Table.Tr>
          </Table.Thead>
          <Table.Tbody>
            {list.map((member) => (
              <Table.Tr key={member.subject}>
                <Table.Td className="member-subject">{member.subject}</Table.Td>
                <Table.Td>
                  <NativeSelect
                    aria-label={t("members.roleOf", { subject: member.subject })}
                    data={roleOptions()}
                    value={member.role}
                    disabled={busy}
                    onChange={(event) => {
                      const value = event.currentTarget.value as Role;
                      if (value !== member.role) grant.mutate({ subject: member.subject, role: value, added: false });
                    }}
                    w={160}
                  />
                </Table.Td>
                <Table.Td ta="right">
                  <Button
                    variant="default"
                    size="xs"
                    disabled={busy}
                    aria-label={t("members.removeOf", { subject: member.subject })}
                    onClick={() => remove.mutate(member.subject)}
                  >
                    {t("members.remove")}
                  </Button>
                </Table.Td>
              </Table.Tr>
            ))}
          </Table.Tbody>
        </Table>
      )}

      <form
        onSubmit={(event) => {
          event.preventDefault();
          if (trimmed !== "") grant.mutate({ subject: trimmed, role, added: true });
        }}
      >
        <Group align="flex-end" gap="sm">
          <TextInput
            label={t("members.newSubject")}
            description={t("members.newSubjectHint")}
            value={subject}
            onChange={(event) => setSubject(event.currentTarget.value)}
            disabled={busy}
            w={280}
          />
          <NativeSelect
            label={t("members.newRole")}
            data={roleOptions()}
            value={role}
            onChange={(event) => setRole(event.currentTarget.value as Role)}
            disabled={busy}
            w={160}
          />
          <Button type="submit" disabled={trimmed === ""} loading={grant.isPending && grant.variables.added}>
            {t("members.add")}
          </Button>
        </Group>
      </form>

      <div role="status">
        {message !== null && (
          <Group gap={6} className="saved-note" wrap="nowrap">
            <IconCircleCheck size={16} aria-hidden="true" />
            <Text size="sm">{message}</Text>
          </Group>
        )}
      </div>
      <div role="alert">{failure && !busy && <Note tone="error">{t("members.saveFailed", { reason: failure.message })}</Note>}</div>
    </Stack>
  );
}
