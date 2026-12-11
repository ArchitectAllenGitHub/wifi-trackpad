"use strict";

const cacheName = "wifi-trackpad-shell-v10";
const shell = ["/", "/ble", "/trackpad.css", "/bluetooth.js", "/trackpad.js"];

self.addEventListener("install", event => {
    event.waitUntil(caches.open(cacheName)
        .then(cache => cache.addAll(shell.map(path => new Request(path, { cache: "reload" }))))
        .then(() => self.skipWaiting()));
});

self.addEventListener("activate", event => {
    event.waitUntil(caches.keys()
        .then(keys => Promise.all(keys
            .filter(key => key.startsWith("wifi-trackpad-shell-") && key !== cacheName)
            .map(key => caches.delete(key))))
        .then(() => self.clients.claim()));
});

self.addEventListener("fetch", event => {
    const url = new URL(event.request.url);
    if (event.request.method !== "GET" || url.origin !== self.location.origin)
        return;

    let key = url.pathname;
    if (event.request.mode === "navigate") {
        if (key === "/index.html")
            key = "/";
        else if (key === "/ble/")
            key = "/ble";
    }
    if (!shell.includes(key))
        return;

    event.respondWith(loadShell(event.request, key));
});

async function loadShell(request, key) {
    const cache = await caches.open(cacheName);
    const cached = await cache.match(key);
    const controller = new AbortController();
    const timeout = cached ? setTimeout(() => controller.abort(), 1500) : undefined;

    try {
        const response = await fetch(request, { signal: controller.signal });
        if (response.ok) {
            try { await cache.put(key, response.clone()); }
            catch { /* 缓存失败不影响在线访问。 */ }
        }
        return response;
    } catch (error) {
        if (cached)
            return cached;
        throw error;
    } finally {
        clearTimeout(timeout);
    }
}
