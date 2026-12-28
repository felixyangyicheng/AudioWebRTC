/* #17: minimal offline shell for the Blazor WASM lobby.
 * Strategy: navigations are NETWORK-FIRST (a live server always wins; the
 * cache is only the offline fallback), same-origin static assets are
 * CACHE-FIRST (framework files are content-hashed by MapStaticAssets).
 * Hub/API/auth POSTs are never touched. Bump CACHE on deploy to invalidate.
 */
const CACHE = "webrtc-shell-v1";

self.addEventListener("install", () => {
    self.skipWaiting();
});

self.addEventListener("activate", (event) => {
    event.waitUntil((async () => {
        for (const key of await caches.keys()) {
            if (key !== CACHE) {
                await caches.delete(key);
            }
        }
        await self.clients.claim();
    })());
});

self.addEventListener("fetch", (event) => {
    const req = event.request;
    if (req.method !== "GET" || !req.url.startsWith(self.location.origin)) {
        return;
    }

    const url = new URL(req.url);
    if (url.pathname.startsWith("/Hubs") || url.pathname.startsWith("/api")
        || url.pathname.startsWith("/account")) {
        return; // live endpoints: never cached
    }

    if (req.mode === "navigate") {
        event.respondWith(
            fetch(req)
                .then((res) => {
                    const copy = res.clone();
                    caches.open(CACHE).then((c) => c.put(req, copy)).catch(() => { });
                    return res;
                })
                .catch(async () => (await caches.match(req)) || (await caches.match("/login")) || Response.error())
        );
        return;
    }

    event.respondWith(
        caches.match(req).then((hit) => hit ||
            fetch(req).then((res) => {
                const copy = res.clone();
                caches.open(CACHE).then((c) => c.put(req, copy)).catch(() => { });
                return res;
            }))
    );
});
