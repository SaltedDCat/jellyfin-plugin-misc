(() => {
    'use strict';

    if (window.__saltedDCatMultiSourceLoaded) return;
    window.__saltedDCatMultiSourceLoaded = true;

    const STORAGE_KEY = 'salteddcat.multisource.preferredKey';
    const CACHE_TTL_MS = 10000;
    const PLAYBACK_INFO_RE = /\/Items\/([0-9a-fA-F]{32}|[0-9a-fA-F-]{36})\/PlaybackInfo(?:\?|$)/i;

    /** @type {Map<string, { id: string, key: string }>} */
    const selectedByVersion = new Map();
    /** @type {Map<string, { data: any, ts: number }>} */
    const itemCache = new Map();
    /** @type {WeakMap<HTMLSelectElement, { controller: AbortController | null, itemId: string | null, data: any }>} */
    const pageState = new WeakMap();
    /** @type {WeakSet<Element>} */
    const boundVersionSelects = new WeakSet();

    let rememberWebSelection = true;

    function normalizeId(raw) {
        return raw ? String(raw).replace(/-/g, '').toLowerCase() : '';
    }

    function getRememberedKey() {
        if (!rememberWebSelection) return '';
        try {
            return window.localStorage.getItem(STORAGE_KEY) || '';
        } catch {
            return '';
        }
    }

    function setRememberedKey(key) {
        if (!rememberWebSelection || !key) return;
        try {
            window.localStorage.setItem(STORAGE_KEY, String(key).toLowerCase());
        } catch {
            // Ignore storage quota or private-mode errors.
        }
    }

    function extractBodyMediaSourceId(body) {
        if (typeof body !== 'string' || !body.trim().startsWith('{')) return '';
        try {
            const parsed = JSON.parse(body);
            if (!parsed || typeof parsed !== 'object') return '';
            for (const k of Object.keys(parsed)) {
                if (k.toLowerCase() === 'mediasourceid' && typeof parsed[k] === 'string') {
                    return parsed[k];
                }
            }
        } catch {
            // Ignore invalid JSON.
        }
        return '';
    }

    function rewritePlaybackInfoUrl(rawUrl, body) {
        if (typeof rawUrl !== 'string') return rawUrl;
        const match = rawUrl.match(PLAYBACK_INFO_RE);
        if (!match) return rawUrl;

        const base = window.location.origin;
        let url;
        try {
            url = new URL(rawUrl, base);
        } catch {
            return rawUrl;
        }

        // Do not overwrite if caller already specified plugin params.
        if (url.searchParams.has('_msId') || url.searchParams.has('_msKey')) {
            return rawUrl;
        }

        const routeItemId = normalizeId(match[1]);
        const queryMsId = url.searchParams.get('MediaSourceId') || url.searchParams.get('mediaSourceId') || '';
        const bodyMsId = extractBodyMediaSourceId(body);
        const versionId = normalizeId(queryMsId || bodyMsId) || routeItemId;

        const explicit = selectedByVersion.get(versionId);
        if (explicit && explicit.id) {
            url.searchParams.set('_msId', explicit.id);
        } else {
            const remembered = getRememberedKey();
            if (remembered) {
                url.searchParams.set('_msKey', remembered);
            } else {
                return rawUrl;
            }
        }

        // Preserve relative URL shape when original URL was relative.
        if (/^https?:\/\//i.test(rawUrl)) {
            return url.toString();
        }
        return url.pathname + url.search + url.hash;
    }

    // Install PlaybackInfo interceptors immediately before Jellyfin Web runs playback requests.
    const originalXhrOpen = XMLHttpRequest.prototype.open;
    const originalXhrSetRequestHeader = XMLHttpRequest.prototype.setRequestHeader;
    const originalXhrSend = XMLHttpRequest.prototype.send;

    XMLHttpRequest.prototype.open = function (method, url, async, user, password) {
        this.__msMethod = method;
        this.__msUrl = typeof url === 'string' ? url : (url && url.toString ? url.toString() : url);
        this.__msAsync = async;
        this.__msUser = user;
        this.__msPassword = password;
        this.__msHeaders = [];
        return originalXhrOpen.apply(this, arguments);
    };

    XMLHttpRequest.prototype.setRequestHeader = function (name, value) {
        if (Array.isArray(this.__msHeaders)) {
            this.__msHeaders.push([name, value]);
        }
        return originalXhrSetRequestHeader.apply(this, arguments);
    };

    XMLHttpRequest.prototype.send = function (body) {
        if (typeof this.__msUrl === 'string' && PLAYBACK_INFO_RE.test(this.__msUrl)) {
            const rewritten = rewritePlaybackInfoUrl(this.__msUrl, body);
            if (rewritten !== this.__msUrl) {
                const savedHeaders = Array.isArray(this.__msHeaders) ? this.__msHeaders.slice() : [];
                const args = [this.__msMethod, rewritten];
                if (arguments.length > 0 || this.__msAsync !== undefined) args.push(this.__msAsync !== false);
                if (this.__msUser !== undefined) args.push(this.__msUser);
                if (this.__msPassword !== undefined) args.push(this.__msPassword);
                originalXhrOpen.apply(this, args);
                this.__msUrl = rewritten;
                for (const [name, value] of savedHeaders) {
                    originalXhrSetRequestHeader.call(this, name, value);
                }
            }
        }
        return originalXhrSend.apply(this, arguments);
    };

    if (typeof window.fetch === 'function') {
        const originalFetch = window.fetch;
        window.fetch = function (input, init) {
            try {
                const rawUrl = typeof input === 'string'
                    ? input
                    : (input instanceof Request ? input.url : String(input));
                if (PLAYBACK_INFO_RE.test(rawUrl)) {
                    const body = init && typeof init.body === 'string' ? init.body : undefined;
                    const rewritten = rewritePlaybackInfoUrl(rawUrl, body);
                    if (rewritten !== rawUrl) {
                        if (typeof input === 'string') {
                            return originalFetch.call(this, rewritten, init);
                        }
                        if (input instanceof Request) {
                            const req = new Request(rewritten, input);
                            return originalFetch.call(this, req, init);
                        }
                    }
                }
            } catch {
                // Fall back to original fetch on any unexpected error.
            }
            return originalFetch.apply(this, arguments);
        };
    }

    function getCurrentItemIdFromUrl() {
        const hash = window.location.hash || '';
        const qIndex = hash.indexOf('?');
        if (qIndex >= 0) {
            const params = new URLSearchParams(hash.slice(qIndex + 1));
            const id = params.get('id');
            if (id && /^[0-9a-fA-F-]{32,36}$/.test(id)) return id;
        }
        const searchParams = new URLSearchParams(window.location.search || '');
        const sid = searchParams.get('id');
        if (sid && /^[0-9a-fA-F-]{32,36}$/.test(sid)) return sid;
        return null;
    }

    function ensureMirrorContainer(form, versionContainer) {
        let container = form.querySelector('.selectMirrorSourceContainer');
        if (container) return container;

        container = document.createElement('div');
        container.className = 'selectContainer selectMirrorSourceContainer hide trackSelectionFieldContainer flex-shrink-zero';
        container.innerHTML =
            '<span class="material-icons detailTrackIcon cloud_queue" aria-hidden="true"></span>' +
            '<span class="detailTrackValue" aria-hidden="true"></span>' +
            '<select is="emby-select" class="selectMirrorSource detailTrackSelect" label="播放源"></select>';

        if (versionContainer && versionContainer.parentElement === form) {
            versionContainer.after(container);
        } else {
            form.prepend(container);
        }

        const select = container.querySelector('.selectMirrorSource');
        if (select) {
            if (typeof select.setLabel === 'function') {
                select.setLabel('播放源');
            } else {
                select.setAttribute('label', '播放源');
                select.setAttribute('aria-label', '播放源');
            }
            window.requestAnimationFrame(() => {
                if (!container.querySelector('.selectLabel')) {
                    const labelEl = document.createElement('label');
                    labelEl.className = 'selectLabel';
                    labelEl.textContent = '播放源';
                    select.before(labelEl);
                }
            });
            select.addEventListener('change', () => {
                syncDisplayValue(container, select);
                const versionSelect = form.querySelector('.selectSource');
                const versionId = normalizeId(versionSelect?.value || getCurrentItemIdFromUrl() || '');
                const selectedOpt = select.options[select.selectedIndex];
                if (versionId && selectedOpt) {
                    const id = selectedOpt.value;
                    const key = selectedOpt.dataset.sourceKey || '';
                    selectedByVersion.set(versionId, { id, key });
                    setRememberedKey(key);
                }
            });
        }

        return container;
    }

    function syncDisplayValue(container, select) {
        const valueEl = container.querySelector('.detailTrackValue');
        if (!valueEl) return;
        const opt = select.options[select.selectedIndex];
        valueEl.textContent = opt ? (opt.label || opt.textContent) : '';
    }

    function renderMirrorOptions(form, data) {
        const versionContainer = form.querySelector('.selectSourceContainer');
        const versionSelect = form.querySelector('.selectSource');
        const mirrorContainer = ensureMirrorContainer(form, versionContainer);
        const mirrorSelect = mirrorContainer.querySelector('.selectMirrorSource');
        if (!mirrorSelect) return;

        if (!data || !data.Versions) {
            mirrorContainer.classList.add('hide');
            return;
        }

        rememberWebSelection = data.RememberWebSelection !== false;

        const currentVersionId = normalizeId(versionSelect?.value || data.ItemId || getCurrentItemIdFromUrl() || '');
        const options = data.Versions[currentVersionId];

        if (!Array.isArray(options) || options.length < 2) {
            mirrorContainer.classList.add('hide');
            mirrorSelect.replaceChildren();
            syncDisplayValue(mirrorContainer, mirrorSelect);
            return;
        }

        const existingSelection = selectedByVersion.get(currentVersionId);
        const rememberedKey = getRememberedKey();
        const serverDefaultId = data.DefaultSourceIds && data.DefaultSourceIds[currentVersionId];

        let targetId = '';
        if (existingSelection && options.some(o => o.Id === existingSelection.id)) {
            targetId = existingSelection.id;
        } else if (rememberedKey) {
            const byKey = options.find(o => (o.Key || '').toLowerCase() === rememberedKey);
            if (byKey) targetId = byKey.Id;
        }
        if (!targetId && serverDefaultId && options.some(o => o.Id === serverDefaultId)) {
            targetId = serverDefaultId;
        }
        if (!targetId) {
            targetId = options[0].Id;
        }

        const fragment = document.createDocumentFragment();
        for (const opt of options) {
            const el = document.createElement('option');
            el.value = opt.Id;
            el.dataset.sourceKey = opt.Key || '';
            el.textContent = opt.Label || opt.Key || opt.Id;
            if (opt.Id === targetId) el.selected = true;
            fragment.appendChild(el);
        }

        mirrorSelect.replaceChildren(fragment);
        mirrorSelect.value = targetId;
        syncDisplayValue(mirrorContainer, mirrorSelect);

        const chosen = options.find(o => o.Id === targetId) || options[0];
        selectedByVersion.set(currentVersionId, { id: chosen.Id, key: chosen.Key || '' });

        mirrorContainer.classList.remove('hide');
        // Ensure trackSelections form is visible even if Jellyfin hid it for a single-version item.
        form.classList.remove('hide');
    }

    function normalizeResponse(raw) {
        if (!raw || typeof raw !== 'object') return null;
        const versionsRaw = raw.Versions || raw.versions;
        if (!versionsRaw || typeof versionsRaw !== 'object') return null;

        const versions = {};
        for (const [vid, list] of Object.entries(versionsRaw)) {
            if (!Array.isArray(list)) continue;
            versions[normalizeId(vid)] = list.map(item => ({
                Id: item.Id ?? item.id ?? '',
                Key: item.Key ?? item.key ?? '',
                Label: item.Label ?? item.label ?? '',
                IsPrimary: Boolean(item.IsPrimary ?? item.isPrimary),
                IsRemote: Boolean(item.IsRemote ?? item.isRemote),
                Protocol: item.Protocol ?? item.protocol ?? 'File',
                Priority: Number(item.Priority ?? item.priority ?? 100)
            }));
        }

        const defaultsRaw = raw.DefaultSourceIds || raw.defaultSourceIds || {};
        const defaultSourceIds = {};
        for (const [vid, sid] of Object.entries(defaultsRaw)) {
            defaultSourceIds[normalizeId(vid)] = String(sid);
        }

        return {
            ItemId: normalizeId(raw.ItemId || raw.itemId || ''),
            RememberWebSelection: raw.RememberWebSelection ?? raw.rememberWebSelection ?? true,
            Versions: versions,
            DefaultSourceIds: defaultSourceIds
        };
    }

    async function fetchItemSources(itemId, signal) {
        const key = normalizeId(itemId);
        const cached = itemCache.get(key);
        if (cached && (Date.now() - cached.ts) < CACHE_TTL_MS) {
            return cached.data;
        }

        const apiClient = window.ApiClient;
        if (!apiClient || typeof apiClient.getUrl !== 'function') return null;

        const url = apiClient.getUrl('MultiSource/Items/' + encodeURIComponent(itemId));
        const headers = { 'Accept': 'application/json' };
        if (typeof apiClient.setRequestHeaders === 'function') {
            apiClient.setRequestHeaders(headers);
        }
        if (!headers.Authorization && typeof apiClient.accessToken === 'function' && apiClient.accessToken()) {
            headers.Authorization = 'MediaBrowser Token="' + apiClient.accessToken() + '"';
        }

        try {
            const res = await fetch(url, { method: 'GET', headers, signal });
            if (!res.ok) {
                itemCache.set(key, { data: null, ts: Date.now() });
                return null;
            }
            const json = await res.json();
            const normalized = normalizeResponse(json);
            itemCache.set(key, { data: normalized, ts: Date.now() });
            return normalized;
        } catch (err) {
            if (signal?.aborted) throw err;
            itemCache.set(key, { data: null, ts: Date.now() });
            return null;
        }
    }

    function bindVersionSelect(form, versionSelect) {
        if (!versionSelect || boundVersionSelects.has(versionSelect)) return;
        boundVersionSelects.add(versionSelect);

        versionSelect.addEventListener('change', () => {
            const st = pageState.get(versionSelect);
            if (st && st.data) {
                renderMirrorOptions(form, st.data);
            }
        });

        new MutationObserver(() => {
            const st = pageState.get(versionSelect);
            if (st && st.data) {
                renderMirrorOptions(form, st.data);
            }
        }).observe(versionSelect, { childList: true });
    }

    function syncDetailPage(page) {
        if (!page || page.classList.contains('hide')) return;
        const form = page.querySelector('form.trackSelections');
        const versionSelect = form?.querySelector('.selectSource');
        if (!form || !versionSelect) return;

        bindVersionSelect(form, versionSelect);

        const itemId = getCurrentItemIdFromUrl();
        if (!itemId) return;

        const normalizedItemId = normalizeId(itemId);
        let st = pageState.get(versionSelect);
        if (!st) {
            st = { controller: null, itemId: null, loadedItemId: null, data: null };
            pageState.set(versionSelect, st);
        }

        if (st.loadedItemId === normalizedItemId) {
            renderMirrorOptions(form, st.data);
            return;
        }

        if (st.itemId === normalizedItemId && st.controller) {
            return;
        }

        st.controller?.abort();
        const controller = new AbortController();
        st.controller = controller;
        st.itemId = normalizedItemId;
        st.loadedItemId = null;
        st.data = null;

        fetchItemSources(itemId, controller.signal)
            .then(data => {
                if (controller.signal.aborted || st.itemId !== normalizedItemId) return;
                st.controller = null;
                st.loadedItemId = normalizedItemId;
                st.data = data;
                renderMirrorOptions(form, data);
            })
            .catch(() => {
                if (st.controller === controller) {
                    st.controller = null;
                    st.loadedItemId = normalizedItemId;
                }
            });
    }

    function scanVisibleDetailPages() {
        const pages = document.querySelectorAll('.itemDetailPage:not(.hide)');
        for (const page of pages) {
            syncDetailPage(page);
        }
    }

    let scheduled = false;
    function scheduleScan() {
        if (scheduled) return;
        scheduled = true;
        window.requestAnimationFrame(() => {
            scheduled = false;
            scanVisibleDetailPages();
        });
    }

    const observer = new MutationObserver(records => {
        const onlySelf = records.every(rec => {
            const target = rec.target instanceof Element ? rec.target : rec.target?.parentElement;
            return target && target.closest('.selectMirrorSourceContainer');
        });
        if (onlySelf) return;
        scheduleScan();
    });
    if (document.documentElement) {
        observer.observe(document.documentElement, {
            childList: true,
            subtree: true,
            attributes: true,
            attributeFilter: ['class']
        });
    }

    window.addEventListener('hashchange', () => {
        itemCache.clear();
        scheduleScan();
    });
    document.addEventListener('viewshow', scheduleScan);
    scheduleScan();
})();
