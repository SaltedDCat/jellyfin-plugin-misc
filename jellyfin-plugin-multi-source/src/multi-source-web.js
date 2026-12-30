(() => {
    'use strict';

    if (window.__saltedDCatMultiSourceLoaded) return;
    window.__saltedDCatMultiSourceLoaded = true;

    const STORAGE_KEY = 'salteddcat.multisource.preferredKey';
    const CACHE_TTL_MS = 10000;
    const PLAYBACK_INFO_RE = /\/Items\/([0-9a-fA-F]{32}|[0-9a-fA-F-]{36})\/PlaybackInfo(?:\?|$)/i;
    const SESSION_PLAYING_RE = /\/Sessions\/Playing(?:\/Progress)?(?:\?|$)/i;
    const TICKS_PER_SECOND = 10000000;
    const TICKS_PER_MS = 10000;
    const OSD_STYLE_ID = 'ms-osd-styles';

    /** @type {Map<string, { id: string, key: string }>} */
    const selectedByVersion = new Map();
    /** @type {Map<string, { data: any, ts: number }>} */
    const itemCache = new Map();
    /** @type {WeakMap<HTMLSelectElement, { controller: AbortController | null, itemId: string | null, loadedItemId: string | null, data: any }>} */
    const pageState = new WeakMap();
    /** @type {WeakMap<Element, { controller: AbortController | null, itemId: string | null, loadedItemId: string | null, data: any }>} */
    const osdState = new WeakMap();
    /** @type {WeakSet<Element>} */
    const boundVersionSelects = new WeakSet();

    const nowPlaying = {
        itemId: '',
        versionId: '',
        mediaSourceId: '',
        positionTicks: 0,
        updatedAtMs: 0,
        audioStreamIndex: null,
        subtitleStreamIndex: null
    };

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

    function getJsonPropCI(obj, name) {
        const lower = name.toLowerCase();
        for (const k of Object.keys(obj)) {
            if (k.toLowerCase() === lower) return obj[k];
        }
        return undefined;
    }

    function extractBodyMediaSourceId(body) {
        if (typeof body !== 'string' || !body.trim().startsWith('{')) return '';
        try {
            const parsed = JSON.parse(body);
            if (!parsed || typeof parsed !== 'object') return '';
            const val = getJsonPropCI(parsed, 'mediasourceid');
            return typeof val === 'string' ? val : '';
        } catch {
            // Ignore invalid JSON.
        }
        return '';
    }

    function captureSessionPlaying(rawUrl, body) {
        if (typeof rawUrl !== 'string' || !SESSION_PLAYING_RE.test(rawUrl)) return;
        if (typeof body !== 'string' || !body.trim().startsWith('{')) return;
        try {
            const parsed = JSON.parse(body);
            if (!parsed || typeof parsed !== 'object') return;

            const rawItemId = getJsonPropCI(parsed, 'ItemId');
            if (typeof rawItemId === 'string' && rawItemId) {
                const nextItemId = normalizeId(rawItemId);
                if (nextItemId !== nowPlaying.itemId) {
                    nowPlaying.itemId = nextItemId;
                    nowPlaying.versionId = '';
                    nowPlaying.mediaSourceId = '';
                    nowPlaying.positionTicks = 0;
                    nowPlaying.audioStreamIndex = null;
                    nowPlaying.subtitleStreamIndex = null;
                }
            }

            const rawMsId = getJsonPropCI(parsed, 'MediaSourceId');
            if (typeof rawMsId === 'string' && rawMsId) {
                nowPlaying.mediaSourceId = normalizeId(rawMsId);
            }

            const rawPos = getJsonPropCI(parsed, 'PositionTicks');
            if (typeof rawPos === 'number' && Number.isFinite(rawPos) && rawPos >= 0) {
                nowPlaying.positionTicks = Math.floor(rawPos);
                nowPlaying.updatedAtMs = Date.now();
            }

            const rawAudio = getJsonPropCI(parsed, 'AudioStreamIndex');
            if (Number.isInteger(rawAudio)) {
                nowPlaying.audioStreamIndex = rawAudio;
            }

            const rawSub = getJsonPropCI(parsed, 'SubtitleStreamIndex');
            if (Number.isInteger(rawSub)) {
                nowPlaying.subtitleStreamIndex = rawSub;
            }
        } catch {
            // Ignore invalid JSON.
        }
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

        if (routeItemId !== nowPlaying.itemId) {
            nowPlaying.positionTicks = 0;
            nowPlaying.updatedAtMs = 0;
            nowPlaying.audioStreamIndex = null;
            nowPlaying.subtitleStreamIndex = null;
        }
        nowPlaying.itemId = routeItemId;
        nowPlaying.versionId = versionId;

        const explicit = selectedByVersion.get(versionId);
        if (explicit && explicit.id) {
            url.searchParams.set('_msId', explicit.id);
            nowPlaying.mediaSourceId = explicit.id !== 'primary' ? normalizeId(explicit.id) : versionId;
        } else {
            nowPlaying.mediaSourceId = versionId;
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
        if (typeof this.__msUrl === 'string') {
            if (SESSION_PLAYING_RE.test(this.__msUrl)) {
                captureSessionPlaying(this.__msUrl, body);
            }
            if (PLAYBACK_INFO_RE.test(this.__msUrl)) {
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
                const body = init && typeof init.body === 'string' ? init.body : undefined;
                if (SESSION_PLAYING_RE.test(rawUrl)) {
                    captureSessionPlaying(rawUrl, body);
                }
                if (PLAYBACK_INFO_RE.test(rawUrl)) {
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
            delete mirrorSelect.dataset.msSig;
            mirrorContainer.classList.add('hide');
            return;
        }

        if (mirrorSelect.getAttribute('aria-expanded') === 'true') {
            return;
        }

        rememberWebSelection = data.RememberWebSelection !== false;

        const currentVersionId = normalizeId(versionSelect?.value || data.ItemId || getCurrentItemIdFromUrl() || '');
        const options = data.Versions[currentVersionId];

        if (!Array.isArray(options) || options.length < 2) {
            delete mirrorSelect.dataset.msSig;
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

        const sig = `${currentVersionId}|${options.map(o => `${o.Id}:${o.Key || ''}:${o.Label || ''}`).join(',')}`;
        if (mirrorSelect.dataset.msSig !== sig || mirrorSelect.options.length !== options.length) {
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
            mirrorSelect.dataset.msSig = sig;
            mirrorSelect.value = targetId;
            syncDisplayValue(mirrorContainer, mirrorSelect);
        } else if (mirrorSelect.value !== targetId) {
            mirrorSelect.value = targetId;
            syncDisplayValue(mirrorContainer, mirrorSelect);
        }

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

    function ensureOsdStyles() {
        if (document.getElementById(OSD_STYLE_ID)) return;
        const style = document.createElement('style');
        style.id = OSD_STYLE_ID;
        style.textContent =
            '.msOsdSourceSection{' +
            'border-top:1px solid var(--md-sys-color-outline-variant,#41464e);' +
            'margin-top:8px;' +
            'padding-top:8px;' +
            'display:flex;' +
            'flex-direction:column;' +
            'min-height:0;' +
            'flex-shrink:0;' +
            '}' +
            '.msOsdSourceSection .msOsdSourceHeading{' +
            'display:flex !important;' +
            'align-items:center;' +
            'gap:6px;' +
            'flex-shrink:0;' +
            'margin:0 0 8px;' +
            'padding:0 8px;' +
            'font-size:1em;' +
            'font-weight:500;' +
            '}' +
            '.msOsdSourceSection .msOsdSourceList{' +
            'max-height:160px;' +
            'overflow-y:auto;' +
            '}';
        (document.head || document.documentElement).appendChild(style);
    }

    function getCurrentPlaybackTicks() {
        const video = document.querySelector('video.htmlvideoplayer, .videoPlayerContainer video, video');
        if (video && Number.isFinite(video.currentTime) && video.currentTime > 0) {
            const videoTicks = Math.floor(video.currentTime * TICKS_PER_SECOND);
            const ageMs = nowPlaying.updatedAtMs > 0 ? (Date.now() - nowPlaying.updatedAtMs) : Infinity;
            if (ageMs < 15000 && nowPlaying.positionTicks > 0 && Math.abs(nowPlaying.positionTicks - videoTicks) > 10 * TICKS_PER_SECOND) {
                return nowPlaying.positionTicks + (video.paused ? 0 : Math.floor(ageMs * TICKS_PER_MS));
            }
            return videoTicks;
        }
        return nowPlaying.positionTicks || 0;
    }

    function switchOsdPlaybackSource(itemId, activeVersionId, startPositionTicks) {
        const handlers = window.ApiClient?._sdk?.webSocket?.subscriptions?.get('Play');
        if (Array.isArray(handlers) && handlers.length > 0) {
            const data = {
                ItemIds: [itemId],
                PlayCommand: 'PlayNow',
                MediaSourceId: activeVersionId,
                StartPositionTicks: startPositionTicks
            };
            if (Number.isInteger(nowPlaying.audioStreamIndex)) {
                data.AudioStreamIndex = nowPlaying.audioStreamIndex;
            }
            if (Number.isInteger(nowPlaying.subtitleStreamIndex)) {
                data.SubtitleStreamIndex = nowPlaying.subtitleStreamIndex;
            }
            handlers[0]({ MessageType: 'Play', Data: data });
        }
    }

    function resolveActiveOsdVersionAndSource(data) {
        const versions = data?.Versions;
        if (!versions || typeof versions !== 'object') {
            return { activeVersionId: '', activeSourceId: '' };
        }

        const versionKeys = Object.keys(versions);
        if (versionKeys.length === 0) {
            return { activeVersionId: '', activeSourceId: '' };
        }

        const playingMsId = normalizeId(nowPlaying.mediaSourceId);
        if (playingMsId) {
            for (const vid of versionKeys) {
                const list = versions[vid];
                if (!Array.isArray(list)) continue;
                const match = list.find(o => o.Id !== 'primary' && normalizeId(o.Id) === playingMsId);
                if (match) {
                    return { activeVersionId: vid, activeSourceId: match.Id };
                }
            }
            if (versions[playingMsId]) {
                return { activeVersionId: playingMsId, activeSourceId: 'primary' };
            }
        }

        const fallbackVersionId = (nowPlaying.versionId && versions[nowPlaying.versionId])
            ? nowPlaying.versionId
            : (data.ItemId && versions[data.ItemId] ? data.ItemId : versionKeys[0]);
        const options = versions[fallbackVersionId];
        if (!Array.isArray(options) || options.length === 0) {
            return { activeVersionId: fallbackVersionId, activeSourceId: '' };
        }

        const explicit = selectedByVersion.get(fallbackVersionId);
        if (explicit && options.some(o => o.Id === explicit.id)) {
            return { activeVersionId: fallbackVersionId, activeSourceId: explicit.id };
        }
        const serverDefaultId = data.DefaultSourceIds && data.DefaultSourceIds[fallbackVersionId];
        if (serverDefaultId && options.some(o => o.Id === serverDefaultId)) {
            return { activeVersionId: fallbackVersionId, activeSourceId: serverDefaultId };
        }
        return { activeVersionId: fallbackVersionId, activeSourceId: options[0].Id };
    }

    function renderOsdSources(panel, versionColumn, itemId, data) {
        if (!data || !data.Versions) {
            versionColumn.querySelector('.msOsdSourceSection')?.remove();
            return;
        }

        rememberWebSelection = data.RememberWebSelection !== false;

        const { activeVersionId, activeSourceId } = resolveActiveOsdVersionAndSource(data);

        // Highlight the matching native version button when a virtual mirror source is playing.
        const versionButtons = versionColumn.querySelectorAll('.playbackOptionsChoice[data-group="version"]');
        const hasPressedVersion = Array.from(versionButtons).some(btn => btn.getAttribute('aria-pressed') === 'true');
        if (!hasPressedVersion && activeVersionId) {
            for (const btn of versionButtons) {
                if (normalizeId(btn.dataset.value) === activeVersionId) {
                    btn.setAttribute('aria-pressed', 'true');
                    break;
                }
            }
        }

        const options = activeVersionId ? data.Versions[activeVersionId] : null;
        if (!Array.isArray(options) || options.length < 2) {
            versionColumn.querySelector('.msOsdSourceSection')?.remove();
            return;
        }

        ensureOsdStyles();

        const sig = `${activeVersionId}|${activeSourceId}|${options.map(o => `${o.Id}:${o.Label}`).join(',')}`;
        let section = versionColumn.querySelector('.msOsdSourceSection');
        if (section && section.dataset.msSig === sig) {
            return;
        }

        if (!section) {
            section = document.createElement('div');
            section.className = 'msOsdSourceSection';

            const heading = document.createElement('h3');
            heading.className = 'playbackOptionsGroupLabel msOsdSourceHeading';
            heading.innerHTML = '<span class="material-icons cloud_queue" aria-hidden="true"></span><span>播放源</span>';

            const list = document.createElement('div');
            list.className = 'playbackOptionsList msOsdSourceList';

            section.append(heading, list);
            versionColumn.append(section);
        }

        const listEl = section.querySelector('.msOsdSourceList');
        if (!listEl) return;

        const fragment = document.createDocumentFragment();
        for (const opt of options) {
            const btn = document.createElement('button');
            btn.type = 'button';
            btn.className = 'playbackOptionsChoice msOsdSourceChoice';
            btn.dataset.msVersionId = activeVersionId;
            btn.dataset.msSourceId = opt.Id;
            btn.dataset.msSourceKey = opt.Key || '';
            btn.setAttribute('aria-pressed', opt.Id === activeSourceId ? 'true' : 'false');

            const labelEl = document.createElement('span');
            labelEl.className = 'playbackOptionsChoiceLabel';
            labelEl.textContent = opt.Label || opt.Key || opt.Id;

            const checkEl = document.createElement('span');
            checkEl.className = 'playbackOptionsChoiceCheck material-icons check';
            checkEl.setAttribute('aria-hidden', 'true');

            btn.append(labelEl, checkEl);
            btn.addEventListener('click', event => {
                event.preventDefault();
                event.stopPropagation();

                if (opt.Id === activeSourceId) {
                    panel.querySelector('.playbackOptionsClose')?.click();
                    return;
                }

                selectedByVersion.set(activeVersionId, { id: opt.Id, key: opt.Key || '' });
                setRememberedKey(opt.Key || '');

                const startPositionTicks = getCurrentPlaybackTicks();
                switchOsdPlaybackSource(itemId || activeVersionId, activeVersionId, startPositionTicks);
                panel.querySelector('.playbackOptionsClose')?.click();
            });

            fragment.appendChild(btn);
        }

        listEl.replaceChildren(fragment);
        section.dataset.msSig = sig;
    }

    function syncOsdPanel(panel) {
        if (!panel || panel.classList.contains('hide')) return;
        const versionColumn = panel.querySelector('section.playbackOptionsColumn[data-group="version"]');
        if (!versionColumn) return;

        const fallbackBtn = versionColumn.querySelector('.playbackOptionsChoice[data-group="version"][data-value]');
        const itemId = nowPlaying.itemId || normalizeId(fallbackBtn?.dataset.value || '');
        if (!itemId) {
            versionColumn.querySelector('.msOsdSourceSection')?.remove();
            return;
        }

        let st = osdState.get(panel);
        if (!st) {
            st = { controller: null, itemId: null, loadedItemId: null, data: null };
            osdState.set(panel, st);
        }

        if (st.loadedItemId === itemId) {
            renderOsdSources(panel, versionColumn, itemId, st.data);
            return;
        }

        if (st.itemId === itemId && st.controller) {
            return;
        }

        st.controller?.abort();
        const controller = new AbortController();
        st.controller = controller;
        st.itemId = itemId;
        st.loadedItemId = null;
        st.data = null;

        fetchItemSources(itemId, controller.signal)
            .then(data => {
                if (controller.signal.aborted || st.itemId !== itemId) return;
                st.controller = null;
                st.loadedItemId = itemId;
                st.data = data;
                const currentVersionColumn = panel.querySelector('section.playbackOptionsColumn[data-group="version"]');
                if (currentVersionColumn && !panel.classList.contains('hide')) {
                    renderOsdSources(panel, currentVersionColumn, itemId, data);
                }
            })
            .catch(() => {
                if (st.controller === controller) {
                    st.controller = null;
                    st.loadedItemId = itemId;
                }
            });
    }

    function scanVisibleOsdPanels() {
        const panels = document.querySelectorAll('.playbackOptionsPanel:not(.hide)');
        for (const panel of panels) {
            syncOsdPanel(panel);
        }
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
            scanVisibleOsdPanels();
        });
    }

    const observer = new MutationObserver(records => {
        const onlySelf = records.every(rec => {
            const target = rec.target instanceof Element ? rec.target : rec.target?.parentElement;
            return target && (target.closest('.selectMirrorSourceContainer') || target.closest('.msOsdSourceSection'));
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
