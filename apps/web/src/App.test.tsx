import { MantineProvider } from "@mantine/core";
import { QueryClientProvider } from "@tanstack/react-query";
import { fireEvent, render, screen, waitFor, within } from "@testing-library/react";
import { createZirrusClient } from "@zirrus/api-client";
import { afterEach, expect, test, vi } from "vitest";
import { App } from "./App";
import { detectLanguage, formatDecimal, setLanguage, t } from "./i18n";
import { createQueryClient } from "./queryClient";
import { theme } from "./theme";

afterEach(() => {
  vi.unstubAllGlobals();
  setLanguage("en");
});

const catalogId = "8c6f9b1e-0000-4000-8000-000000000001";
const assetId = "3f0e1d2c-0000-4000-8000-0000000000a1";
const json = (status: number, body: unknown) =>
  new Response(JSON.stringify(body), { status, headers: { "Content-Type": "application/json" } });

const me = (name = "Erin") => () => json(200, { subject: "u1", name, isOrganizationAdmin: false });
const catalogs = (access: string, requiresApproval = false, allowSelfApproval = false) => () =>
  json(200, [{ id: catalogId, name: "Press photos", createdAt: "2026-11-26T12:00:00Z", access, requiresApproval, allowSelfApproval }]);
const csrf = () => json(200, { token: "t0k3n", formFieldName: "__RequestVerificationToken" });
const summary = { id: assetId, fileName: "harbour.jpg", mediaType: "image/jpeg", sizeBytes: 2048, state: "active", statusReason: null, createdAt: "2026-11-26T12:00:00Z", updatedAt: "2026-11-26T12:00:00Z", rating: { count: 0, average: null, mine: null }, reviewStatus: "not-required" };
const details = (overrides: Record<string, unknown> = {}) => ({
  ...summary,
  catalogId,
  sha256: "ab".repeat(32),
  uploadedByYou: false,
  metadata: { title: "Harbour", rating: 5 },
  revision: 4,
  ...overrides,
});

type Route = (request: Request) => Response | Promise<Response>;

/** Endpoints every explorer view calls; tests override them as needed. */
const defaults: Record<string, Route> = {
  [`GET /api/v1/catalogs/${catalogId}/metadata-schema`]: () => json(200, { version: 0, fields: [] }),
  [`GET /api/v1/catalogs/${catalogId}/categories`]: () => json(200, []),
  [`GET /api/v1/catalogs/${catalogId}/assets/facets`]: () => json(200, { total: 0, categories: [] }),
  [`GET /api/v1/catalogs/${catalogId}/assets/${assetId}/categories`]: () => json(200, []),
  [`GET /api/v1/catalogs/${catalogId}/assets/${assetId}/reviews`]: () => json(200, []),
};

/** Renders the app with fetch routed by "METHOD /path"; returns the recorded requests. */
function renderWith(overrides: Record<string, Route>) {
  const routes = { ...defaults, ...overrides };
  const requests: Request[] = [];
  vi.stubGlobal(
    "fetch",
    vi.fn((request: Request) => {
      requests.push(request);
      const url = new URL(request.url);
      const route = routes[`${request.method} ${url.pathname}`];
      return Promise.resolve(route ? route(request) : json(404, {}));
    }),
  );
  render(
    <MantineProvider theme={theme} env="test">
      <QueryClientProvider client={createQueryClient({ retry: false })}>
        <App client={createZirrusClient("http://localhost")} />
      </QueryClientProvider>
    </MantineProvider>,
  );
  return requests;
}

const assetsPath = `/api/v1/catalogs/${catalogId}/assets`;
const assetUrl = `${assetsPath}/${assetId}`;

test("anonymous visitors get a sign-in link", async () => {
  renderWith({ "GET /api/v1/me": () => json(401, {}) });
  expect(await screen.findByRole("link", { name: "Sign in" })).toHaveAttribute("href", "/login?returnUrl=/");
});

test("shows an error when the API fails", async () => {
  renderWith({ "GET /api/v1/me": () => json(500, {}) });
  expect(await screen.findByRole("alert")).toHaveTextContent("Could not reach the server.");
});

test("signed-in users see catalogs with access and a sign-out form", async () => {
  renderWith({ "GET /api/v1/me": me(), "GET /api/v1/catalogs": catalogs("editor"), "GET /api/v1/antiforgery": csrf });
  expect(await screen.findByRole("button", { name: /Press photos/ })).toHaveTextContent("editor") // access badge;
  const form = (await screen.findByRole("button", { name: "Sign out" })).closest("form");
  expect(form).toHaveAttribute("action", "/logout");
  expect(form?.querySelector('input[name="__RequestVerificationToken"]')).toHaveValue("t0k3n");
});

test("viewers browse and open assets but get no upload, retry or edit actions", async () => {
  renderWith({
    "GET /api/v1/me": me("Victor"),
    "GET /api/v1/catalogs": catalogs("viewer"),
    "GET /api/v1/antiforgery": csrf,
    [`GET ${assetsPath}`]: () => json(200, { items: [summary], nextCursor: null }),
    [`GET ${assetUrl}`]: () => json(200, details()),
  });
  fireEvent.click(await screen.findByRole("button", { name: /Press photos/ }));
  fireEvent.click(await screen.findByRole("button", { name: /^Open\s+harbour\.jpg/ }));

  const pane = await screen.findByRole("complementary", { name: "harbour.jpg" });
  expect(within(pane).getByRole("img", { name: "Preview of harbour.jpg" })).toHaveAttribute("src", `${assetUrl}/renditions/preview`);
  expect(within(pane).getByRole("link", { name: "Download original" })).toHaveAttribute("href", `${assetUrl}/content`);
  expect(await within(pane).findByText("You can view but not change this asset.")).toBeInTheDocument();
  expect(screen.queryByRole("button", { name: "Save metadata" })).not.toBeInTheDocument();
  expect(screen.queryByLabelText(/Choose images/)).not.toBeInTheDocument();
  expect(screen.queryByRole("button", { name: "Retry processing" })).not.toBeInTheDocument();
});

