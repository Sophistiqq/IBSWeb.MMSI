#!/usr/bin/env node
/**
 * Idempotent MSAP Test Accounts & UserAccess Seeder (0 LLM tokens)
 *
 * Reads gitignored artifacts/proof-verify/test-accounts.local.json and ensures:
 *  1. Every test account exists in ASP.NET Identity with role "MSAP - User" and IsActive = true
 *     (via /Admin/User/Upsert).
 *  2. Every test account's MSAP UserAccess permission matrix matches test-accounts.local.json
 *     (via /MSAP/UserAccess/Create or /MSAP/UserAccess/Edit/{id}).
 *  3. Every test account can sign in at /Identity/Account/Login and open /MSAP/Home/Index
 *     (auto-resetting stale passwords on existing accounts via /Admin/User/ResetPassword if needed).
 *
 * Usage:
 *   node .agents/skills/proof-verify/scripts/seed-test-accounts.mjs
 *   node .agents/skills/proof-verify/scripts/seed-test-accounts.mjs --only OPERATIONS,FINANCE
 *   node .agents/skills/proof-verify/scripts/seed-test-accounts.mjs --reset-passwords
 *   node .agents/skills/proof-verify/scripts/seed-test-accounts.mjs --base-url http://localhost:5073 --headed
 */

import fs from "node:fs";
import path from "node:path";
import { createRequire } from "node:module";

const require = createRequire(new URL("../package.json", import.meta.url));
const { chromium } = require("playwright-core");

const PERMISSION_FIELDS = [
    "CanCreateCustomerOrderSlip",
    "CanEditCustomerOrderSlip",
    "CanApproveSchedule",
    "CanCreateDispatchTicket",
    "CanEditDispatchTicket",
    "CanViewRates",
    "CanManageRates",
    "CanApproveRateUpload",
    "CanCreateBilling",
    "CanDeleteBilling",
    "CanReverseBilling",
    "CanReviewBilling",
    "CanApproveFinalBilling",
    "CanCreateCollection",
    "CanAccessTreasury",
    "CanRevertCollectionBanking",
    "CanManageOtherTugCharges",
    "CanConfirmOtherTugCharges",
    "CanManageCustomerMasterFile",
    "CanManageServiceMasterFile",
    "CanManagePortMasterFile",
    "CanManageTerminalMasterFile",
    "CanManageVesselMasterFile",
    "CanManageTugboatMasterFile",
    "CanManageTugboatOwnerMasterFile",
    "CanManageTugMasterMasterFile",
    "CanManagePrincipalMasterFile",
    "CanManageBankAccountMasterFile",
    "CanManageMsapImport",
    "CanViewMaritimeReport"
];

const BROWSER_CANDIDATES = [
    "C:\\Program Files\\Google\\Chrome\\Application\\chrome.exe",
    "C:\\Program Files (x86)\\Google\\Chrome\\Application\\chrome.exe",
    "C:\\Program Files (x86)\\Microsoft\\Edge\\Application\\msedge.exe",
    "C:\\Program Files\\Microsoft\\Edge\\Application\\msedge.exe",
    "/Applications/Google Chrome.app/Contents/MacOS/Google Chrome",
    "/Applications/Microsoft Edge.app/Contents/MacOS/Microsoft Edge",
    "/usr/bin/google-chrome",
    "/usr/bin/chromium",
    "/usr/bin/microsoft-edge"
];

