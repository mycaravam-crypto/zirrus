import AxeBuilder from "@axe-core/playwright";
import { expect, type Browser, type Page } from "@playwright/test";
import { readFileSync } from "node:fs";
import path from "node:path";
import { fileURLToPath } from "node:url";

// Shared helpers for the Playwright journeys. Users and passwords are the test-only ones from
// deploy/keycloak/zirrus-realm.json; catalog roles are granted per catalog inside ZIRRUS.
export const users = {
  alice: "ci-test-only-alice", // organization administrator
  erin: "ci-test-only-erin",
  ava: "ci-test-only-ava",
  vera: "ci-test-only-vera",
  olga: "ci-test-only-olga", // never granted anything
} as const;
export type User = keyof typeof users;

/** The JPEG fixture; journeys upload it under several names (duplicates are reported, not refused). */
export const fixture = path.resolve(path.dirname(fileURLToPath(import.meta.url)), "../../../tools/ci/fixtures/gradient-640x480.jpg");
const fixtureBytes = readFileSync(fixture);

/** The fixture as an upload under another file name. */
export const jpeg = (name: string) => ({ name, mimeType: "image/jpeg", buffer: fixtureBytes });

/** Signs in through Keycloak and waits for the signed-in shell. */
export async function signIn(page: Page, user: User) {
  await page.goto("/");
  await page.getByRole("link", { name: "Sign in" }).click();
  await page.locator("#username").fill(user);
  await page.locator("#password").fill(users[user]);
  await page.locator("#kc-login").click();
  await expect(page.getByText(/^Signed in as/)).toBeVisible();
}

/** A page in its own browser context, signed in as the user. */
export async function signedInPage(browser: Browser, user: User) {
  const page = await (await browser.newContext()).newPage();
  await signIn(page, user);
  return page;
}

/** The identity-provider subject of the signed-in user (what catalog roles are granted to). */
export async function subjectOf(page: Page) {
  return ((await (await page.request.get("/api/v1/me")).json()) as { subject: string }).subject;
}

/** Zero critical or serious axe-core findings (Q6). */
export async function expectAccessible(page: Page, label: string) {
  const results = await new AxeBuilder({ page }).withTags(["wcag2a", "wcag2aa", "wcag21a", "wcag21aa", "wcag22aa"]).analyze();
  const blocking = results.violations.filter((v) => v.impact === "critical" || v.impact === "serious");
  expect(blocking.map((v) => `${v.id}: ${v.help} (${v.nodes.length})`), `axe findings on ${label}`).toEqual([]);
}

/** Calls the API as the page's user with the CSRF token and expects success. */
export async function api(page: Page, method: "POST" | "PUT" | "PATCH", url: string, data: unknown) {
  const token = (await (await page.request.get("/api/v1/antiforgery")).json()) as { token: string };
  const response = await page.request.fetch(url, { method, data, headers: { "X-CSRF-TOKEN": token.token } });
  expect(response.ok(), `${method} ${url}: ${response.status()}`).toBeTruthy();
  return response.json() as Promise<Record<string, unknown>>;
}

/** Reloads and opens a catalog in the navigation (fresh catalog settings, lists and counts). */
export async function openCatalog(page: Page, name: string) {
  await page.reload();
  await page.getByRole("button", { name: new RegExp(name) }).click();
  await expect(page.getByRole("heading", { name: `Assets in ${name}` })).toBeVisible();
}

/** The grid card of an asset; its accessible name is "Open <name>" plus badges and rating. */
export const card = (page: Page, fileName: string) => page.getByRole("button", { name: new RegExp(`^Open\\s+${fileName.replace(".", "\\.")}`) });

/** Waits until the pipeline has activated an asset: its card shows the thumbnail. */
export async function waitForActive(page: Page, fileName: string) {
  await expect(card(page, fileName).locator("img")).toBeVisible({ timeout: 8 * 60_000 });
}