test("editors save metadata with If-Match and see a conflict on 412", async () => {
  let saves = 0;
  const requests = renderWith({
    "GET /api/v1/me": me(),
    "GET /api/v1/catalogs": catalogs("editor"),
    "GET /api/v1/antiforgery": csrf,
    [`GET ${assetsPath}`]: () => json(200, { items: [summary], nextCursor: null }),
    [`GET ${assetUrl}`]: () => json(200, details()),
    [`PUT ${assetUrl}/metadata`]: () => (++saves === 1 ? json(200, details({ metadata: { title: "Quay", rating: 5 }, revision: 5 })) : json(412, { title: "stale" })),
  });
  fireEvent.click(await screen.findByRole("button", { name: /Press photos/ }));
  fireEvent.click(await screen.findByRole("button", { name: /^Open\s+harbour\.jpg/ }));
  const value = await screen.findByDisplayValue("Harbour");
  expect(screen.getByText("(Structured value (edited in a later version))")).toBeInTheDocument();

  fireEvent.change(value, { target: { value: "Quay" } });
  fireEvent.click(screen.getByRole("button", { name: "Save metadata" }));
  expect(await screen.findByText("Metadata saved.")).toBeInTheDocument();
  const [put] = requests.filter((r) => r.method === "PUT");
  if (put === undefined) throw new Error("no PUT was sent");
  expect(put.headers.get("If-Match")).toBe('"4"');
  expect(put.headers.get("X-CSRF-TOKEN")).toBe("t0k3n");
  expect(await put.clone().json()).toEqual({ title: "Quay", rating: 5 }); // structured values kept

  fireEvent.click(await screen.findByRole("button", { name: "Save metadata" }));
  expect(await screen.findByText(/Someone else changed this asset/)).toBeInTheDocument();
  const resent = requests.filter((r) => r.method === "PUT")[1];
  expect(resent?.headers.get("If-Match")).toBe('"5"');
  expect(screen.getByRole("button", { name: "Load the latest version" })).toBeInTheDocument();
});

test("invalid field names block saving", async () => {
  renderWith({
    "GET /api/v1/me": me(),
    "GET /api/v1/catalogs": catalogs("admin"),
    "GET /api/v1/antiforgery": csrf,
    [`GET ${assetsPath}`]: () => json(200, { items: [summary], nextCursor: null }),
    [`GET ${assetUrl}`]: () => json(200, details({ metadata: {} })),
  });
  fireEvent.click(await screen.findByRole("button", { name: /Press photos/ }));
  fireEvent.click(await screen.findByRole("button", { name: /^Open\s+harbour\.jpg/ }));
  fireEvent.click(await screen.findByRole("button", { name: "Add field" }));
  fireEvent.change(screen.getByLabelText("Field"), { target: { value: "Bad Key" } });
  expect(await screen.findByText(/Field names start with a lowercase letter/)).toBeInTheDocument();
  expect(screen.getByRole("button", { name: "Save metadata" })).toBeDisabled();
});

test("failed assets show their reason and editors can retry", async () => {
  const requests = renderWith({
    "GET /api/v1/me": me(),
    "GET /api/v1/catalogs": catalogs("editor"),
    "GET /api/v1/antiforgery": csrf,
    [`GET ${assetsPath}`]: () => json(200, { items: [{ ...summary, state: "failed", statusReason: "process: timeout" }], nextCursor: null }),
    [`GET ${assetUrl}`]: () => json(200, details({ state: "failed", statusReason: "process: timeout" })),
    [`POST ${assetUrl}/retry`]: () => json(200, details({ state: "processing", statusReason: null, revision: 5 })),
  });
  fireEvent.click(await screen.findByRole("button", { name: /Press photos/ }));
  expect(await screen.findByText("Failed")).toBeInTheDocument(); // grid badge
  fireEvent.click(screen.getByRole("button", { name: /^Open\s+harbour\.jpg/ }));
  expect(await screen.findByText("process: timeout")).toBeInTheDocument();
  fireEvent.click(screen.getByRole("button", { name: "Retry processing" }));
  await waitFor(() => expect(requests.some((r) => r.method === "POST" && r.url.endsWith("/retry"))).toBe(true));
  expect(await screen.findByText("Processing")).toBeInTheDocument();
});

test("a 401 during browsing returns to the sign-in link without showing cached data", async () => {
  let signedIn = true;
  renderWith({
    "GET /api/v1/me": () => (signedIn ? me()() : json(401, {})),
    "GET /api/v1/catalogs": catalogs("viewer"),
    "GET /api/v1/antiforgery": csrf,
    [`GET ${assetsPath}`]: () => {
      signedIn = false;
      return json(401, {});
    },
  });
  fireEvent.click(await screen.findByRole("button", { name: /Press photos/ }));
  expect(await screen.findByRole("link", { name: "Sign in" })).toBeInTheDocument();
  expect(screen.queryByText(/Press photos/)).not.toBeInTheDocument();
});

test("uploads report progress, duplicates and refresh the grid", async () => {
  const sent: XMLHttpRequestBodyInit[] = [];
  class FakeXhr {
    status = 0;
    response: unknown = null;
    responseType = "";
    headers: Record<string, string> = {};
    upload: { onprogress: ((e: { lengthComputable: boolean; loaded: number; total: number }) => void) | null } = { onprogress: null };
    onload: (() => void) | null = null;
    onerror: (() => void) | null = null;
    open() {}
    setRequestHeader(name: string, value: string) {
      this.headers[name] = value;
    }
    send(body: XMLHttpRequestBodyInit) {
      sent.push(body);
      expect(this.headers["X-CSRF-TOKEN"]).toBe("t0k3n");
      this.upload.onprogress?.({ lengthComputable: true, loaded: 50, total: 100 });
      this.status = 201;
      this.response = { asset: details({ state: "quarantined" }), duplicates: ["d1"] };
      this.onload?.();
    }
  }
  vi.stubGlobal("XMLHttpRequest", FakeXhr);
  let listed = 0;
  renderWith({
    "GET /api/v1/me": me(),
    "GET /api/v1/catalogs": catalogs("editor"),
    "GET /api/v1/antiforgery": csrf,
    [`GET ${assetsPath}`]: () => (listed++ === 0 ? json(200, { items: [], nextCursor: null }) : json(200, { items: [{ ...summary, state: "quarantined" }], nextCursor: null })),
  });
  fireEvent.click(await screen.findByRole("button", { name: /Press photos/ }));
  expect(await screen.findByText("No assets yet.")).toBeInTheDocument();

  const file = new File([new Uint8Array([0xff, 0xd8, 0xff])], "harbour.jpg", { type: "image/jpeg" });
  fireEvent.change(screen.getByLabelText(/Choose images/), { target: { files: [file] } });
  expect(await screen.findByText(/harbour.jpg uploaded; scanning and processing start now. harbour.jpg matches 1 existing/)).toBeInTheDocument();
  expect((sent[0] as FormData).get("file")).toBeInstanceOf(File);
  expect(await screen.findByText("Waiting for scan")).toBeInTheDocument();
});