function parseArgs(argv) {
    const args = {
        baseUrl: "http://localhost:5073",
        file: "artifacts/proof-verify/test-accounts.local.json",
        only: null,
        resetPasswords: false,
        verifyLogin: true,
        headed: false
    };
    for (let i = 0; i < argv.length; i++) {
        const a = argv[i];
        if (a === "--base-url" && argv[i + 1]) args.baseUrl = argv[++i].replace(/\/$/, "");
        else if (a.startsWith("--base-url=")) args.baseUrl = a.slice(11).replace(/\/$/, "");
        else if (a === "--file" && argv[i + 1]) args.file = argv[++i];
        else if (a.startsWith("--file=")) args.file = a.slice(7);
        else if (a === "--only" && argv[i + 1]) args.only = new Set(argv[++i].split(",").map((s) => s.trim().toLowerCase()).filter(Boolean));
        else if (a.startsWith("--only=")) args.only = new Set(a.slice(7).split(",").map((s) => s.trim().toLowerCase()).filter(Boolean));
        else if (a === "--reset-passwords") args.resetPasswords = true;
        else if (a === "--no-verify-login") args.verifyLogin = false;
        else if (a === "--headed") args.headed = true;
    }
    return args;
}

function toCamel(pascal) {
    return pascal.charAt(0).toLowerCase() + pascal.slice(1);
}

function extractDesiredPermissions(userAccessObj) {
    const src = userAccessObj || {};
    const perms = {};
    for (const field of PERMISSION_FIELDS) {
        const camel = toCamel(field);
        perms[field] = Boolean(src[camel] ?? src[field] ?? false);
    }
    return perms;
}

function diffPermissions(actualRow, desiredPerms) {
    const diffs = [];
    for (const field of PERMISSION_FIELDS) {
        const camel = toCamel(field);
        const actualVal = Boolean(actualRow?.[camel] ?? actualRow?.[field] ?? false);
        const desiredVal = Boolean(desiredPerms[field]);
        if (actualVal !== desiredVal) {
            diffs.push({ field, actual: actualVal, desired: desiredVal });
        }
    }
    return diffs;
}

async function launchBrowser(headless) {
    const attempts = [
        { label: "chrome", opts: { channel: "chrome", headless } },
        { label: "msedge", opts: { channel: "msedge", headless } }
    ];
    for (const candidate of BROWSER_CANDIDATES) {
        if (fs.existsSync(candidate)) {
            attempts.push({ label: path.basename(candidate), opts: { executablePath: candidate, headless } });
            break;
        }
    }
    let lastErr = null;
    for (const attempt of attempts) {
        try {
            return await chromium.launch(attempt.opts);
        } catch (err) {
            lastErr = err;
        }
    }
    throw new Error(`Could not launch Chrome or Edge via playwright-core: ${lastErr?.message || "no supported browser found"}`);
}

async function checkHealth(baseUrl) {
    try {
        const res = await fetch(`${baseUrl}/health`);
        return res.ok;
    } catch {
        return false;
    }
}

async function loginOnPage(page, baseUrl, username, password) {
    await page.goto(`${baseUrl}/Identity/Account/Login`, { waitUntil: "load" });
    await page.fill("#username, input[name='Input.Username']", username);
    await page.fill("#password, input[name='Input.Password']", password);
    await Promise.all([
        page.waitForNavigation({ waitUntil: "load" }).catch(() => {}),
        page.click("#login-submit, button[type='submit']")
    ]);
    await page.waitForTimeout(300);
    const url = page.url();
    const ok = !url.toLowerCase().includes("/identity/account/login");
    return { ok, url };
}

async function getAdminUsers(adminPage) {
    return adminPage.evaluate(async () => {
        const res = await fetch("/Admin/User/GetAll", { credentials: "same-origin" });
        if (!res.ok) return { ok: false, status: res.status, data: [] };
        const json = await res.json();
        return { ok: true, status: res.status, data: Array.isArray(json?.data) ? json.data : [] };
    });
}

async function adminPostJson(adminPage, url, payload, token) {
    return adminPage.evaluate(async ({ url, payload, token }) => {
        const res = await fetch(url, {
            method: "POST",
            credentials: "same-origin",
            headers: {
                "Content-Type": "application/json",
                "RequestVerificationToken": token
            },
            body: JSON.stringify(payload)
        });
        const text = await res.text();
        let json = null;
        try {
            json = JSON.parse(text);
        } catch {
            // Non-JSON error response
        }
        return { ok: res.ok && Boolean(json?.success), status: res.status, json, text: json ? undefined : text.slice(0, 300) };
    }, { url, payload, token });
}

