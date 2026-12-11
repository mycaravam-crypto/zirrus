import { expect, test, type Page } from "@playwright/test";
import { api, card, expectAccessible, jpeg, openCatalog, signedInPage, subjectOf, waitForActive, type User } from "./support";

// ADR 0013 journeys through the real stack: catalog roles from the members tab, per-user ratings with
// filter and sort, and approval (request changes, resubmit, approve, the four-eyes rule) as seen by an
// administrator (alice), an editor (erin), an approver (ava), a viewer (vera) and an outsider (olga).
const catalogName = `E2E approval ${Date.now()}`;

test.describe.configure({ mode: "serial" });

const pages = {} as Record<User, Page>;
const subjects = {} as Record<User, string>;
let catalogId = "";

test.beforeAll(async ({ browser }) => {
  for (const user of ["alice", "erin", "ava", "vera", "olga"] as const) {
    pages[user] = await signedInPage(browser, user);
    subjects[user] = await subjectOf(pages[user]);
  }
});

test.afterAll(async () => {
  for (const page of Object.values(pages)) await page.context().close();
});

/** The detail pane of an asset, opened from its grid card. */
async function openAsset(page: Page, fileName: string) {
  await card(page, fileName).click();
  const pane = page.getByRole("complementary", { name: fileName });
  await expect(pane.getByRole("heading", { name: fileName })).toBeVisible();
  return pane;
}

/**
 * Turns on a settings switch. The switch is controlled by the saved catalog setting, so it flips only
 * after the server answers; Playwright's check() expects an immediate change, hence click and wait.
 */
async function switchOn(page: Page, name: RegExp) {
  const toggle = page.getByRole("switch", { name });
  await expect(toggle).not.toBeChecked();
  await toggle.click({ force: true }); // the input is visually hidden behind Mantine's track
  await expect(toggle).toBeChecked();
}

/** Waits for a modal and its opening transition (overlay and content) before axe measures colors. */
async function settledDialog(page: Page, name: string) {
  const dialog = page.getByRole("dialog", { name });
  await expect(dialog).toBeVisible();
  // getAnimations() includes CSS transitions; the overlay is outside the dialog, so wait page-wide.
  await page.evaluate(() => Promise.allSettled(document.getAnimations().map((animation) => animation.finished)));
  return dialog;
}

test("administrators grant catalog roles, including approver, in the members tab", async () => {
  const alice = pages.alice;
  catalogId = String((await api(alice, "POST", "/api/v1/catalogs", { name: catalogName })).id);
  await openCatalog(alice, catalogName);

  await alice.getByRole("tab", { name: "Members" }).click();
  await expect(alice.getByRole("heading", { name: "Members and roles" })).toBeVisible();
  for (const [user, role] of [
    ["erin", "Editor"],
    ["ava", "Approver"],
    ["vera", "Viewer"],
  ] as const) {
    await alice.getByRole("textbox", { name: /Add a user/ }).fill(subjects[user]);
    await alice.getByRole("combobox", { name: "Role", exact: true }).selectOption({ label: role });
    await alice.getByRole("button", { name: "Add", exact: true }).click();
    await expect(alice.getByText(`${subjects[user]} added as ${role}.`)).toBeVisible();
    await expect(alice.getByRole("combobox", { name: `Role of ${subjects[user]}` })).toHaveValue(role.toLowerCase());
  }
  await expectAccessible(alice, "members tab");

  // Each user now sees the catalog with their role; the outsider still sees nothing of it.
  for (const [user, access] of [
    ["erin", "editor"],
    ["ava", "approver"],
    ["vera", "viewer"],
  ] as const) {
    await pages[user].reload();
    await expect(pages[user].getByRole("button", { name: new RegExp(catalogName) })).toContainText(access);
  }
  const outsider = (await (await pages.olga.request.get("/api/v1/catalogs")).json()) as { id: string }[];
  expect(outsider.map((c) => c.id)).not.toContain(catalogId);
});