test("a 401 while saving returns to the sign-in link", async () => {
  let signedIn = true;
  renderWith({
    "GET /api/v1/me": () => (signedIn ? me()() : json(401, {})),
    "GET /api/v1/catalogs": catalogs("editor"),
    "GET /api/v1/antiforgery": csrf,
    [`GET ${assetsPath}`]: () => json(200, { items: [summary], nextCursor: null }),
    [`GET ${assetUrl}`]: () => json(200, details()),
    [`PUT ${assetUrl}/metadata`]: () => {
      signedIn = false;
      return json(401, {});
    },
  });
  fireEvent.click(await screen.findByRole("button", { name: /Press photos/ }));
  fireEvent.click(await screen.findByRole("button", { name: /^Open\s+harbour\.jpg/ }));
  fireEvent.click(await screen.findByRole("button", { name: "Save metadata" }));
  expect(await screen.findByRole("link", { name: "Sign in" })).toBeInTheDocument();
  expect(screen.queryByText(/Press photos/)).not.toBeInTheDocument();
});

test("with a schema, the editor shows typed fields, validates them and saves typed values", async () => {
  const schema = {
    version: 1,
    fields: [
      { key: "title", label: "Title", type: 0, required: true, multiple: false },
      { key: "rating", label: "Rating", type: 2, required: false, multiple: false },
      { key: "published", label: "Published", type: 4, required: false, multiple: false },
      { key: "captured", label: "Captured", type: 3, required: false, multiple: false },
    ],
  };
  const requests = renderWith({
    "GET /api/v1/me": me(),
    "GET /api/v1/catalogs": catalogs("editor"),
    "GET /api/v1/antiforgery": csrf,
    [`GET /api/v1/catalogs/${catalogId}/metadata-schema`]: () => json(200, schema),
    [`GET ${assetsPath}`]: () => json(200, { items: [summary], nextCursor: null }),
    [`GET ${assetUrl}`]: () => json(200, details({ metadata: { title: "Harbour", rating: 5, legacy: "x" } })),
    [`PUT ${assetUrl}/metadata`]: () => json(200, details({ metadata: { title: "Quay", rating: 4.5 }, revision: 5 })),
  });
  fireEvent.click(await screen.findByRole("button", { name: /Press photos/ }));
  fireEvent.click(await screen.findByRole("button", { name: /^Open\s+harbour\.jpg/ }));

  const title = await screen.findByRole("textbox", { name: /Title/ });
  expect(title).toHaveValue("Harbour");
  expect(screen.getByRole("textbox", { name: "Rating" })).toHaveValue("5");
  expect(screen.getByText(/will be removed when you save: legacy/)).toBeInTheDocument();
  expect(screen.queryByRole("button", { name: "Add field" })).not.toBeInTheDocument();

  fireEvent.change(title, { target: { value: " " } });
  fireEvent.change(screen.getByRole("textbox", { name: "Rating" }), { target: { value: "lots" } });
  fireEvent.change(screen.getByRole("textbox", { name: /Captured/ }), { target: { value: "2026-11-27T10:00:00" } });
  fireEvent.click(screen.getByRole("button", { name: "Save metadata" }));
  expect(await screen.findByText("Title is required.")).toBeInTheDocument();
  expect(screen.getByText("Rating: enter a number.")).toBeInTheDocument();
  expect(screen.getByText(/Captured: enter a date/)).toBeInTheDocument();
  expect(requests.some((r) => r.method === "PUT")).toBe(false);

  fireEvent.change(title, { target: { value: "Quay" } });
  fireEvent.change(screen.getByRole("textbox", { name: "Rating" }), { target: { value: "4.5" } });
  fireEvent.change(screen.getByRole("textbox", { name: /Captured/ }), { target: { value: "2026-11-27" } });
  fireEvent.click(screen.getByRole("button", { name: "Save metadata" }));
  expect(await screen.findByText("Metadata saved.")).toBeInTheDocument();
  const put = requests.find((r) => r.method === "PUT");
  expect(await put?.clone().json()).toEqual({ title: "Quay", rating: 4.5, captured: "2026-11-27" }); // legacy key dropped
});

test("categories filter the grid with counts, and editors assign and remove them", async () => {
  const harbour = { id: "c0000000-0000-4000-8000-000000000001", parentId: null, name: "Harbour" };
  let assigned: (typeof harbour)[] = [];
  const requests = renderWith({
    "GET /api/v1/me": me(),
    "GET /api/v1/catalogs": catalogs("editor"),
    "GET /api/v1/antiforgery": csrf,
    [`GET /api/v1/catalogs/${catalogId}/categories`]: () => json(200, [harbour]),
    [`GET /api/v1/catalogs/${catalogId}/assets/facets`]: () => json(200, { total: 3, categories: [{ categoryId: harbour.id, name: "Harbour", count: 2 }] }),
    [`GET ${assetsPath}`]: () => json(200, { items: [summary], nextCursor: null }),
    [`GET ${assetUrl}`]: () => json(200, details()),
    [`GET ${assetUrl}/categories`]: () => json(200, assigned),
    [`PUT ${assetUrl}/categories/${harbour.id}`]: () => {
      assigned = [harbour];
      return json(200, harbour);
    },
    [`DELETE ${assetUrl}/categories/${harbour.id}`]: () => {
      assigned = [];
      return json(200, []);
    },
  });
  fireEvent.click(await screen.findByRole("button", { name: /Press photos/ }));
  const category = await screen.findByRole("button", { name: /Harbour/ });
  expect(await within(category).findByText("2 matching")).toBeInTheDocument();
  fireEvent.click(category);
  await waitFor(() => expect(requests.some((r) => r.url.includes(`categoryId=${harbour.id}`))).toBe(true));
  expect(screen.getByText("Showing assets in Harbour")).toBeInTheDocument();

  fireEvent.click(await screen.findByRole("button", { name: /^Open\s+harbour\.jpg/ }));
  expect(await screen.findByText("Not in any category.")).toBeInTheDocument();
  fireEvent.click(screen.getByLabelText("Add to category", { selector: "input" }));
  fireEvent.click(await screen.findByRole("option", { name: "Harbour" }));
  const remove = await screen.findByRole("button", { name: "Remove from Harbour" });
  expect(requests.find((r) => r.method === "PUT" && r.url.endsWith(`/categories/${harbour.id}`))?.headers.get("X-CSRF-TOKEN")).toBe("t0k3n");
  fireEvent.click(remove);
  expect(await screen.findByText("Not in any category.")).toBeInTheDocument();
});

const rated = (rating: Record<string, unknown>) => details({ rating });
const putBodies = async (requests: Request[]) => Promise.all(requests.filter((r) => r.method === "PUT" && r.url.endsWith("/rating")).map((r) => r.clone().json()));