async function getUserAccessRows(adminPage, token) {
    return adminPage.evaluate(async ({ token }) => {
        const fd = new URLSearchParams();
        fd.append("__RequestVerificationToken", token);
        fd.append("draw", "1");
        fd.append("start", "0");
        fd.append("length", "1000");
        const res = await fetch("/MSAP/UserAccess/GetUserAccessList", {
            method: "POST",
            credentials: "same-origin",
            headers: { "Content-Type": "application/x-www-form-urlencoded" },
            body: fd.toString()
        });
        if (!res.ok) return { ok: false, status: res.status, data: [] };
        const json = await res.json();
        return { ok: true, status: res.status, data: Array.isArray(json?.data) ? json.data : [] };
    }, { token });
}

async function submitUserAccessForm(adminPage, url, fields) {
    return adminPage.evaluate(async ({ url, fields }) => {
        const getRes = await fetch(url, { credentials: "same-origin" });
        if (!getRes.ok) return { ok: false, status: getRes.status, error: `GET ${url} failed` };
        const html = await getRes.text();
        const doc = new DOMParser().parseFromString(html, "text/html");
        const form = Array.from(doc.querySelectorAll("form")).find((f) => !(f.getAttribute("action") || "").includes("Logout"));
        if (!form) return { ok: false, error: `No form found at ${url}` };
        const token = form.querySelector('input[name="__RequestVerificationToken"]')?.value || "";
        const fd = new URLSearchParams();
        if (token) fd.append("__RequestVerificationToken", token);
        for (const [k, v] of Object.entries(fields)) {
            if (v === undefined || v === null) continue;
            fd.append(k, typeof v === "boolean" ? (v ? "true" : "false") : String(v));
        }
        const postUrl = form.getAttribute("action") || url;
        const postRes = await fetch(postUrl, {
            method: "POST",
            credentials: "same-origin",
            headers: { "Content-Type": "application/x-www-form-urlencoded" },
            body: fd.toString(),
            redirect: "follow"
        });
        const respText = await postRes.text();
        const errDoc = new DOMParser().parseFromString(respText, "text/html");
        const errs = Array.from(errDoc.querySelectorAll(".field-validation-error, .validation-summary-errors li, .alert-danger"))
            .map((e) => e.textContent.trim())
            .filter(Boolean);
        const landedOnIndex = /\/MSAP\/UserAccess(?:\/Index)?(?:\?.*)?$/i.test(postRes.url);
        return {
            ok: postRes.ok && landedOnIndex && errs.length === 0,
            status: postRes.status,
            finalUrl: postRes.url,
            errs
        };
    }, { url, fields });
}

async function verifyAccountLogin(browser, baseUrl, username, password) {
    const ctx = await browser.newContext({ viewport: { width: 1280, height: 800 }, ignoreHTTPSErrors: true });
    try {
        const page = await ctx.newPage();
        page.setDefaultTimeout(12000);
        const loginRes = await loginOnPage(page, baseUrl, username, password);
        if (!loginRes.ok) {
            return { ok: false, stage: "login", finalUrl: loginRes.url };
        }
        const resp = await page.goto(`${baseUrl}/MSAP/Home/Index`, { waitUntil: "load" });
        const status = resp ? resp.status() : 0;
        const finalUrl = page.url();
        const denied = finalUrl.toLowerCase().includes("/accessdenied") || finalUrl.toLowerCase().includes("/login");
        return {
            ok: status >= 200 && status < 400 && !denied,
            stage: "msap-home",
            status,
            finalUrl
        };
    } finally {
        await ctx.close();
    }
}