test("viewers and editors rate images; the minimum-rating filter and rating sort follow", async () => {
  const { alice, erin, vera } = pages;
  await openCatalog(alice, catalogName);
  await alice.getByLabel(/Choose images/).setInputFiles([jpeg("harbour.jpg"), jpeg("quay.jpg")]);
  await waitForActive(alice, "harbour.jpg");
  await waitForActive(alice, "quay.jpg");

  // The viewer rates by mouse, then changes the rating with the keyboard.
  await openCatalog(vera, catalogName);
  let pane = await openAsset(vera, "harbour.jpg");
  const stars = pane.getByRole("radiogroup", { name: "Your rating" });
  await expect(pane.getByText("No ratings yet.")).toBeVisible();
  await stars.getByRole("radio", { name: "Rate 4 of 5 stars" }).click();
  await expect(pane.getByText("Average 4.0 of 5 from 1 rating")).toBeVisible();
  await expect(stars.getByRole("radio", { name: "Rate 4 of 5 stars" })).toBeChecked();
  await stars.getByRole("radio", { name: "Rate 4 of 5 stars" }).focus();
  await vera.keyboard.press("ArrowRight");
  await expect(stars.getByRole("radio", { name: "Rate 5 of 5 stars" })).toBeFocused();
  await expect(pane.getByText("Average 5.0 of 5 from 1 rating")).toBeVisible();
  await expect(stars.getByRole("radio", { name: "Rate 5 of 5 stars" })).toBeChecked();
  await expectAccessible(vera, "detail with the rating widget");

  // An editor's rating counts too.
  await openCatalog(erin, catalogName);
  const erinPane = await openAsset(erin, "harbour.jpg");
  await erinPane.getByRole("radio", { name: "Rate 2 of 5 stars" }).click();
  await expect(erinPane.getByText("Average 3.5 of 5 from 2 ratings")).toBeVisible();

  // The viewer clears their rating: only the editor's 2 stars remain.
  await openCatalog(vera, catalogName);
  pane = await openAsset(vera, "harbour.jpg");
  await expect(pane.getByText("Average 3.5 of 5 from 2 ratings")).toBeVisible();
  await pane.getByRole("button", { name: "Remove my rating" }).click();
  await expect(pane.getByText("Average 2.0 of 5 from 1 rating")).toBeVisible();
  await expect(pane.getByText(/You have not rated this asset yet\./)).toBeVisible();

  pane = await openAsset(vera, "quay.jpg");
  await pane.getByRole("radio", { name: "Rate 4 of 5 stars" }).click();
  await expect(pane.getByText("Average 4.0 of 5 from 1 rating")).toBeVisible();
  await expect(card(vera, "harbour.jpg")).toHaveAccessibleName(/Average rating 2\.0 of 5, 1 ratings/);
  await expect(card(vera, "quay.jpg")).toContainText("4.0 (1)");

  // Highest rated first, then only images rated at least 3.
  await vera.getByRole("combobox", { name: "Sort by" }).selectOption({ label: "Highest rated" });
  await expect(vera.getByRole("button", { name: /^Open\s/ }).first()).toHaveAccessibleName(/^Open\s+quay\.jpg/);
  await vera.getByRole("combobox", { name: "Minimum rating" }).selectOption({ label: "At least 3 of 5" });
  await expect(card(vera, "harbour.jpg")).toHaveCount(0);
  await expect(card(vera, "quay.jpg")).toBeVisible();
  await expectAccessible(vera, "grid filtered by rating");
});