test("viewers see the rating, set it with a PUT and clear it with a DELETE", async () => {
  let listed = 0;
  const requests = renderWith({
    "GET /api/v1/me": me("Victor"),
    "GET /api/v1/catalogs": catalogs("viewer"),
    "GET /api/v1/antiforgery": csrf,
    [`GET ${assetsPath}`]: () => {
      listed++;
      return json(200, { items: [{ ...summary, rating: { count: 3, average: 4.333, mine: null } }], nextCursor: null });
    },
    [`GET ${assetUrl}`]: () => json(200, rated({ count: 3, average: 4.333, mine: 4 })),
    [`PUT ${assetUrl}/rating`]: () => json(200, { count: 3, average: 3.667, mine: 2 }),
    [`DELETE ${assetUrl}/rating`]: () => json(200, { count: 2, average: 4.5, mine: null }),
  });
  fireEvent.click(await screen.findByRole("button", { name: /Press photos/ }));
  const tile = await screen.findByRole("button", { name: /^Open\s+harbour\.jpg/ });
  expect(tile).toHaveAccessibleName(/Average rating 4\.3 of 5, 3 ratings/);
  expect(within(tile).getByText("4.3 (3)")).toBeInTheDocument();
  fireEvent.click(tile);

  const pane = await screen.findByRole("complementary", { name: "harbour.jpg" });
  expect(await within(pane).findByText("Average 4.3 of 5 from 3 ratings")).toBeInTheDocument();
  const group = within(pane).getByRole("radiogroup", { name: "Your rating" });
  expect(within(group).getAllByRole("radio")).toHaveLength(5);
  expect(within(group).getByRole("radio", { name: "Rate 4 of 5 stars" })).toBeChecked();
  expect(within(pane).getByText(/You rated this 4 of 5\./)).toBeInTheDocument();

  const listedBefore = listed;
  fireEvent.click(within(group).getByRole("radio", { name: "Rate 2 of 5 stars" }));
  expect(await within(pane).findByText("Average 3.7 of 5 from 3 ratings")).toBeInTheDocument();
  expect(within(group).getByRole("radio", { name: "Rate 2 of 5 stars" })).toBeChecked();
  expect(await putBodies(requests)).toEqual([{ stars: 2 }]);
  const put = requests.find((r) => r.method === "PUT");
  expect(put?.headers.get("X-CSRF-TOKEN")).toBe("t0k3n");
  expect(put?.headers.get("If-Match")).toBeNull(); // ratings do not touch the revision
  await waitFor(() => expect(listed).toBeGreaterThan(listedBefore)); // grid refreshed

  fireEvent.click(within(pane).getByRole("button", { name: "Remove my rating" }));
  expect(await within(pane).findByText("Average 4.5 of 5 from 2 ratings")).toBeInTheDocument();
  expect(within(pane).getByText(/You have not rated this asset yet\./)).toBeInTheDocument();
  expect(within(group).queryByRole("radio", { checked: true })).not.toBeInTheDocument();
  expect(within(pane).queryByRole("button", { name: "Remove my rating" })).not.toBeInTheDocument();
  const remove = requests.find((r) => r.method === "DELETE" && r.url.endsWith("/rating"));
  expect(remove?.headers.get("X-CSRF-TOKEN")).toBe("t0k3n");
});

test("the star rating is a keyboard-operable radio group", async () => {
  let stars = 3;
  const requests = renderWith({
    "GET /api/v1/me": me(),
    "GET /api/v1/catalogs": catalogs("editor"),
    "GET /api/v1/antiforgery": csrf,
    [`GET ${assetsPath}`]: () => json(200, { items: [summary], nextCursor: null }),
    [`GET ${assetUrl}`]: () => json(200, rated({ count: 1, average: 3, mine: 3 })),
    [`PUT ${assetUrl}/rating`]: async (request) => {
      stars = ((await request.clone().json()) as { stars: number }).stars;
      return json(200, { count: 1, average: stars, mine: stars });
    },
  });
  fireEvent.click(await screen.findByRole("button", { name: /Press photos/ }));
  fireEvent.click(await screen.findByRole("button", { name: /^Open\s+harbour\.jpg/ }));
  const group = await screen.findByRole("radiogroup", { name: "Your rating" });
  expect(screen.getByText("Average 3.0 of 5 from 1 rating")).toBeInTheDocument();

  // Roving tab stop: only the checked star is in the tab order.
  const radios = within(group).getAllByRole("radio");
  expect(radios.map((r) => r.tabIndex)).toEqual([-1, -1, 0, -1, -1]);

  fireEvent.keyDown(radios[2] as HTMLElement, { key: "ArrowRight" });
  const four = within(group).getByRole("radio", { name: "Rate 4 of 5 stars" });
  expect(four).toHaveFocus();
  await waitFor(() => expect(four).toBeChecked());
  expect(await screen.findByText("Average 4.0 of 5 from 1 rating")).toBeInTheDocument();

  fireEvent.keyDown(four, { key: "End" });
  await waitFor(() => expect(within(group).getByRole("radio", { name: "Rate 5 of 5 stars" })).toBeChecked());
  expect(await screen.findByText("Average 5.0 of 5 from 1 rating")).toBeInTheDocument();
  fireEvent.keyDown(within(group).getByRole("radio", { name: "Rate 5 of 5 stars" }), { key: "ArrowUp" }); // already at 5: no request

  fireEvent.keyDown(within(group).getByRole("radio", { name: "Rate 5 of 5 stars" }), { key: "Home" });
  const one = within(group).getByRole("radio", { name: "Rate 1 of 5 stars" });
  expect(one).toHaveFocus();
  await waitFor(() => expect(one).toBeChecked());
  expect(await screen.findByText("Average 1.0 of 5 from 1 rating")).toBeInTheDocument();
  expect(one.tabIndex).toBe(0);
  expect(await putBodies(requests)).toEqual([{ stars: 4 }, { stars: 5 }, { stars: 1 }]);
  expect(stars).toBe(1);
});