async function main() {
    const opts = parseArgs(process.argv.slice(2));
    const credsPath = path.resolve(opts.file);
    if (!fs.existsSync(credsPath)) {
        throw new Error(`Account registry not found: ${credsPath}`);
    }

    const healthy = await checkHealth(opts.baseUrl);
    if (!healthy) {
        throw new Error(`IBSWeb is not reachable at ${opts.baseUrl}/health. Start IBSWeb first.`);
    }

    const creds = JSON.parse(fs.readFileSync(credsPath, "utf8"));
    if (!creds?.ADMIN?.username || !creds?.ADMIN?.password) {
        throw new Error(`ADMIN credentials are missing in ${credsPath}`);
    }

    const targetAccounts = (Array.isArray(creds.accounts) ? creds.accounts : []).filter((acct) => {
        if (!acct?.username) return false;
        if (!opts.only) return true;
        return opts.only.has(acct.username.toLowerCase());
    });
    if (targetAccounts.length === 0) {
        throw new Error("No matching accounts found to seed.");
    }

    const browser = await launchBrowser(!opts.headed);
    const results = [];

    try {
        const adminCtx = await browser.newContext({ viewport: { width: 1440, height: 900 }, ignoreHTTPSErrors: true });
        const adminPage = await adminCtx.newPage();
        adminPage.setDefaultTimeout(15000);

        const adminLogin = await loginOnPage(adminPage, opts.baseUrl, creds.ADMIN.username, creds.ADMIN.password);
        if (!adminLogin.ok) {
            throw new Error(`Admin login failed for "${creds.ADMIN.username}" (stayed on ${adminLogin.url}).`);
        }
        console.log(`[seed-accounts] Signed in as admin "${creds.ADMIN.username}".`);

        // Step 1: Ensure Identity users exist, are active, and have role "MSAP - User"
        await adminPage.goto(`${opts.baseUrl}/Admin/User/Index`, { waitUntil: "load" });
        const adminToken = await adminPage.locator('input[name="__RequestVerificationToken"]').first().inputValue();
        if (!adminToken) {
            throw new Error("Could not locate antiforgery token on /Admin/User/Index.");
        }

        let usersRes = await getAdminUsers(adminPage);
        if (!usersRes.ok) {
            throw new Error(`Failed to fetch /Admin/User/GetAll (HTTP ${usersRes.status}).`);
        }

        const existingByUsername = new Map(
            usersRes.data.map((u) => [String(u.username || "").toLowerCase(), u])
        );

        for (const acct of targetAccounts) {
            const username = String(acct.username).trim();
            const displayName = String(acct.displayName || acct.userAccess?.displayName || username).trim().toUpperCase();
            const password = acct.password || creds.passwordAllCoreAccounts || "";
            const role = acct.role || "MSAP - User";

            if (!password) {
                throw new Error(`No password configured for "${username}" in ${credsPath}.`);
            }

            const existing = existingByUsername.get(username.toLowerCase());
            let identityAction = "unchanged";

            if (!existing) {
                const upsert = await adminPostJson(adminPage, "/Admin/User/Upsert", {
                    Id: null,
                    Username: username,
                    Name: displayName,
                    Department: null,
                    Role: role,
                    Password: password,
                    IsActive: true
                }, adminToken);
                if (!upsert.ok) {
                    throw new Error(`Failed to create user "${username}": ${JSON.stringify(upsert)}`);
                }
                identityAction = "created";
                console.log(`[seed-accounts] Created user "${username}" (${displayName}) with role "${role}".`);
            } else {
                const existingRoles = String(existing.role || "").split(",").map((r) => r.trim().toLowerCase());
                const needsUpdate =
                    String(existing.name || "").trim().toUpperCase() !== displayName ||
                    !existingRoles.includes(role.toLowerCase()) ||
                    !existing.isActive;

                if (needsUpdate) {
                    const upsert = await adminPostJson(adminPage, "/Admin/User/Upsert", {
                        Id: existing.id,
                        Username: existing.username,
                        Name: displayName,
                        Department: null,
                        Role: role,
                        Password: null,
                        IsActive: true
                    }, adminToken);
                    if (!upsert.ok) {
                        throw new Error(`Failed to update user "${username}": ${JSON.stringify(upsert)}`);
                    }
                    identityAction = "updated";
                    console.log(`[seed-accounts] Updated user "${username}" (${displayName}, role "${role}", active).`);
                }

                if (opts.resetPasswords) {
                    const reset = await adminPostJson(adminPage, "/Admin/User/ResetPassword", {
                        UserId: existing.id,
                        NewPassword: password
                    }, adminToken);
                    if (!reset.ok) {
                        throw new Error(`Failed to reset password for "${username}": ${JSON.stringify(reset)}`);
                    }
                    identityAction = identityAction === "unchanged" ? "password-reset" : `${identityAction}+password-reset`;
                    console.log(`[seed-accounts] Reset password for existing user "${username}".`);
                }
            }

            results.push({
                username,
                displayName,
                role,
                identityAction,
                userId: existing?.id || null,
                userAccessAction: "pending",
                userAccessId: null,
                permissionsEnabled: 0,
                loginVerified: false
            });
        }

        // Refresh user list to capture newly created user IDs
        usersRes = await getAdminUsers(adminPage);
        const refreshedByUsername = new Map(
            usersRes.data.map((u) => [String(u.username || "").toLowerCase(), u])
        );
        for (const r of results) {
            const u = refreshedByUsername.get(r.username.toLowerCase());
            if (!u?.id) {
                throw new Error(`User "${r.username}" not found in /Admin/User/GetAll after upsert.`);
            }
            r.userId = u.id;
        }

        // Step 2: Sync MSAP UserAccess permission matrix for each account
        await adminPage.goto(`${opts.baseUrl}/MSAP/UserAccess/Index`, { waitUntil: "load" });
        const uaToken = await adminPage.locator('input[name="__RequestVerificationToken"]').first().inputValue();
        if (!uaToken) {
            throw new Error("Could not locate antiforgery token on /MSAP/UserAccess/Index.");
        }

        let uaListRes = await getUserAccessRows(adminPage, uaToken);
        if (!uaListRes.ok) {
            throw new Error(`Failed to fetch /MSAP/UserAccess/GetUserAccessList (HTTP ${uaListRes.status}).`);
        }

        const uaByUserId = new Map(uaListRes.data.map((row) => [String(row.userId), row]));

        for (let i = 0; i < targetAccounts.length; i++) {
            const acct = targetAccounts[i];
            const rec = results[i];
            const desiredPerms = extractDesiredPermissions(acct.userAccess);
            rec.permissionsEnabled = Object.values(desiredPerms).filter(Boolean).length;

            const existingUa = uaByUserId.get(String(rec.userId));
            if (!existingUa) {
                const createRes = await submitUserAccessForm(adminPage, "/MSAP/UserAccess/Create", {
                    UserId: rec.userId,
                    ...desiredPerms
                });
                if (!createRes.ok) {
                    throw new Error(`Failed to create UserAccess for "${rec.username}": ${JSON.stringify(createRes)}`);
                }
                rec.userAccessAction = "created";
                console.log(`[seed-accounts] Created UserAccess for "${rec.username}" (${rec.permissionsEnabled} permissions enabled).`);
            } else {
                const diffs = diffPermissions(existingUa, desiredPerms);
                rec.userAccessId = existingUa.id;
                if (diffs.length > 0) {
                    const editRes = await submitUserAccessForm(adminPage, `/MSAP/UserAccess/Edit/${existingUa.id}`, {
                        Id: existingUa.id,
                        UserId: rec.userId,
                        ...desiredPerms
                    });
                    if (!editRes.ok) {
                        throw new Error(`Failed to update UserAccess for "${rec.username}": ${JSON.stringify(editRes)}`);
                    }
                    rec.userAccessAction = `updated (${diffs.length} flags)`;
                    console.log(`[seed-accounts] Updated UserAccess #${existingUa.id} for "${rec.username}" (${diffs.length} flags synced).`);
                } else {
                    rec.userAccessAction = "unchanged";
                    console.log(`[seed-accounts] UserAccess #${existingUa.id} for "${rec.username}" already matches (${rec.permissionsEnabled} permissions).`);
                }
            }
        }

        // Step 3: Re-read UserAccess list and assert 100% permission match
        uaListRes = await getUserAccessRows(adminPage, uaToken);
        const verifiedUaByUserId = new Map(uaListRes.data.map((row) => [String(row.userId), row]));

        for (let i = 0; i < targetAccounts.length; i++) {
            const acct = targetAccounts[i];
            const rec = results[i];
            const desiredPerms = extractDesiredPermissions(acct.userAccess);
            const savedRow = verifiedUaByUserId.get(String(rec.userId));
            if (!savedRow) {
                throw new Error(`Verification failed: UserAccess row missing for "${rec.username}" (${rec.userId}).`);
            }
            rec.userAccessId = savedRow.id;
            const remainingDiffs = diffPermissions(savedRow, desiredPerms);
            if (remainingDiffs.length > 0) {
                throw new Error(`Verification failed: permission mismatch for "${rec.username}": ${JSON.stringify(remainingDiffs)}`);
            }
        }

        // Step 4: Verify live login + /MSAP/Home/Index access for every seeded account
        if (opts.verifyLogin) {
            for (let i = 0; i < targetAccounts.length; i++) {
                const acct = targetAccounts[i];
                const rec = results[i];
                const password = acct.password || creds.passwordAllCoreAccounts || "";

                let check = await verifyAccountLogin(browser, opts.baseUrl, rec.username, password);
                if (!check.ok && check.stage === "login") {
                    console.log(`[seed-accounts] Login failed for existing user "${rec.username}"; resetting password and retrying...`);
                    const reset = await adminPostJson(adminPage, "/Admin/User/ResetPassword", {
                        UserId: rec.userId,
                        NewPassword: password
                    }, uaToken);
                    if (!reset.ok) {
                        throw new Error(`Failed to reset password for "${rec.username}": ${JSON.stringify(reset)}`);
                    }
                    rec.identityAction = rec.identityAction === "unchanged" ? "password-reset" : `${rec.identityAction}+password-reset`;
                    check = await verifyAccountLogin(browser, opts.baseUrl, rec.username, password);
                }

                if (!check.ok) {
                    throw new Error(`Login/MSAP verification failed for "${rec.username}": ${JSON.stringify(check)}`);
                }
                rec.loginVerified = true;
                rec.verifiedUrl = check.finalUrl;
                console.log(`[seed-accounts] Verified login & MSAP access for "${rec.username}" -> ${check.finalUrl}`);
            }
        }

        const report = {
            timestamp: new Date().toISOString(),
            baseUrl: opts.baseUrl,
            total: results.length,
            passed: results.length,
            results
        };
        const outPath = path.resolve("artifacts/proof-verify/latest-seed-accounts.json");
        fs.mkdirSync(path.dirname(outPath), { recursive: true });
        fs.writeFileSync(outPath, JSON.stringify(report, null, 2) + "\n", "utf8");
        console.log(`\n[seed-accounts] PASS: ${results.length}/${results.length} accounts ready. Report: ${outPath}`);
        console.table(results.map((r) => ({
            username: r.username,
            displayName: r.displayName,
            identity: r.identityAction,
            userAccess: r.userAccessAction,
            perms: r.permissionsEnabled,
            loginOk: r.loginVerified
        })));
    } finally {
        await browser.close();
    }
}

main().catch((err) => {
    console.error(`[seed-accounts] ERROR: ${err?.message || err}`);
    process.exitCode = 1;
});