test("approval: held for review, changes requested, resubmitted, approved, then visible to viewers", async () => {
  test.setTimeout(20 * 60_000); // two uploads go through scanning and processing
  const { alice, erin, ava, vera } = pages;

  await openCatalog(alice, catalogName);
  await switchOn(alice, /Require approval/);
  await expect(alice.getByText("Approval is now required for new uploads.")).toBeVisible();
  await expect(alice.getByRole("switch", { name: /Uploaders may approve their own images/ })).not.toBeChecked();
  await expectAccessible(alice, "approval settings");

  // The editor uploads pier.jpg; the approver uploads own.jpg for the four-eyes check in the next test.
  await openCatalog(erin, catalogName);
  await erin.getByLabel(/Choose images/).setInputFiles([jpeg("pier.jpg")]);
  await openCatalog(ava, catalogName);
  await ava.getByLabel(/Choose images/).setInputFiles([jpeg("own.jpg")]);
  await waitForActive(erin, "pier.jpg");
  await expect(card(erin, "pier.jpg")).toHaveAccessibleName(/Waiting for approval/);

  // The viewer neither lists the held image nor reads it directly.
  await openCatalog(vera, catalogName);
  await expect(card(vera, "quay.jpg")).toBeVisible();
  await expect(card(vera, "pier.jpg")).toHaveCount(0);
  const held = (await (await erin.request.get(`/api/v1/catalogs/${catalogId}/assets`)).json()) as { items: { id: string; fileName: string }[] };
  const pierId = held.items.find((a) => a.fileName === "pier.jpg")?.id;
  expect(pierId).toBeDefined();
  expect((await vera.request.get(`/api/v1/catalogs/${catalogId}/assets/${pierId}`)).status()).toBe(404);

  // The approver requests changes from the review queue.
  await waitForActive(ava, "own.jpg");
  await openCatalog(ava, catalogName);
  await ava.getByRole("tab", { name: /^Review queue/ }).click();
  const queue = ava.getByRole("list", { name: "Waiting for approval" });
  const pierRow = queue.getByRole("listitem").filter({ has: ava.getByRole("button", { name: "Details of pier.jpg" }) });
  await expect(pierRow).toBeVisible();
  await expectAccessible(ava, "review queue");
  await pierRow.getByRole("button", { name: "Request changes" }).click();
  const dialog = await settledDialog(ava, "Request changes to pier.jpg");
  await expectAccessible(ava, "request-changes dialog");
  await dialog.getByRole("textbox", { name: /Reason/ }).fill("Please crop the watermark.");
  await dialog.getByRole("button", { name: "Request changes" }).click();
  await expect(ava.getByText("pier.jpg: Changes requested; editors can resubmit the asset.")).toBeVisible();
  await expect(queue.getByRole("button", { name: "Details of pier.jpg" })).toHaveCount(0);

  // The editor reads the request and resubmits.
  await openCatalog(erin, catalogName);
  let pane = await openAsset(erin, "pier.jpg");
  await expect(pane.getByText(/asked for changes:/)).toBeVisible();
  await expect(pane.getByText("Please crop the watermark.").first()).toBeVisible();
  await expectAccessible(erin, "detail with a change request");
  await pane.getByRole("button", { name: "Resubmit for review" }).click();
  await expect(pane.getByText("Resubmitted; the asset waits for review again.")).toBeVisible();

  // The approver approves from the queue; the viewer now sees the image.
  await openCatalog(ava, catalogName);
  await ava.getByRole("tab", { name: /^Review queue/ }).click();
  await queue
    .getByRole("listitem")
    .filter({ has: ava.getByRole("button", { name: "Details of pier.jpg" }) })
    .getByRole("button", { name: "Approve" })
    .click();
  await expect(ava.getByText("pier.jpg: Asset approved; viewers can now see it.")).toBeVisible();

  await openCatalog(vera, catalogName);
  await expect(card(vera, "pier.jpg")).toBeVisible();

  // The history records the whole round trip, newest first. Reload: the editor's page still holds the
  // history from before the approver's decision in another browser.
  await openCatalog(erin, catalogName);
  pane = await openAsset(erin, "pier.jpg");
  const history = pane.getByRole("region", { name: "Review history" });
  await expect(history.getByRole("listitem")).toHaveCount(3);
  await expect(history.getByRole("listitem").first()).toContainText("Approved");
});

test("four-eyes: the uploader cannot approve their own image until self-approval is allowed", async () => {
  const { alice, ava } = pages;
  await openCatalog(ava, catalogName);
  let pane = await openAsset(ava, "own.jpg");
  await expect(pane.getByRole("button", { name: "Approve" })).toBeDisabled();
  await expect(pane.getByRole("button", { name: "Approve" })).toHaveAccessibleDescription(/You uploaded this asset/);
  await expectAccessible(ava, "own upload with approve disabled");

  await openCatalog(alice, catalogName);
  await switchOn(alice, /Uploaders may approve their own images/);
  await expect(alice.getByText("Uploaders can now approve their own images.")).toBeVisible();

  await openCatalog(ava, catalogName);
  pane = await openAsset(ava, "own.jpg");
  await expect(pane.getByText(/You uploaded this asset/)).toHaveCount(0);
  await pane.getByRole("button", { name: "Approve" }).click();
  await expect(pane.getByText("Asset approved; viewers can now see it.")).toBeVisible();
});
