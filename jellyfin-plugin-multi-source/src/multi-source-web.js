/*! @multi-source-web-version: 0.1.0.20 */
(() => {
    'use strict';

    if (window.__saltedDCatMultiSourceLoaded) return;
    window.__saltedDCatMultiSourceLoaded = true;
    window.__saltedDCatMultiSourceWebVersion = "0.1.0.20";

    const STORAGE_KEY = 'salteddcat.multisource.preferredKey';
    const CACHE_TTL_MS = 10000;
    const PLAYBACK_INFO_RE = /\/Items\/([0-9a-fA-F]{32}|[0-9a-fA-F-]{36})\/PlaybackInfo(?:\?|$)/i;
    const SESSION_PLAYING_RE = /\/Sessions\/Playing(?:\/Progress)?(?:\?|$)/i;
    const TICKS_PER_SECOND = 10000000;
    const TICKS_PER_MS = 10000;
    const OSD_STYLE_ID = 'ms-osd-styles';
    const WEB_ASSET_VERSION = "0.1.0.20";
    const OSD_STYLES = ".playbackOptionsPanel .msOsdHiddenVersion{display:none !important}.playbackOptionsPanel .msOsdVersionHasMenu{position:relative}.playbackOptionsPanel .msOsdVersionMenuBadge{display:inline-flex;align-items:center;gap:2px;margin-top:4px;font-size:0.78em;color:var(--md-sys-color-primary,#70d2ff);opacity:0.92;line-height:1.2}.playbackOptionsPanel .msOsdVersionMenuBadge .material-icons{font-size:1.15em}.playbackOptionsPanel .playbackOptionsChoice[aria-pressed=\"true\"] .msOsdVersionMenuBadge{color:var(--md-sys-color-on-primary,#002b3d)}@keyframes msOsdSlideIn{from{opacity:0;transform:translateX(24px)}to{opacity:1;transform:translateX(0)}}@keyframes msOsdSlideOut{from{opacity:1;transform:translateX(0)}to{opacity:0;transform:translateX(24px)}}@keyframes msOsdFadeIn{from{opacity:0}to{opacity:1}}.playbackOptionsPanel .playbackOptionsColumn.msOsdVersionColHost{position:relative;overflow:hidden}.playbackOptionsPanel .msOsdSingleVersionView{display:flex;flex-direction:column;gap:8px;min-width:0;animation:msOsdFadeIn 160ms ease}.playbackOptionsPanel .msOsdVersionHeader{box-sizing:border-box;padding:8px 10px;border:1px solid var(--md-sys-color-outline-variant,#41464e);border-radius:10px;background:var(--md-sys-color-surface-container,rgba(255,255,255,0.05));color:var(--md-sys-color-on-surface,inherit);font-size:0.9em;line-height:1.35;overflow-wrap:anywhere}.playbackOptionsPanel .msOsdVersionHeaderMeta{display:flex;align-items:center;gap:6px;margin-bottom:4px;font-size:0.85em;font-weight:500;color:var(--md-sys-color-on-surface-variant,#b5c0cc)}.playbackOptionsPanel .msOsdVersionHeaderMeta .material-icons{font-size:1.15em;color:var(--md-sys-color-primary,#70d2ff)}.playbackOptionsPanel .msOsdSourceList{display:flex;flex-direction:column;gap:2px;min-width:0}.playbackOptionsPanel .msOsdSourceChoice{display:flex;align-items:center;justify-content:space-between;gap:8px;box-sizing:border-box;width:100%;min-height:44px;margin:0;padding:10px 10px;border:0;border-radius:8px;color:var(--md-sys-color-on-surface,inherit);background:transparent;font:inherit;font-size:0.95em;text-align:start;overflow-wrap:anywhere;cursor:pointer;touch-action:manipulation;-webkit-tap-highlight-color:transparent;transition:background-color 140ms ease,color 140ms ease,transform 100ms ease}.playbackOptionsPanel .msOsdSourceChoice:active{transform:scale(0.985)}.playbackOptionsPanel .msOsdSourceChoiceLabel{flex:1;min-width:0}.playbackOptionsPanel .msOsdSourceChoiceCheck{flex-shrink:0;font-size:1.15em;visibility:hidden}.playbackOptionsPanel .msOsdSourceChoice[aria-pressed=\"true\"]{color:var(--md-sys-color-on-primary,#002b3d);background:var(--md-sys-color-primary,#70d2ff);font-weight:600}.playbackOptionsPanel .msOsdSourceChoice[aria-pressed=\"true\"] .msOsdSourceChoiceCheck{visibility:visible}.playbackOptionsPanel .msOsdSourceChoice[aria-pressed=\"false\"]:hover,.playbackOptionsPanel .msOsdSourceChoice[aria-pressed=\"false\"]:active{background:var(--md-sys-color-surface-container-highest,rgba(255,255,255,0.1))}.playbackOptionsPanel .msOsdSourceChoice:focus-visible{outline:2px solid var(--md-sys-color-primary,#70d2ff);outline-offset:-2px}.playbackOptionsPanel .msOsdSubmenuOverlay{position:absolute;inset:0;z-index:10;display:flex;flex-direction:column;min-height:0;background:var(--md-sys-color-surface-container-high,#1d2229);color:var(--md-sys-color-on-surface,#f0f3f7);box-sizing:border-box;animation:msOsdSlideIn 200ms cubic-bezier(0.2,0,0,1)}.playbackOptionsPanel .msOsdSubmenuOverlay.msOsdSubmenuClosing{animation:msOsdSlideOut 150ms cubic-bezier(0.4,0,1,1) forwards;pointer-events:none}.playbackOptionsPanel .msOsdSubmenuHeader{appearance:none;border:0;border-bottom:1px solid var(--md-sys-color-outline-variant,#41464e);margin:0;width:100%;box-sizing:border-box;display:flex;flex-direction:column;align-items:stretch;gap:4px;flex-shrink:0;padding:8px 10px;background:transparent;color:inherit;font:inherit;text-align:start;cursor:pointer;touch-action:manipulation;-webkit-tap-highlight-color:transparent;transition:background-color 140ms ease}.playbackOptionsPanel .msOsdSubmenuHeader:hover,.playbackOptionsPanel .msOsdSubmenuHeader:active{background:var(--md-sys-color-surface-container-highest,rgba(255,255,255,0.1))}.playbackOptionsPanel .msOsdSubmenuHeader:focus-visible{outline:2px solid var(--md-sys-color-primary,#70d2ff);outline-offset:-2px}.playbackOptionsPanel .msOsdSubmenuTitle{display:flex;align-items:center;gap:6px;font-size:0.9em;font-weight:600;line-height:1.25}.playbackOptionsPanel .msOsdSubmenuTitle .material-icons{font-size:1.2em;flex-shrink:0;color:var(--md-sys-color-on-surface,inherit)}.playbackOptionsPanel .msOsdSubmenuVersionInfo{display:block;font-size:0.8em;color:var(--md-sys-color-on-surface-variant,#b5c0cc);overflow-wrap:anywhere;line-height:1.25}.playbackOptionsPanel .msOsdSubmenuList{flex:1 1 auto;min-height:0;overflow-y:auto;overscroll-behavior:contain;scrollbar-width:thin;padding:6px 6px 10px;display:flex;flex-direction:column;gap:2px}.playbackOptionsPanel-compact .msOsdSourceChoice{min-height:48px;padding:12px 12px}.playbackOptionsPanel-compact .msOsdSubmenuHeader{gap:6px;padding:10px 12px}.playbackOptionsPanel-compact .msOsdSubmenuList{padding:8px 8px 12px;gap:4px}@media (max-height:520px){.playbackOptionsPanel .msOsdSubmenuHeader{padding:6px 10px}.playbackOptionsPanel .msOsdSubmenuList{padding:6px 6px 8px}.playbackOptionsPanel .msOsdSourceChoice{min-height:40px;padding:8px 10px}}@media (prefers-reduced-motion:reduce){.playbackOptionsPanel .msOsdSubmenuOverlay,.playbackOptionsPanel .msOsdSubmenuOverlay.msOsdSubmenuClosing,.playbackOptionsPanel .msOsdSingleVersionView{animation:none !important}.playbackOptionsPanel .msOsdSourceChoice,.playbackOptionsPanel .msOsdSubmenuHeader{transition:none !important}}.trackSelections .selectMirrorSourceContainer .msSegmentedGroup{grid-area:1 / 3;flex:1 1 auto;display:flex;width:100%;min-width:0;box-sizing:border-box;overflow:hidden;border:1px solid var(--md-sys-color-outline,var(--md-sys-color-outline-variant,rgba(128,128,128,0.5)));border-radius:24px;background:var(--md-sys-color-surface-container,transparent)}.trackSelections .selectMirrorSourceContainer .msSegmentBtn{appearance:none;border:0;margin:0;background:transparent;color:var(--md-sys-color-on-surface,inherit);font:inherit;position:relative;display:inline-flex;flex:1 1 auto;align-items:center;justify-content:center;gap:6px;min-width:0;min-height:38px;padding:8px 12px;font-size:14px;font-weight:500;line-height:1.3;text-align:center;cursor:pointer;transition:background-color 160ms ease,color 160ms ease}[data-theme=\"material3\"] .trackSelections .selectMirrorSourceContainer .msSegmentBtn{min-height:46px}.trackSelections .selectMirrorSourceContainer .msSegmentBtn + .msSegmentBtn{border-inline-start:1px solid var(--md-sys-color-outline,var(--md-sys-color-outline-variant,rgba(128,128,128,0.5)))}.trackSelections .selectMirrorSourceContainer .msSegmentBtn[aria-checked=\"false\"]:hover{background:var(--md-sys-color-surface-container-highest,rgba(255,255,255,0.08))}.trackSelections .selectMirrorSourceContainer .msSegmentBtn[aria-checked=\"true\"]{background:var(--md-sys-color-secondary-container,var(--jf-palette-primary-main,#2d4654));color:var(--md-sys-color-on-secondary-container,var(--jf-palette-primary-contrastText,#fff));font-weight:600}.trackSelections .selectMirrorSourceContainer .msSegmentBtn:focus-visible{outline:2px solid var(--md-sys-color-primary,currentColor);outline-offset:-2px;z-index:1}.trackSelections .selectMirrorSourceContainer .msSegmentCheck{display:none;flex:none;font-size:18px}.trackSelections .selectMirrorSourceContainer .msSegmentBtn[aria-checked=\"true\"] .msSegmentCheck{display:inline-flex}.trackSelections .selectMirrorSourceContainer .msSegmentLabel{min-width:0;white-space:nowrap;overflow:hidden;text-overflow:ellipsis;font-size:var(--ms-label-size,inherit)}@media (max-width:35em){.trackSelections .selectMirrorSourceContainer .msSegmentBtn{padding:8px 8px;gap:4px;font-size:13px}.trackSelections .selectMirrorSourceContainer .msSegmentCheck{font-size:16px}}";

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
    let lastWebSourcePref = '';

    function isZh() {
        const lang = (
            (window.globalize && typeof window.globalize.getCurrentLocale === 'function' && window.globalize.getCurrentLocale())
            || document.documentElement.lang
            || navigator.language
            || ''
        ).toLowerCase();
        return lang === 'zh' || lang.startsWith('zh-') || lang.startsWith('zh_');
    }

    function normalizeId(raw) {
        return raw ? String(raw).replace(/-/g, '').toLowerCase() : '';
    }

    function getCurrentUserId() {
        const apiClient = window.ApiClient;
        if (!apiClient) return '';
        try {
            if (typeof apiClient.getCurrentUserId === 'function') {
                const uid = apiClient.getCurrentUserId();
                if (uid) return String(uid);
            }
        } catch {
            // Ignore ApiClient errors.
        }
        return String(apiClient._serverInfo?.UserId || apiClient._currentUser?.Id || '');
    }

    function getWebSourcePreference() {
        try {
            if (window.NativeShell?.shouldAutoPreferStrmVideoVersion?.()) {
                return 'strm';
            }
        } catch {
            // Ignore NativeShell errors.
        }
        try {
            const userId = getCurrentUserId();
            const key = userId ? `${userId}-preferredVideoVersion` : 'preferredVideoVersion';
            return window.localStorage.getItem(key) === 'strm' ? 'strm' : 'local';
        } catch {
            return 'local';
        }
    }

    function syncWebSourcePreference() {
        const pref = getWebSourcePreference();
        if (lastWebSourcePref && lastWebSourcePref !== pref) {
            selectedByVersion.clear();
        }
        lastWebSourcePref = pref;
        return pref;
    }

    function resolvePreferredOption(options, versionId, data) {
        if (!Array.isArray(options) || options.length === 0) return null;
        const webPref = syncWebSourcePreference();

        const existingSelection = versionId ? selectedByVersion.get(versionId) : null;
        if (existingSelection) {
            const matched = options.find(o => o.Id === existingSelection.id);
            if (matched) return matched;
        }

        if (webPref === 'strm') {
            const firstRemote = options.find(o => o.IsRemote);
            if (firstRemote) return firstRemote;
        } else {
            const firstLocal = options.find(o => !o.IsRemote);
            if (firstLocal) return firstLocal;
        }

        const rememberedKey = getRememberedKey();
        if (rememberedKey) {
            const byKey = options.find(o => (o.Key || '').toLowerCase() === rememberedKey);
            if (byKey) return byKey;
        }

        const serverDefaultId = data?.DefaultSourceIds && versionId ? data.DefaultSourceIds[versionId] : '';
        if (serverDefaultId) {
            const byDefault = options.find(o => o.Id === serverDefaultId);
            if (byDefault) return byDefault;
        }

        return options[0];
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

        const webPref = syncWebSourcePreference();

        const explicit = selectedByVersion.get(versionId);
        if (explicit && explicit.id) {
            url.searchParams.set('_msId', explicit.id);
            nowPlaying.mediaSourceId = explicit.id !== 'primary' ? normalizeId(explicit.id) : versionId;
        } else {
            const cached = itemCache.get(routeItemId);
            const cachedOptions = (cached && (Date.now() - cached.ts) < CACHE_TTL_MS)
                ? cached.data?.Versions?.[versionId]
                : null;
            if (Array.isArray(cachedOptions) && cachedOptions.length >= 2) {
                const chosen = resolvePreferredOption(cachedOptions, versionId, cached.data);
                if (chosen && chosen.Id) {
                    url.searchParams.set('_msId', chosen.Id);
                    nowPlaying.mediaSourceId = chosen.Id !== 'primary' ? normalizeId(chosen.Id) : versionId;
                    if (/^https?:\/\//i.test(rawUrl)) {
                        return url.toString();
                    }
                    return url.pathname + url.search + url.hash;
                }
            }
            // Do not blindly send a stale rememberedKey that may contradict webPref.
            nowPlaying.mediaSourceId = versionId;
            return rawUrl;
        }

        // Preserve relative URL shape when original URL was relative.
        if (/^https?:\/\//i.test(rawUrl)) {
            return url.toString();
        }
        return url.pathname + url.search + url.hash;
    }

    async function resolvePlaybackInfoUrlAsync(rawUrl, body, rawItemId) {
        const base = window.location.origin;
        let url;
        try {
            url = new URL(rawUrl, base);
        } catch {
            return rawUrl;
        }
        if (url.searchParams.has('_msId') || url.searchParams.has('_msKey')) {
            return rawUrl;
        }
        const queryMsId = url.searchParams.get('MediaSourceId') || url.searchParams.get('mediaSourceId') || '';
        const bodyMsId = extractBodyMediaSourceId(body);
        const routeItemId = normalizeId(rawItemId);
        const versionId = normalizeId(queryMsId || bodyMsId) || routeItemId;

        const data = await fetchItemSources(rawItemId);
        const effectiveVersionId = data?.Versions?.[versionId]
            ? versionId
            : (data?.ItemId && data?.Versions?.[data.ItemId] ? data.ItemId : versionId);
        const options = data?.Versions?.[effectiveVersionId];
        if (!Array.isArray(options) || options.length < 2) {
            return rawUrl;
        }

        const chosen = resolvePreferredOption(options, effectiveVersionId, data);
        if (!chosen || !chosen.Id) {
            return rawUrl;
        }

        url.searchParams.set('_msId', chosen.Id);
        nowPlaying.mediaSourceId = chosen.Id !== 'primary' ? normalizeId(chosen.Id) : effectiveVersionId;
        if (/^https?:\/\//i.test(rawUrl)) {
            return url.toString();
        }
        return url.pathname + url.search + url.hash;
    }

    // Install PlaybackInfo interceptors immediately before Jellyfin Web runs playback requests.
    const originalXhrOpen = XMLHttpRequest.prototype.open;
    const originalXhrSetRequestHeader = XMLHttpRequest.prototype.setRequestHeader;
    const originalXhrSend = XMLHttpRequest.prototype.send;
    const originalXhrAbort = XMLHttpRequest.prototype.abort;

    function reopenXhrWithUrl(xhr, nextUrl, savedHeaders) {
        const args = [xhr.__msMethod, nextUrl, xhr.__msAsync !== false];
        if (xhr.__msUser !== undefined) args.push(xhr.__msUser);
        if (xhr.__msPassword !== undefined) args.push(xhr.__msPassword);
        originalXhrOpen.apply(xhr, args);
        xhr.__msUrl = nextUrl;
        for (const [name, value] of savedHeaders) {
            originalXhrSetRequestHeader.call(xhr, name, value);
        }
    }

    XMLHttpRequest.prototype.open = function (method, url, async, user, password) {
        this.__msMethod = method;
        this.__msUrl = typeof url === 'string' ? url : (url && url.toString ? url.toString() : url);
        this.__msAsync = async;
        this.__msUser = user;
        this.__msPassword = password;
        this.__msHeaders = [];
        this.__msAborted = false;
        return originalXhrOpen.apply(this, arguments);
    };

    XMLHttpRequest.prototype.setRequestHeader = function (name, value) {
        if (Array.isArray(this.__msHeaders)) {
            this.__msHeaders.push([name, value]);
        }
        return originalXhrSetRequestHeader.apply(this, arguments);
    };

    XMLHttpRequest.prototype.abort = function () {
        this.__msAborted = true;
        return originalXhrAbort.apply(this, arguments);
    };

    XMLHttpRequest.prototype.send = function (body) {
        const xhr = this;
        const sendArgs = arguments;
        if (typeof xhr.__msUrl === 'string') {
            if (SESSION_PLAYING_RE.test(xhr.__msUrl)) {
                captureSessionPlaying(xhr.__msUrl, body);
            }
            const match = xhr.__msUrl.match(PLAYBACK_INFO_RE);
            if (match) {
                const origUrl = xhr.__msUrl;
                const savedHeaders = Array.isArray(xhr.__msHeaders) ? xhr.__msHeaders.slice() : [];
                const rewritten = rewritePlaybackInfoUrl(origUrl, body);
                if (rewritten !== origUrl) {
                    reopenXhrWithUrl(xhr, rewritten, savedHeaders);
                } else if (xhr.__msAsync !== false) {
                    resolvePlaybackInfoUrlAsync(origUrl, body, match[1])
                        .then(asyncRewritten => {
                            if (xhr.__msAborted) return;
                            if (asyncRewritten && asyncRewritten !== origUrl) {
                                reopenXhrWithUrl(xhr, asyncRewritten, savedHeaders);
                            }
                            originalXhrSend.apply(xhr, sendArgs);
                        })
                        .catch(() => {
                            if (!xhr.__msAborted) {
                                originalXhrSend.apply(xhr, sendArgs);
                            }
                        });
                    return;
                }
            }
        }
        return originalXhrSend.apply(xhr, sendArgs);
    };

    const originalFetch = typeof window.fetch === 'function' ? window.fetch : null;
    if (originalFetch) {
        window.fetch = function (input, init) {
            const self = this;
            const origArgs = arguments;
            try {
                const rawUrl = typeof input === 'string'
                    ? input
                    : (input instanceof Request ? input.url : String(input));
                const body = init && typeof init.body === 'string' ? init.body : undefined;
                if (SESSION_PLAYING_RE.test(rawUrl)) {
                    captureSessionPlaying(rawUrl, body);
                }
                const match = rawUrl.match(PLAYBACK_INFO_RE);
                if (match) {
                    const rewritten = rewritePlaybackInfoUrl(rawUrl, body);
                    if (rewritten !== rawUrl) {
                        if (typeof input === 'string') {
                            return originalFetch.call(self, rewritten, init);
                        }
                        if (input instanceof Request) {
                            const req = new Request(rewritten, input);
                            return originalFetch.call(self, req, init);
                        }
                    } else {
                        const rawItemId = match[1];
                        return resolvePlaybackInfoUrlAsync(rawUrl, body, rawItemId)
                            .then(asyncRewritten => {
                                if (asyncRewritten !== rawUrl) {
                                    if (typeof input === 'string') {
                                        return originalFetch.call(self, asyncRewritten, init);
                                    }
                                    if (input instanceof Request) {
                                        const req = new Request(asyncRewritten, input);
                                        return originalFetch.call(self, req, init);
                                    }
                                }
                                return originalFetch.apply(self, origArgs);
                            })
                            .catch(() => originalFetch.apply(self, origArgs));
                    }
                }
            } catch {
                // Fall back to original fetch on any unexpected error.
            }
            return originalFetch.apply(self, origArgs);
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

    function fitMirrorLabels(group) {
        const labels = Array.from(group.querySelectorAll('.msSegmentLabel'));
        if (!labels.length || !group.clientWidth) return;

        group.style.removeProperty('--ms-label-size');
        const defaultSize = parseFloat(getComputedStyle(labels[0]).fontSize);
        // Measure the space left after flex layout accounts for padding and the checkmark.
        let available = 0;
        let required = 0;
        for (const label of labels) {
            available += label.clientWidth;
            required += label.scrollWidth;
        }
        if (required > available) {
            const size = Math.max(10, Math.floor(defaultSize * available / required * 2) / 2);
            group.style.setProperty('--ms-label-size', size + 'px');
        }
    }

    function selectMirrorSegment(form, group, btn) {
        if (!btn) return;
        const buttons = group.querySelectorAll('.msSegmentBtn');
        for (const item of buttons) {
            const isSelected = item === btn;
            item.setAttribute('aria-checked', isSelected ? 'true' : 'false');
            item.tabIndex = isSelected ? 0 : -1;
        }
        const versionSelect = form.querySelector('.selectSource');
        const versionId = normalizeId(versionSelect?.value || getCurrentItemIdFromUrl() || '');
        fitMirrorLabels(group);
        const id = btn.dataset.msSourceId || '';
        const key = btn.dataset.msSourceKey || '';
        if (versionId && id) {
            selectedByVersion.set(versionId, { id, key });
            setRememberedKey(key);
        }
    }

    function ensureMirrorContainer(form, versionContainer) {
        ensureOsdStyles();

        let container = form.querySelector('.selectMirrorSourceContainer');
        if (container) return container;

        container = document.createElement('div');
        container.className = 'selectContainer selectMirrorSourceContainer hide trackSelectionFieldContainer flex-shrink-zero';
        const sourceLabel = isZh() ? '播放源' : 'Source';
        container.innerHTML =
            '<span class="material-icons detailTrackIcon cloud_queue" aria-hidden="true"></span>' +
            `<span class="selectLabel">${sourceLabel}</span>` +
            `<div class="msSegmentedGroup" role="radiogroup" aria-label="${sourceLabel}"></div>`;

        if (versionContainer && versionContainer.parentElement === form) {
            versionContainer.after(container);
        } else {
            form.prepend(container);
        }

        const group = container.querySelector('.msSegmentedGroup');
        if (group) {
            if (window.ResizeObserver) {
                new ResizeObserver(() => fitMirrorLabels(group)).observe(group);
            }
            group.addEventListener('click', event => {
                const btn = event.target instanceof Element ? event.target.closest('.msSegmentBtn') : null;
                if (btn && group.contains(btn)) {
                    selectMirrorSegment(form, group, btn);
                }
            });

            group.addEventListener('keydown', event => {
                const current = event.target instanceof Element ? event.target.closest('.msSegmentBtn') : null;
                if (!current || !group.contains(current)) return;

                const buttons = Array.from(group.querySelectorAll('.msSegmentBtn'));
                if (buttons.length === 0) return;

                const index = buttons.indexOf(current);
                let nextIndex = -1;
                if (event.key === 'ArrowLeft' || event.key === 'ArrowUp') {
                    nextIndex = (index - 1 + buttons.length) % buttons.length;
                } else if (event.key === 'ArrowRight' || event.key === 'ArrowDown') {
                    nextIndex = (index + 1) % buttons.length;
                } else if (event.key === 'Home') {
                    nextIndex = 0;
                } else if (event.key === 'End') {
                    nextIndex = buttons.length - 1;
                }

                if (nextIndex >= 0) {
                    event.preventDefault();
                    const nextBtn = buttons[nextIndex];
                    nextBtn.focus();
                    selectMirrorSegment(form, group, nextBtn);
                }
            });
        }

        return container;
    }

    function renderMirrorOptions(form, data) {
        const versionContainer = form.querySelector('.selectSourceContainer');
        const versionSelect = form.querySelector('.selectSource');

        if (!versionSelect || versionSelect.options.length === 0) {
            const existingContainer = form.querySelector('.selectMirrorSourceContainer');
            if (existingContainer) {
                const existingGroup = existingContainer.querySelector('.msSegmentedGroup');
                if (existingGroup) {
                    delete existingGroup.dataset.msSig;
                    existingGroup.replaceChildren();
                }
                existingContainer.classList.add('hide');
            }
            return;
        }

        const mirrorContainer = ensureMirrorContainer(form, versionContainer);
        const mirrorGroup = mirrorContainer.querySelector('.msSegmentedGroup');
        if (!mirrorGroup) return;

        if (!data || !data.Versions) {
            delete mirrorGroup.dataset.msSig;
            mirrorContainer.classList.add('hide');
            mirrorGroup.replaceChildren();
            return;
        }

        rememberWebSelection = data.RememberWebSelection !== false;

        const currentVersionId = normalizeId(versionSelect.value || '');
        const options = data.Versions[currentVersionId];

        if (!Array.isArray(options) || options.length < 2) {
            delete mirrorGroup.dataset.msSig;
            mirrorContainer.classList.add('hide');
            mirrorGroup.replaceChildren();
            return;
        }

        const chosen = resolvePreferredOption(options, currentVersionId, data) || options[0];
        const targetId = chosen.Id;

        const sig = `${currentVersionId}|${options.map(o => `${o.Id}:${o.Key || ''}:${o.Label || ''}`).join(',')}`;
        const existingButtons = mirrorGroup.querySelectorAll('.msSegmentBtn');
        if (mirrorGroup.dataset.msSig !== sig || existingButtons.length !== options.length) {
            const fragment = document.createDocumentFragment();
            for (const opt of options) {
                const labelText = opt.Label || opt.Key || opt.Id;
                const isSelected = opt.Id === targetId;

                const btn = document.createElement('button');
                btn.type = 'button';
                btn.className = 'msSegmentBtn';
                btn.setAttribute('role', 'radio');
                btn.dataset.msSourceId = opt.Id;
                btn.dataset.msSourceKey = opt.Key || '';
                btn.setAttribute('aria-checked', isSelected ? 'true' : 'false');
                btn.tabIndex = isSelected ? 0 : -1;
                btn.title = labelText;

                const checkEl = document.createElement('span');
                checkEl.className = 'material-icons check msSegmentCheck';
                checkEl.setAttribute('aria-hidden', 'true');

                const labelEl = document.createElement('span');
                labelEl.className = 'msSegmentLabel';
                labelEl.textContent = labelText;

                btn.append(checkEl, labelEl);
                fragment.appendChild(btn);
            }

            mirrorGroup.replaceChildren(fragment);
            mirrorGroup.dataset.msSig = sig;
        } else {
            for (const btn of existingButtons) {
                const isSelected = btn.dataset.msSourceId === targetId;
                btn.setAttribute('aria-checked', isSelected ? 'true' : 'false');
                btn.tabIndex = isSelected ? 0 : -1;
            }
        }

        const chosenOpt = options.find(o => o.Id === targetId) || chosen;
        selectedByVersion.set(currentVersionId, { id: chosenOpt.Id, key: chosenOpt.Key || '' });

        mirrorContainer.classList.remove('hide');
        // Ensure trackSelections form is visible even if Jellyfin hid it for a single-version item.
        form.classList.remove('hide');
        fitMirrorLabels(mirrorGroup);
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
            const fetchFn = originalFetch || window.fetch;
            const res = await fetchFn(url, { method: 'GET', headers, signal });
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
        // The detail controller only exposes track selections for playable videos.
        const form = page.querySelector('form.trackSelections:not(.hide)');
        const versionSelect = form?.querySelector('.selectSource');
        if (!form || !versionSelect) return;

        const itemId = getCurrentItemIdFromUrl();
        // During navigation the outgoing form can outlive its URL.
        if (!itemId || normalizeId(page.dataset.renderingItemId) !== normalizeId(itemId)) return;
        bindVersionSelect(form, versionSelect);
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

        // Only the detail selector may reuse versioned display data. Playback
        // resolution and the OSD still use the short-lived live source lookup.
        const load = () => fetchItemSources(itemId, controller.signal);
        const display = window.ApiClient?.readPageExtra;
        const request = display
            ? display('sources/' + normalizedItemId, 300000, load)
            : load();
        request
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
        style.dataset.version = WEB_ASSET_VERSION;
        style.textContent = OSD_STYLES;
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

        const chosen = resolvePreferredOption(options, fallbackVersionId, data) || options[0];
        return { activeVersionId: fallbackVersionId, activeSourceId: chosen.Id };
    }

    /** @type {WeakSet<Element>} */
    const boundOsdPanels = new WeakSet();

    function closeOsdSubmenu(panel, animate = false) {
        if (!panel) return;
        const overlay = panel.querySelector('.msOsdSubmenuOverlay');
        if (!overlay) {
            for (const host of panel.querySelectorAll('.msOsdVersionColHost')) {
                host.classList.remove('msOsdVersionColHost');
            }
            return;
        }
        const host = overlay.closest('.msOsdVersionColHost');
        const prefersReduced = Boolean(window.matchMedia?.('(prefers-reduced-motion: reduce)')?.matches);
        if (animate && !prefersReduced) {
            if (overlay.classList.contains('msOsdSubmenuClosing')) return;
            overlay.classList.add('msOsdSubmenuClosing');
            let removed = false;
            const finish = () => {
                if (removed) return;
                removed = true;
                overlay.remove();
                host?.classList.remove('msOsdVersionColHost');
            };
            overlay.addEventListener('animationend', finish, { once: true });
            window.setTimeout(finish, 180);
            return;
        }
        overlay.remove();
        host?.classList.remove('msOsdVersionColHost');
    }

    function clearOsdSourceRows(panel, versionColumn) {
        panel?.querySelector('.msOsdSourceSection')?.remove();
        closeOsdSubmenu(panel);
        if (versionColumn) {
            for (const el of versionColumn.querySelectorAll('.msOsdSourceRow, .msOsdSingleVersionView, .msOsdVersionMenuBadge')) {
                el.remove();
            }
            for (const hidden of versionColumn.querySelectorAll('.msOsdHiddenVersion')) {
                hidden.classList.remove('msOsdHiddenVersion');
            }
            for (const marked of versionColumn.querySelectorAll('.msOsdVersionHasMenu')) {
                marked.classList.remove('msOsdVersionHasMenu');
                delete marked.dataset.msHasSubmenu;
            }
            delete versionColumn.dataset.msOsdSig;
        }
    }

    function createOsdSourceChoiceButton(panel, itemId, vid, opt, isActive) {
        const labelText = opt.Label || opt.Key || opt.Id;
        const btn = document.createElement('button');
        btn.type = 'button';
        btn.className = 'msOsdSourceChoice';
        btn.dataset.msVersionId = vid;
        btn.dataset.msSourceId = opt.Id;
        btn.dataset.msSourceKey = opt.Key || '';
        btn.setAttribute('aria-pressed', isActive ? 'true' : 'false');
        btn.title = labelText;

        const labelEl = document.createElement('span');
        labelEl.className = 'msOsdSourceChoiceLabel';
        labelEl.textContent = labelText;

        const checkEl = document.createElement('span');
        checkEl.className = 'msOsdSourceChoiceCheck material-icons check';
        checkEl.setAttribute('aria-hidden', 'true');

        btn.append(labelEl, checkEl);
        btn.addEventListener('click', event => {
            event.preventDefault();
            event.stopPropagation();

            if (isActive) {
                closeOsdSubmenu(panel);
                panel.querySelector('.playbackOptionsClose')?.click();
                return;
            }

            selectedByVersion.set(vid, { id: opt.Id, key: opt.Key || '' });
            setRememberedKey(opt.Key || '');

            const startPositionTicks = getCurrentPlaybackTicks();
            closeOsdSubmenu(panel);
            switchOsdPlaybackSource(itemId || vid, vid, startPositionTicks);
            panel.querySelector('.playbackOptionsClose')?.click();
        });

        return btn;
    }

    function cloneVersionInfoNode(versionBtn) {
        const srcLabel = versionBtn.querySelector('.playbackOptionsChoiceLabel');
        if (srcLabel) {
            const clone = srcLabel.cloneNode(true);
            for (const badge of clone.querySelectorAll('.msOsdVersionMenuBadge')) {
                badge.remove();
            }
            return clone;
        }
        const span = document.createElement('span');
        span.textContent = versionBtn.textContent?.trim() || '';
        return span;
    }

    function openOsdSourceSubmenu(panel, versionColumn, versionBtn, itemId, vid, options, activeVersionId, activeSourceId) {
        ensureOsdStyles();
        closeOsdSubmenu(panel, false);

        const host = versionColumn || panel.querySelector('section.playbackOptionsColumn[data-group="version"]') || panel;
        host.classList.add('msOsdVersionColHost');

        const zh = isZh();
        const selectSourceText = zh ? '选择播放源' : 'Select Source';
        const overlay = document.createElement('div');
        overlay.className = 'msOsdSubmenuOverlay';
        overlay.setAttribute('role', 'dialog');
        overlay.setAttribute('aria-label', selectSourceText);

        const header = document.createElement('button');
        header.type = 'button';
        header.className = 'msOsdSubmenuHeader';
        header.setAttribute('aria-label', zh ? '返回版本列表' : 'Back to versions');
        header.addEventListener('click', event => {
            event.preventDefault();
            event.stopPropagation();
            closeOsdSubmenu(panel, true);
            versionBtn.focus();
        });

        const titleEl = document.createElement('span');
        titleEl.className = 'msOsdSubmenuTitle';
        titleEl.innerHTML = `<span class="material-icons arrow_back" aria-hidden="true"></span><span>${selectSourceText}</span>`;

        const versionInfo = document.createElement('span');
        versionInfo.className = 'msOsdSubmenuVersionInfo';
        versionInfo.appendChild(cloneVersionInfoNode(versionBtn));

        header.append(titleEl, versionInfo);

        const list = document.createElement('div');
        list.className = 'msOsdSubmenuList';

        const fragment = document.createDocumentFragment();
        let focusTarget = null;
        for (const opt of options) {
            const isActive = vid === activeVersionId && opt.Id === activeSourceId;
            const choiceBtn = createOsdSourceChoiceButton(panel, itemId, vid, opt, isActive);
            if (isActive && !focusTarget) focusTarget = choiceBtn;
            fragment.appendChild(choiceBtn);
        }
        list.appendChild(fragment);

        overlay.append(header, list);
        host.appendChild(overlay);

        (focusTarget || list.querySelector('.msOsdSourceChoice') || header)?.focus();
    }

    function bindOsdPanelInterceptor(panel) {
        if (boundOsdPanels.has(panel)) return;
        boundOsdPanels.add(panel);

        panel.addEventListener('click', event => {
            const target = event.target instanceof Element ? event.target : null;
            if (!target) return;
            const versionBtn = target.closest('.playbackOptionsChoice[data-group="version"][data-value]');
            if (!versionBtn || !panel.contains(versionBtn)) return;
            if (versionBtn.dataset.msHasSubmenu !== 'true') return;

            const st = osdState.get(panel);
            if (!st || !st.data || !st.data.Versions) return;

            const vid = normalizeId(versionBtn.dataset.value);
            const options = vid ? st.data.Versions[vid] : null;
            if (!Array.isArray(options) || options.length < 2) return;

            event.preventDefault();
            event.stopPropagation();
            event.stopImmediatePropagation();

            const versionColumn = versionBtn.closest('section.playbackOptionsColumn[data-group="version"]');
            const { activeVersionId, activeSourceId } = resolveActiveOsdVersionAndSource(st.data);
            openOsdSourceSubmenu(panel, versionColumn, versionBtn, st.itemId || vid, vid, options, activeVersionId, activeSourceId);
        }, true);
    }

    function extractOsdVersionTabText(versionBtn, activeOpt) {
        const labelEl = versionBtn.querySelector('.playbackOptionsChoiceLabel');
        if (!labelEl) {
            const fallback = versionBtn.textContent?.trim() || '';
            return { summary: fallback, fullName: fallback };
        }

        const badgeText = labelEl.querySelector('.optionLabelBadge')?.textContent?.trim() || '';
        const headlineText = Array.from(labelEl.childNodes)
            .filter(node => node.nodeType === Node.TEXT_NODE)
            .map(node => node.textContent || '')
            .join(' ')
            .trim();

        const infoEl = labelEl.querySelector('.playbackVersionInfo');
        const infoInner = infoEl?.querySelector('span') || infoEl;
        const infoText = infoInner
            ? Array.from(infoInner.childNodes)
                .filter(node => node.nodeType === Node.TEXT_NODE)
                .map(node => node.textContent || '')
                .join(' ')
                .trim()
            : '';

        const sourceLabel = (activeOpt?.Label || activeOpt?.Key || '').trim();
        const leadLabel = sourceLabel || badgeText;
        const headlineFirst = headlineText.split(' · ').map(s => s.trim()).filter(Boolean)[0] || '';
        const firstInfo = infoText.split(' · ')[0]?.trim() || '';
        const codec = firstInfo.split(/\s+/)[0] || '';

        const summary = [...new Set([leadLabel, headlineFirst, codec].filter(Boolean))].join(' · ')
            || headlineText
            || firstInfo
            || (versionBtn.textContent?.trim() || '');
        const fullName = [leadLabel, headlineText, infoText].filter(Boolean).join(' · ') || summary;

        return { summary, fullName };
    }

    function syncOsdVersionTab(panel, activeVersionBtn, activeOpt) {
        const versionTab = panel.querySelector('.playbackOptionsTab[data-group="version"]');
        const tabValueEl = versionTab?.querySelector('.playbackOptionsTabValue');
        if (!versionTab || !tabValueEl || !activeVersionBtn) return;

        const { summary, fullName } = extractOsdVersionTabText(activeVersionBtn, activeOpt);
        if (!summary) return;

        const textTarget = tabValueEl.querySelector(':scope > span') || tabValueEl;
        const currentText = Array.from(textTarget.childNodes)
            .filter(node => node.nodeType === Node.TEXT_NODE)
            .map(node => node.textContent || '')
            .join('');
        if (currentText !== summary) {
            const copyEl = textTarget.firstElementChild;
            if (copyEl) {
                const firstTextNode = Array.from(textTarget.childNodes).find(node => node.nodeType === Node.TEXT_NODE);
                if (firstTextNode) {
                    firstTextNode.nodeValue = summary;
                } else {
                    textTarget.insertBefore(document.createTextNode(summary), copyEl);
                }
                copyEl.textContent = summary;
            } else {
                textTarget.textContent = summary;
            }
        }
        if (versionTab.title !== fullName) {
            versionTab.title = fullName;
        }
        const groupLabel = versionTab.querySelector('.playbackOptionsGroupLabel')?.textContent?.trim() || (isZh() ? '版本' : 'Version');
        const nextAria = `${groupLabel}: ${fullName}`;
        if (versionTab.getAttribute('aria-label') !== nextAria) {
            versionTab.setAttribute('aria-label', nextAria);
        }
    }

    function renderOsdSources(panel, versionColumn, itemId, data) {
        bindOsdPanelInterceptor(panel);

        if (!data || !data.Versions) {
            clearOsdSourceRows(panel, versionColumn);
            return;
        }

        rememberWebSelection = data.RememberWebSelection !== false;

        const { activeVersionId, activeSourceId } = resolveActiveOsdVersionAndSource(data);

        // Highlight the matching native version button when a virtual mirror source is playing.
        const versionButtons = Array.from(versionColumn.querySelectorAll('.playbackOptionsChoice[data-group="version"][data-value]'));
        const hasPressedVersion = versionButtons.some(btn => btn.getAttribute('aria-pressed') === 'true');
        const activeVersionBtn = activeVersionId
            ? versionButtons.find(btn => normalizeId(btn.dataset.value) === activeVersionId) || null
            : null;
        if (!hasPressedVersion && activeVersionBtn) {
            activeVersionBtn.setAttribute('aria-pressed', 'true');
        }
        const activeOptions = activeVersionId ? data.Versions[activeVersionId] : null;
        const activeOpt = Array.isArray(activeOptions)
            ? activeOptions.find(o => o.Id === activeSourceId) || null
            : null;
        if (activeVersionBtn && (!hasPressedVersion || (activeSourceId && activeSourceId !== 'primary'))) {
            syncOsdVersionTab(panel, activeVersionBtn, activeOpt);
        }

        // Case 1: Single version with multiple sources -> replace version list with source list + video info header.
        if (versionButtons.length === 1) {
            const btn = versionButtons[0];
            const vid = normalizeId(btn.dataset.value);
            const options = vid ? data.Versions[vid] : null;
            if (!Array.isArray(options) || options.length < 2) {
                clearOsdSourceRows(panel, versionColumn);
                return;
            }

            const sig = `single|${vid}|${activeVersionId}|${activeSourceId}|${options.map(o => `${o.Id}:${o.Label}`).join(',')}`;
            if (versionColumn.dataset.msOsdSig === sig && versionColumn.querySelector('.msOsdSingleVersionView')) {
                return;
            }

            ensureOsdStyles();
            clearOsdSourceRows(panel, versionColumn);

            const listContainer = versionColumn.querySelector('.playbackOptionsList');
            const anchor = btn.closest('.playbackVersionOption') || btn;
            anchor.classList.add('msOsdHiddenVersion');

            const wrapper = document.createElement('div');
            wrapper.className = 'msOsdSingleVersionView';
            wrapper.dataset.msForVersion = vid;

            const infoHeader = document.createElement('div');
            infoHeader.className = 'msOsdVersionHeader';
            const meta = document.createElement('div');
            meta.className = 'msOsdVersionHeaderMeta';
            meta.innerHTML = `<span class="material-icons video_library" aria-hidden="true"></span><span>${isZh() ? '视频信息' : 'Video Info'}</span>`;
            infoHeader.append(meta, cloneVersionInfoNode(btn));

            const sourceList = document.createElement('div');
            sourceList.className = 'msOsdSourceList';
            const fragment = document.createDocumentFragment();
            for (const opt of options) {
                const isActive = vid === activeVersionId && opt.Id === activeSourceId;
                fragment.appendChild(createOsdSourceChoiceButton(panel, itemId, vid, opt, isActive));
            }
            sourceList.appendChild(fragment);

            wrapper.append(infoHeader, sourceList);
            if (listContainer) {
                listContainer.prepend(wrapper);
            } else {
                anchor.after(wrapper);
            }

            versionColumn.dataset.msOsdSig = sig;
            return;
        }

        // Case 2: Multiple versions -> mark versions with >=2 sources to open submenu on click.
        let hasAnyMulti = false;
        const multiMeta = [];
        for (const btn of versionButtons) {
            const vid = normalizeId(btn.dataset.value);
            const options = vid ? data.Versions[vid] : null;
            const isMulti = Array.isArray(options) && options.length >= 2;
            if (isMulti) {
                hasAnyMulti = true;
                multiMeta.push({ btn, vid, options });
            }
        }

        if (!hasAnyMulti) {
            clearOsdSourceRows(panel, versionColumn);
            return;
        }

        const sig = `multi|${activeVersionId}|${activeSourceId}|` +
            multiMeta.map(e => `${e.vid}:${e.options.map(o => `${o.Id}:${o.Label}`).join(',')}`).join(';');
        if (versionColumn.dataset.msOsdSig === sig && versionColumn.querySelectorAll('.msOsdVersionMenuBadge').length === multiMeta.length) {
            return;
        }

        ensureOsdStyles();
        for (const el of versionColumn.querySelectorAll('.msOsdSourceRow, .msOsdSingleVersionView, .msOsdVersionMenuBadge')) {
            el.remove();
        }
        for (const hidden of versionColumn.querySelectorAll('.msOsdHiddenVersion')) {
            hidden.classList.remove('msOsdHiddenVersion');
        }
        for (const marked of versionColumn.querySelectorAll('.msOsdVersionHasMenu')) {
            marked.classList.remove('msOsdVersionHasMenu');
            delete marked.dataset.msHasSubmenu;
        }

        for (const { btn, vid, options } of multiMeta) {
            btn.classList.add('msOsdVersionHasMenu');
            btn.dataset.msHasSubmenu = 'true';

            const activeOpt = vid === activeVersionId
                ? options.find(o => o.Id === activeSourceId)
                : null;
            const badge = document.createElement('span');
            badge.className = 'msOsdVersionMenuBadge';
            const badgeText = document.createElement('span');
            const zh = isZh();
            badgeText.textContent = activeOpt
                ? (zh ? `${activeOpt.Label || activeOpt.Key} · 共 ${options.length} 源` : `${activeOpt.Label || activeOpt.Key} · ${options.length} sources`)
                : (zh ? `选择播放源 (${options.length})` : `Select source (${options.length})`);
            const chevron = document.createElement('span');
            chevron.className = 'material-icons chevron_right';
            chevron.setAttribute('aria-hidden', 'true');
            badge.append(badgeText, chevron);

            const labelHost = btn.querySelector('.playbackOptionsChoiceLabel');
            if (labelHost) {
                labelHost.appendChild(badge);
            } else {
                btn.appendChild(badge);
            }
        }

        versionColumn.dataset.msOsdSig = sig;
    }

    function syncOsdPanel(panel) {
        if (!panel || panel.classList.contains('hide')) {
            closeOsdSubmenu(panel);
            return;
        }
        const versionColumn = panel.querySelector('section.playbackOptionsColumn[data-group="version"]');
        if (!versionColumn) return;

        const fallbackBtn = versionColumn.querySelector('.playbackOptionsChoice[data-group="version"][data-value]');
        const itemId = nowPlaying.itemId || normalizeId(fallbackBtn?.dataset.value || '');
        if (!itemId) {
            clearOsdSourceRows(panel, versionColumn);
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
        const allPanels = document.querySelectorAll('.playbackOptionsPanel');
        for (const panel of allPanels) {
            if (panel.classList.contains('hide')) {
                closeOsdSubmenu(panel);
            } else {
                syncOsdPanel(panel);
            }
        }
    }

    function scanVisibleDetailPages() {
        syncWebSourcePreference();
        const sheets = document.querySelectorAll('.itemDetailPage.itemDetailSheet:not(.hide):not(.view-preparing)');
        if (sheets.length > 0) {
            syncDetailPage(sheets[sheets.length - 1]);
            return;
        }
        const pages = document.querySelectorAll('.itemDetailPage:not(.hide):not(.view-preparing)');
        if (pages.length > 0) {
            syncDetailPage(pages[pages.length - 1]);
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
            return target && (
                target.closest('.selectMirrorSourceContainer')
                || target.closest('.msOsdSourceSection')
                || target.closest('.msOsdSourceRow')
                || target.closest('.msOsdSingleVersionView')
                || target.closest('.msOsdSubmenuOverlay')
                || target.closest('.msOsdVersionMenuBadge')
            );
        });
        if (onlySelf) return;
        scheduleScan();
    });
    document.addEventListener('keydown', event => {
        if (event.key !== 'Escape' && event.key !== 'BrowserBack') return;
        const overlay = document.querySelector('.playbackOptionsPanel:not(.hide) .msOsdSubmenuOverlay');
        if (!overlay) return;
        const panel = overlay.closest('.playbackOptionsPanel');
        event.preventDefault();
        event.stopImmediatePropagation();
        closeOsdSubmenu(panel, true);
    }, true);
    if (document.documentElement) {
        observer.observe(document.documentElement, {
            childList: true,
            subtree: true,
            attributes: true,
            attributeFilter: ['class']
        });
    }

    window.addEventListener('storage', scheduleScan);
    window.addEventListener('hashchange', () => {
        itemCache.clear();
        scheduleScan();
    });
    document.addEventListener('pagecacherefresh', event => {
        const select = event.target.querySelector?.('form.trackSelections .selectSource');
        const state = select && pageState.get(select);
        if (!state) return;
        state.controller?.abort();
        pageState.delete(select);
        itemCache.delete(state.itemId);
        syncDetailPage(event.target);
    });
    document.addEventListener('viewshow', scheduleScan);
    scheduleScan();
})();