test("the minimum-rating filter and rating sort go to the list and facets queries", async () => {
  const requests = renderWith({
    "GET /api/v1/me": me(),
    "GET /api/v1/catalogs": catalogs("viewer"),
    "GET /api/v1/antiforgery": csrf,
    [`GET ${assetsPath}`]: () => json(200, { items: [summary], nextCursor: null }),
  });
  const params = (path: string) => requests.filter((r) => new URL(r.url).pathname === path).map((r) => new URL(r.url).searchParams);
  fireEvent.click(await screen.findByRole("button", { name: /Press photos/ }));
  await screen.findByRole("button", { name: /^Open\s+harbour\.jpg/ });
  await waitFor(() => expect(params(`${assetsPath}/facets`)).toHaveLength(1));
  expect(params(assetsPath)[0]?.has("minRating")).toBe(false);
  expect(params(assetsPath)[0]?.has("sort")).toBe(false);
  expect(screen.getByRole("button", { name: /^Open\s+harbour\.jpg/ })).not.toHaveAccessibleName(/Average rating/); // unrated: no tile rating

  fireEvent.change(screen.getByRole("combobox", { name: "Minimum rating" }), { target: { value: "4" } });
  await waitFor(() => expect(params(assetsPath).some((p) => p.get("minRating") === "4")).toBe(true));
  await waitFor(() => expect(params(`${assetsPath}/facets`).some((p) => p.get("minRating") === "4")).toBe(true));

  fireEvent.change(screen.getByRole("combobox", { name: "Sort by" }), { target: { value: "rating" } });
  await waitFor(() => expect(params(assetsPath).some((p) => p.get("sort") === "rating" && p.get("minRating") === "4")).toBe(true));
  expect(params(`${assetsPath}/facets`).some((p) => p.has("sort"))).toBe(false);

  fireEvent.change(screen.getByRole("combobox", { name: "Minimum rating" }), { target: { value: "" } });
  await waitFor(() => expect(params(assetsPath).at(-1)?.has("minRating")).toBe(false));
  expect(params(assetsPath).at(-1)?.get("sort")).toBe("rating");
});

const pendingSummary = { ...summary, reviewStatus: "pending" };
const pending = (overrides: Record<string, unknown> = {}) => details({ reviewStatus: "pending", ...overrides });
const reviewPosts = (requests: Request[]) => requests.filter((r) => r.method === "POST" && r.url.endsWith("/review"));

/** Opens harbour.jpg in a catalog with the given access; returns the recorded requests. */
async function openPending(access: string, overrides: Record<string, Route> = {}) {
  const requests = renderWith({
    "GET /api/v1/me": me(),
    "GET /api/v1/catalogs": catalogs(access, true),
    "GET /api/v1/antiforgery": csrf,
    [`GET ${assetsPath}`]: () => json(200, { items: [pendingSummary], nextCursor: null }),
    [`GET ${assetUrl}`]: () => json(200, pending()),
    ...overrides,
  });
  fireEvent.click(await screen.findByRole("button", { name: /Press photos/ }));
  const tile = await screen.findByRole("button", { name: /^Open\s+harbour\.jpg/ });
  fireEvent.click(tile);
  const pane = await screen.findByRole("complementary", { name: "harbour.jpg" });
  return { requests, tile, pane };
}

test("pending assets carry a review badge; editors see the status and history but no decisions", async () => {
  const { tile, pane } = await openPending("editor", {
    [`GET ${assetUrl}/reviews`]: () =>
      json(200, [{ decision: "reopen", from: "rejected", to: "pending", subject: "alice", comment: null, createdAt: "2026-12-10T09:00:00Z" },
        { decision: "reject", from: "pending", to: "rejected", subject: "alice", comment: "Wrong crop", createdAt: "2026-12-09T09:00:00Z" }]),
  });
  expect(tile).toHaveAccessibleName(/Waiting for approval/);
  const review = within(pane).getByRole("region", { name: "Approval" });
  expect(within(review).getAllByText(/Waiting for approval/).length).toBeGreaterThan(0);
  const history = await within(review).findByRole("list");
  expect(within(history).getAllByRole("listitem")).toHaveLength(2);
  expect(within(history).getByText("Wrong crop")).toBeInTheDocument();
  expect(within(history).getByText("Reopened")).toBeInTheDocument();
  expect(within(pane).queryByRole("button", { name: "Approve" })).not.toBeInTheDocument();
  expect(within(pane).queryByRole("button", { name: "Reject" })).not.toBeInTheDocument();
});

test("viewers get no review section and no review filter", async () => {
  renderWith({
    "GET /api/v1/me": me("Victor"),
    "GET /api/v1/catalogs": catalogs("viewer", true),
    "GET /api/v1/antiforgery": csrf,
    [`GET ${assetsPath}`]: () => json(200, { items: [summary], nextCursor: null }),
    [`GET ${assetUrl}`]: () => json(200, details({ reviewStatus: "approved" })),
  });
  fireEvent.click(await screen.findByRole("button", { name: /Press photos/ }));
  const tile = await screen.findByRole("button", { name: /^Open\s+harbour\.jpg/ });
  expect(tile).not.toHaveAccessibleName(/approval/i);
  fireEvent.click(tile);
  const pane = await screen.findByRole("complementary", { name: "harbour.jpg" });
  await within(pane).findByText("Download original");
  expect(within(pane).queryByRole("region", { name: "Approval" })).not.toBeInTheDocument();
  expect(screen.queryByRole("combobox", { name: "Approval" })).not.toBeInTheDocument();
  expect(screen.queryByRole("switch", { name: /Require approval/ })).not.toBeInTheDocument();
  expect(screen.queryByRole("tab", { name: /Review queue/ })).not.toBeInTheDocument();
});

test("approvers approve with If-Match and the grid refreshes", async () => {
  let listed = 0;
  const { requests, pane } = await openPending("approver", {
    [`GET ${assetsPath}`]: () => {
      listed++;
      return json(200, { items: [listed === 1 ? pendingSummary : { ...summary, reviewStatus: "approved" }], nextCursor: null });
    },
    [`POST ${assetUrl}/review`]: () => json(200, details({ reviewStatus: "approved", revision: 5 })),
  });
  expect(within(pane).queryByRole("button", { name: "Revoke approval" })).not.toBeInTheDocument();
  fireEvent.click(await within(pane).findByRole("button", { name: "Approve" }));
  expect(await within(pane).findByText("Asset approved; viewers can now see it.")).toBeInTheDocument();
  const [post] = reviewPosts(requests);
  expect(post?.headers.get("If-Match")).toBe('"4"');
  expect(post?.headers.get("X-CSRF-TOKEN")).toBe("t0k3n");
  expect(await post?.clone().json()).toEqual({ decision: "approve" });
  // Approved: the only decision left is revoke, and the tile badge disappears after the refresh.
  expect(await within(pane).findByRole("button", { name: "Revoke approval" })).toBeInTheDocument();
  await waitFor(() => expect(screen.getByRole("button", { name: /^Open\s+harbour\.jpg/ })).not.toHaveAccessibleName(/Waiting for approval/));
});

