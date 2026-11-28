#!/usr/bin/env python3
"""Signs in through Keycloak and writes ZAP replacer settings for an authenticated API scan (W8 #28).

  python3 -I tools/ci/dast-session.py <user> <output-file>

The output file holds the `-config` options for ZAP's `-z` argument: two replacer rules that add the
ZIRRUS session and antiforgery cookies and the matching X-CSRF-TOKEN header to every request. Keycloak's
own cookies are left out. The file contains a live test-only session; keep it out of artifacts.
"""
import pathlib
import sys

sys.path.insert(0, str(pathlib.Path(__file__).resolve().parent))  # -I omits the script directory
from e2e_common import SITE, csrf, login

user, output = sys.argv[1], pathlib.Path(sys.argv[2])
session, landing = login(user)
if landing.url.rstrip("/") != SITE:
    sys.exit(f"sign-in as {user} did not return to the site: {landing.url}")
token = csrf(session)["token"]  # also sets the antiforgery cookie
# No spaces: ZAP splits its -z options on whitespace, and ";" alone is a valid cookie separator.
cookies = ";".join(f"{c.name}={c.value}" for c in session.cookies if "keycloak" not in (c.domain or ""))
if "zirrus.session=" not in cookies or any(" " in value for value in (cookies, token)):
    sys.exit("no zirrus.session cookie after sign-in, or a value contains a space")

rules = [("Cookie", cookies), ("X-CSRF-TOKEN", token)]
options = []
for index, (header, value) in enumerate(rules):
    prefix = f"replacer.full_list({index})"
    options += [f"-config {prefix}.description=zirrus-{header.lower()}", f"-config {prefix}.enabled=true",
                f"-config {prefix}.matchtype=REQ_HEADER", f"-config {prefix}.matchstr={header}",
                f"-config {prefix}.regex=false", f"-config {prefix}.replacement={value}"]
output.write_text(" ".join(options))
print(f"session for {user} written ({len(cookies)} cookie bytes)")
