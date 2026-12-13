// Signing in and out, and what happens when the session ends underneath us.

import { post, get, onUnauthorized } from "./api.js";
import { store } from "./store.js";
import * as live from "./live.js";
import { navigate, currentPath, mayLeave } from "./router.js";
import { toast } from "./ui.js";

let unmount = null;

/** The shell registers how to tear itself down when the session ends. */
export function onSignedOut(fn) { unmount = fn; }

export async function signOut() {
    if (!(await mayLeave())) return;
    try { await post("/auth/logout"); } catch { /* already gone */ }
    endSession("/login");
}

function endSession(to, message) {
    const wasLoaded = store.loaded;
    store.unload();
    if (unmount) unmount();
    if (message && wasLoaded) toast(message, { type: "warn" });
    navigate(to, { replace: true });
}

onUnauthorized(() => {
    if (!store.loaded) return;
    const back = currentPath();
    endSession("/login?next=" + encodeURIComponent(back), "You've been signed out. Sign in again to continue.");
});
// WindowsGSM was updated while this page stayed open (another tab, the tray, auto-update): its code is the old
// version's, talking to the new one. Offer a reload rather than doing it — there may be unsaved edits on the page.
live.on("reconnected", msg => {
    const now = msg.data && msg.data.version, was = store.info && store.info.version;
    if (!now || !was || now === was) return;
    store.info.version = now;
    toast(`WindowsGSM was updated to ${now}`, { text: "Reload to use the new version.", timeout: 600000, action: { label: "Reload", onClick: () => location.reload() } });
});
live.on("signedOut", () => endSession("/login", "Your session ended — it was signed out elsewhere or the account changed."));

/** Is anyone signed in? Also tells us if first-run setup is still needed. */
export async function probe() {
    const info = await get("/info");
    store.info = info;
    if (info.setupRequired) return { info, signedIn: false };
    try { await get("/auth/me"); return { info, signedIn: true }; }
    catch (e) { if (e.status === 401) return { info, signedIn: false }; throw e; }
}