test("rejecting needs a reason entered in a dialog", async () => {
  const { requests, pane } = await openPending("admin", {
    [`POST ${assetUrl}/review`]: () => json(200, details({ reviewStatus: "rejected", revision: 5 })),
  });
  fireEvent.click(await within(pane).findByRole("button", { name: "Reject" }));
  const dialog = await screen.findByRole("dialog", { name: "Reject harbour.jpg" });
  const reason = within(dialog).getByRole("textbox", { name: /Reason/ });
  await waitFor(() => expect(reason).toHaveFocus());
  fireEvent.click(within(dialog).getByRole("button", { name: "Reject" }));
  expect(await within(dialog).findByText("Enter a reason.")).toBeInTheDocument();
  expect(reviewPosts(requests)).toHaveLength(0);

  fireEvent.change(reason, { target: { value: "  Wrong crop  " } });
  fireEvent.click(within(dialog).getByRole("button", { name: "Reject" }));
  expect(await within(pane).findByText("Asset rejected.")).toBeInTheDocument();
  await waitFor(() => expect(screen.queryByRole("dialog")).not.toBeInTheDocument());
  const [post] = reviewPosts(requests);
  expect(await post?.clone().json()).toEqual({ decision: "reject", comment: "Wrong crop" });
  expect(post?.headers.get("If-Match")).toBe('"4"');
  expect(await within(pane).findByRole("button", { name: "Reopen for review" })).toBeInTheDocument();
});

test("the four-eyes refusal shows the API's reason", async () => {
  const { pane } = await openPending("approver", {
    [`POST ${assetUrl}/review`]: () => json(403, { title: "You cannot approve an asset you uploaded.", status: 403 }),
  });
  fireEvent.click(await within(pane).findByRole("button", { name: "Approve" }));
  expect(await within(pane).findByText("The decision was not saved: You cannot approve an asset you uploaded.")).toBeInTheDocument();
  expect(within(pane).getByRole("button", { name: "Approve" })).toBeEnabled();
});

test("a stale ETag reloads the asset and explains the conflict", async () => {
  let fetched = 0;
  const { pane } = await openPending("approver", {
    [`GET ${assetUrl}`]: () => (++fetched === 1 ? json(200, pending()) : json(200, details({ reviewStatus: "approved", revision: 6 }))),
    [`POST ${assetUrl}/review`]: () => json(412, { title: "stale" }),
  });
  fireEvent.click(await within(pane).findByRole("button", { name: "Approve" }));
  expect(await within(pane).findByText(/Someone else changed this asset since you opened it\. The latest version is shown now/)).toBeInTheDocument();
  expect(await within(pane).findByRole("button", { name: "Revoke approval" })).toBeInTheDocument();
  expect(fetched).toBe(2);
});

test("administrators turn approval off after confirming and see how many assets were published", async () => {
  let requiresApproval = true;
  const requests = renderWith({
    "GET /api/v1/me": me(),
    "GET /api/v1/catalogs": () => catalogs("admin", requiresApproval)(),
    "GET /api/v1/antiforgery": csrf,
    [`GET ${assetsPath}`]: () => json(200, { items: [], nextCursor: null }),
    [`PATCH /api/v1/catalogs/${catalogId}`]: async (request) => {
      requiresApproval = ((await request.clone().json()) as { requiresApproval: boolean }).requiresApproval;
      return json(200, { requiresApproval, publishedAssets: requiresApproval ? 0 : 3 });
    },
  });
  fireEvent.click(await screen.findByRole("button", { name: /Press photos/ }));
  const toggle = await screen.findByRole("switch", { name: /Require approval/ });
  expect(toggle).toBeChecked();

  fireEvent.click(toggle);
  const dialog = await screen.findByRole("dialog", { name: "Turn off approval?" });
  expect(requests.some((r) => r.method === "PATCH")).toBe(false); // nothing changes before confirming
  fireEvent.click(within(dialog).getByRole("button", { name: "Turn off and publish" }));
  expect(await screen.findByText("Approval turned off; 3 waiting asset(s) were published.")).toBeInTheDocument();
  await waitFor(() => expect(screen.getByRole("switch", { name: /Require approval/ })).not.toBeChecked());
  const patch = requests.find((r) => r.method === "PATCH");
  expect(await patch?.clone().json()).toEqual({ requiresApproval: false });
  expect(patch?.headers.get("X-CSRF-TOKEN")).toBe("t0k3n");

  fireEvent.click(screen.getByRole("switch", { name: /Require approval/ }));
  expect(await screen.findByText("Approval is now required for new uploads.")).toBeInTheDocument();
  expect(screen.getByRole("switch", { name: /Require approval/ })).toBeChecked();
});

test("approvers and editors do not get the approval setting", async () => {
  renderWith({
    "GET /api/v1/me": me(),
    "GET /api/v1/catalogs": catalogs("approver", true),
    "GET /api/v1/antiforgery": csrf,
    [`GET ${assetsPath}`]: () => json(200, { items: [], nextCursor: null }),
  });
  fireEvent.click(await screen.findByRole("button", { name: /Press photos/ }));
  expect(await screen.findByText("No assets yet.")).toBeInTheDocument();
  expect(screen.getByRole("button", { name: /Press photos/ })).toHaveTextContent("approver");
  expect(screen.queryByRole("switch", { name: /Require approval/ })).not.toBeInTheDocument();
});

test("editors filter by review status in the list and facets", async () => {
  const requests = renderWith({
    "GET /api/v1/me": me(),
    "GET /api/v1/catalogs": catalogs("editor", true),
    "GET /api/v1/antiforgery": csrf,
    [`GET ${assetsPath}`]: () => json(200, { items: [pendingSummary], nextCursor: null }),
  });
  const params = (path: string) => requests.filter((r) => new URL(r.url).pathname === path).map((r) => new URL(r.url).searchParams);
  fireEvent.click(await screen.findByRole("button", { name: /Press photos/ }));
  await screen.findByRole("button", { name: /^Open\s+harbour\.jpg/ });
  expect(params(assetsPath)[0]?.has("reviewStatus")).toBe(false);
  fireEvent.change(screen.getByRole("combobox", { name: "Approval" }), { target: { value: "pending" } });
  await waitFor(() => expect(params(assetsPath).some((p) => p.get("reviewStatus") === "pending")).toBe(true));
  await waitFor(() => expect(params(`${assetsPath}/facets`).some((p) => p.get("reviewStatus") === "pending")).toBe(true));
});

const queueUrl = `/api/v1/catalogs/${catalogId}/review-queue`;
const otherId = "3f0e1d2c-0000-4000-8000-0000000000a2";
const pier = { ...pendingSummary, id: otherId, fileName: "pier.jpg", createdAt: "2026-11-25T08:00:00Z" };

test("approvers work through the review queue, oldest first, with If-Match per asset", async () => {
  let queue = [pier, pendingSummary];
  const requests = renderWith({
    "GET /api/v1/me": me(),
    "GET /api/v1/catalogs": catalogs("approver", true),
    "GET /api/v1/antiforgery": csrf,
    [`GET ${assetsPath}`]: () => json(200, { items: [pendingSummary], nextCursor: null }),
    [`GET /api/v1/catalogs/${catalogId}/assets/facets`]: (request) =>
      json(200, { total: new URL(request.url).searchParams.get("reviewStatus") === "pending" ? queue.length : 5, categories: [] }),
    [`GET ${queueUrl}`]: () => json(200, { items: queue, nextCursor: null }),
    [`GET ${assetsPath}/${otherId}`]: () => json(200, details({ id: otherId, fileName: "pier.jpg", reviewStatus: "pending", revision: 7 })),
    [`GET ${assetUrl}`]: () => json(200, pending()),
    [`POST ${assetsPath}/${otherId}/review`]: () => {
      queue = [pendingSummary];
      return json(200, details({ id: otherId, fileName: "pier.jpg", reviewStatus: "approved", revision: 8 }));
    },
    [`POST ${assetUrl}/review`]: () => {
      queue = [];
      return json(200, pending({ reviewStatus: "changes-requested", revision: 5 }));
    },
  });
  fireEvent.click(await screen.findByRole("button", { name: /Press photos/ }));
  const tab = await screen.findByRole("tab", { name: "Review queue (2)" });
  fireEvent.click(tab);
  const list = await screen.findByRole("list", { name: "Waiting for approval" });
  const rows = within(list).getAllByRole("listitem");
  expect(rows.map((r) => within(r).getByRole("button", { name: /^Details of/ }).textContent)).toEqual(["pier.jpg", "harbour.jpg"]);
  expect(requests.some((r) => r.url.includes("review-queue") && new URL(r.url).searchParams.get("limit") === "20")).toBe(true);

  fireEvent.click(await within(rows[0] as HTMLElement).findByRole("button", { name: "Approve" }));
  expect(await screen.findByText("pier.jpg: Asset approved; viewers can now see it.")).toBeInTheDocument();
  expect(screen.getByRole("heading", { name: "Waiting for approval" })).toHaveFocus();
  const approve = reviewPosts(requests)[0];
  expect(approve?.url).toContain(otherId);
  expect(approve?.headers.get("If-Match")).toBe('"7"');
  expect(await approve?.clone().json()).toEqual({ decision: "approve" });
  expect(await screen.findByRole("tab", { name: "Review queue (1)" })).toBeInTheDocument();
  await waitFor(() => expect(screen.queryByRole("button", { name: "Details of pier.jpg" })).not.toBeInTheDocument());

  fireEvent.click(await screen.findByRole("button", { name: "Request changes" }));
  const dialog = await screen.findByRole("dialog", { name: "Request changes to harbour.jpg" });
  fireEvent.change(within(dialog).getByRole("textbox", { name: /Reason/ }), { target: { value: "Remove the logo" } });
  fireEvent.click(within(dialog).getByRole("button", { name: "Request changes" }));
  expect(await screen.findByText("harbour.jpg: Changes requested; editors can resubmit the asset.")).toBeInTheDocument();
  expect(await reviewPosts(requests)[1]?.clone().json()).toEqual({ decision: "request-changes", comment: "Remove the logo" });
  expect(reviewPosts(requests)[1]?.headers.get("If-Match")).toBe('"4"');
  expect(await screen.findByText("Nothing is waiting for approval.")).toBeInTheDocument();
});

test("editors see the requested changes and resubmit with If-Match", async () => {
  const requests = renderWith({
    "GET /api/v1/me": me(),
    "GET /api/v1/catalogs": catalogs("editor", true),
    "GET /api/v1/antiforgery": csrf,
    [`GET ${assetsPath}`]: () => json(200, { items: [{ ...summary, reviewStatus: "changes-requested" }], nextCursor: null }),
    [`GET ${assetUrl}`]: () => json(200, details({ reviewStatus: "changes-requested", revision: 5 })),
    [`GET ${assetUrl}/reviews`]: () =>
      json(200, [{ decision: "request-changes", from: "pending", to: "changes-requested", subject: "alice", comment: "Remove the logo", createdAt: "2026-12-10T09:00:00Z" }]),
    [`POST ${assetUrl}/review/submit`]: () => json(200, details({ reviewStatus: "pending", revision: 6 })),
  });
  fireEvent.click(await screen.findByRole("button", { name: /Press photos/ }));
  const tile = await screen.findByRole("button", { name: /^Open\s+harbour\.jpg/ });
  expect(tile).toHaveAccessibleName(/Changes requested/);
  fireEvent.click(tile);
  const pane = await screen.findByRole("complementary", { name: "harbour.jpg" });
  expect(await within(pane).findByText("alice asked for changes:")).toBeInTheDocument();
  expect(within(pane).getAllByText("Remove the logo").length).toBeGreaterThan(0);
  expect(within(pane).queryByRole("button", { name: "Approve" })).not.toBeInTheDocument();

  fireEvent.click(within(pane).getByRole("button", { name: "Resubmit for review" }));
  expect(await within(pane).findByText("Resubmitted; the asset waits for review again.")).toBeInTheDocument();
  const submit = requests.find((r) => r.method === "POST" && r.url.endsWith("/review/submit"));
  expect(submit?.headers.get("If-Match")).toBe('"5"');
  expect(submit?.headers.get("X-CSRF-TOKEN")).toBe("t0k3n");
  expect(await submit?.clone().text()).toBe("");
  expect(within(pane).queryByRole("button", { name: "Resubmit for review" })).not.toBeInTheDocument();
});

test("approvers cannot approve their own upload unless the catalog allows it", async () => {
  const { pane } = await openPending("approver", { [`GET ${assetUrl}`]: () => json(200, pending({ uploadedByYou: true })) });
  const approve = await within(pane).findByRole("button", { name: "Approve" });
  expect(approve).toBeDisabled();
  expect(approve).toHaveAccessibleDescription(/You uploaded this asset/);
  expect(within(pane).getByRole("button", { name: "Reject" })).toBeEnabled();
});

test("self-approval enabled: uploaders may approve their own upload", async () => {
  renderWith({
    "GET /api/v1/me": me(),
    "GET /api/v1/catalogs": catalogs("approver", true, true),
    "GET /api/v1/antiforgery": csrf,
    [`GET ${assetsPath}`]: () => json(200, { items: [pendingSummary], nextCursor: null }),
    [`GET ${assetUrl}`]: () => json(200, pending({ uploadedByYou: true })),
  });
  fireEvent.click(await screen.findByRole("button", { name: /Press photos/ }));
  fireEvent.click(await screen.findByRole("button", { name: /^Open\s+harbour\.jpg/ }));
  expect(await screen.findByRole("button", { name: "Approve" })).toBeEnabled();
  expect(screen.queryByText(/You uploaded this asset/)).not.toBeInTheDocument();
});

test("administrators switch self-approval without publishing anything", async () => {
  let allowSelfApproval = false;
  const requests = renderWith({
    "GET /api/v1/me": me(),
    "GET /api/v1/catalogs": () => catalogs("admin", true, allowSelfApproval)(),
    "GET /api/v1/antiforgery": csrf,
    [`GET ${assetsPath}`]: () => json(200, { items: [], nextCursor: null }),
    [`PATCH /api/v1/catalogs/${catalogId}`]: async (request) => {
      allowSelfApproval = ((await request.clone().json()) as { allowSelfApproval: boolean }).allowSelfApproval;
      return json(200, { requiresApproval: true, allowSelfApproval, publishedAssets: 0 });
    },
  });
  fireEvent.click(await screen.findByRole("button", { name: /Press photos/ }));
  const toggle = await screen.findByRole("switch", { name: /Uploaders may approve their own images/ });
  expect(toggle).not.toBeChecked();
  fireEvent.click(toggle);
  expect(await screen.findByText("Uploaders can now approve their own images.")).toBeInTheDocument();
  expect(screen.queryByRole("dialog")).not.toBeInTheDocument(); // no confirmation: nothing is published
  expect(await requests.find((r) => r.method === "PATCH")?.clone().json()).toEqual({ allowSelfApproval: true });
  await waitFor(() => expect(screen.getByRole("switch", { name: /Uploaders may approve their own images/ })).toBeChecked());
  expect(screen.getByRole("switch", { name: /Require approval/ })).toBeChecked();
});

test("administrators grant the approver role from the members tab", async () => {
  let members = [
    { subject: "erin", role: "editor", grantedAt: "2026-11-26T12:00:00Z" },
    { subject: "victor", role: "viewer", grantedAt: "2026-11-26T12:00:00Z" },
  ];
  const membersPath = `/api/v1/catalogs/${catalogId}/members`;
  const setRole = (subject: string): Route => async (request) => {
    const { role } = (await request.clone().json()) as { role: string };
    const member = { subject, role, grantedAt: "2026-12-11T12:00:00Z" };
    members = [...members.filter((m) => m.subject !== subject), member].sort((a, b) => a.subject.localeCompare(b.subject));
    return json(200, member);
  };
  const requests = renderWith({
    "GET /api/v1/me": me(),
    "GET /api/v1/catalogs": catalogs("admin"),
    "GET /api/v1/antiforgery": csrf,
    [`GET ${assetsPath}`]: () => json(200, { items: [], nextCursor: null }),
    [`GET ${membersPath}`]: () => json(200, members),
    [`PUT ${membersPath}/erin`]: setRole("erin"),
    [`PUT ${membersPath}/rita`]: setRole("rita"),
    [`DELETE ${membersPath}/victor`]: () => {
      members = members.filter((m) => m.subject !== "victor");
      return new Response(null, { status: 204 });
    },
  });
  fireEvent.click(await screen.findByRole("button", { name: /Press photos/ }));
  fireEvent.click(await screen.findByRole("tab", { name: "Members" }));
  expect(await screen.findByText(/also approves, rejects or requests changes/)).toBeInTheDocument();

  // Promote erin to approver in place.
  const erinRole = await screen.findByRole("combobox", { name: "Role of erin" });
  expect(erinRole).toHaveValue("editor");
  fireEvent.change(erinRole, { target: { value: "approver" } });
  expect(await screen.findByText("erin is now Approver.")).toBeInTheDocument();
  const put = requests.find((r) => r.method === "PUT" && r.url.endsWith("/members/erin"));
  expect(await put?.clone().json()).toEqual({ role: "approver" });
  expect(put?.headers.get("X-CSRF-TOKEN")).toBe("t0k3n");

  // Add rita as an approver.
  fireEvent.change(screen.getByRole("textbox", { name: /Add a user/ }), { target: { value: " rita " } });
  fireEvent.change(screen.getByRole("combobox", { name: /^Role$/ }), { target: { value: "approver" } });
  fireEvent.click(screen.getByRole("button", { name: "Add" }));
  expect(await screen.findByText("rita added as Approver.")).toBeInTheDocument();
  expect(await screen.findByRole("combobox", { name: "Role of rita" })).toHaveValue("approver");

  // Remove victor.
  fireEvent.click(screen.getByRole("button", { name: "Remove victor" }));
  expect(await screen.findByText("victor removed.")).toBeInTheDocument();
  await waitFor(() => expect(screen.queryByRole("combobox", { name: "Role of victor" })).not.toBeInTheDocument());
});

test("the members tab is for administrators only", async () => {
  renderWith({
    "GET /api/v1/me": me(),
    "GET /api/v1/catalogs": catalogs("approver"),
    [`GET ${assetsPath}`]: () => json(200, { items: [], nextCursor: null }),
  });
  fireEvent.click(await screen.findByRole("button", { name: /Press photos/ }));
  expect(await screen.findByRole("tab", { name: /Review queue/ })).toBeInTheDocument();
  expect(screen.queryByRole("tab", { name: "Members" })).not.toBeInTheDocument();
});

test("German browsers get German strings with placeholders filled", () => {
  expect(detectLanguage(["de-CH", "en"])).toBe("de");
  expect(detectLanguage(["fr-FR"])).toBe("en");
  setLanguage("de");
  expect(t("app.signIn")).toBe("Anmelden");
  expect(t("upload.progress", { name: "a.jpg", percent: 40 })).toBe("a.jpg wird hochgeladen: 40 %");
  expect(t("rating.star", { stars: 4 })).toBe("Mit 4 von 5 Sternen bewerten");
  expect(formatDecimal(4.333)).toBe("4,3");
  expect(t("review.status.pending")).toBe("Wartet auf Freigabe");
  expect(t("queue.tabQueueCount", { count: 3 })).toBe("Prüfliste (3)");
  expect(t("approval.off", { count: 2 })).toBe("Freigabe abgeschaltet; 2 wartende(s) Asset(s) wurde(n) veröffentlicht.");
  expect(t("members.changed", { subject: "erin", role: t("members.role.approver") })).toBe("erin hat jetzt die Rolle Freigabe.");
});
