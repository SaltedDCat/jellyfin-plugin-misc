(() => {
    'use strict';
    if (window !== window.top || document.getElementById('sm-avatar-style')) return;

    const style = document.createElement('style');
    style.id = 'sm-avatar-style';
    style.textContent = `
        button.sm-avatar-host { position: relative; overflow: visible; }
        .sm-avatar-ring {
            position: absolute; inset: -1px; width: calc(100% + 2px); height: calc(100% + 2px);
            pointer-events: none; z-index: 1; fill: none; stroke-width: 3.5;
            stroke-linecap: round; transform: rotate(-90deg);
            stroke: var(--md-sys-color-primary, var(--theme-primary-color, #00a4dc));
        }
        .sm-avatar-ring circle:first-child { stroke: var(--md-sys-color-secondary-container, #8298ac80); }
        .sm-avatar-ring circle { transition: stroke-dasharray 350ms ease, stroke-dashoffset 350ms ease; }
        .sm-avatar-ring.sm-pending { animation: sm-avatar-spin 1.4s linear infinite; }
        @keyframes sm-avatar-spin { to { transform: rotate(270deg); } }
        @media (prefers-reduced-motion: reduce) {
            .sm-avatar-ring.sm-pending { animation: none; }
            .sm-avatar-ring circle { transition: none; }
        }`;
    document.head.append(style);

    function isZh() {
        const lang = (
            (window.globalize && typeof window.globalize.getCurrentLocale === 'function' && window.globalize.getCurrentLocale())
            || document.documentElement.lang
            || navigator.language
            || ''
        ).toLowerCase();
        return lang === 'zh' || lang.startsWith('zh-') || lang.startsWith('zh_');
    }

    function clear() {
        document.querySelectorAll('.sm-avatar-ring').forEach(ring => ring.remove());
        document.querySelectorAll('.sm-avatar-host').forEach(button => button.classList.remove('sm-avatar-host'));
    }

    function draw(progress) {
        const known = Number.isFinite(progress);
        const value = known ? Math.max(0, Math.min(100, progress)) : 25;
        for (const button of document.querySelectorAll('button.headerUserButton, button[aria-controls="app-user-menu"]')) {
            let ring = button.querySelector('.sm-avatar-ring');
            if (!ring) {
                button.classList.add('sm-avatar-host');
                ring = document.createElementNS('http://www.w3.org/2000/svg', 'svg');
                ring.setAttribute('class', 'sm-avatar-ring');
                ring.setAttribute('viewBox', '0 0 48 48');
                ring.setAttribute('role', 'progressbar');
                ring.setAttribute('aria-label', isZh() ? '媒体库扫描' : 'Library scan');
                ring.innerHTML = '<circle cx="24" cy="24" r="22" pathLength="100"/>'.repeat(2);
                button.append(ring);
            }
            ring.classList.toggle('sm-pending', !known);
            if (known) ring.setAttribute('aria-valuenow', String(Math.round(value)));
            else ring.removeAttribute('aria-valuenow');

            // Leave room for the rounded caps on both sides of the active arc.
            const [track, arc] = ring.children;
            track.style.strokeDasharray = Math.max(0, 100 - value - 10) + ' 100';
            track.style.strokeDashoffset = String(-value - 5);
            track.style.opacity = value >= 90 ? '0' : '1';
            arc.style.strokeDasharray = value + ' 100';
        }
    }

    let timer;
    let generation = 0;
    async function refresh() {
        clearTimeout(timer);
        const current = ++generation;
        if (document.hidden) return clear();
        let delay = 5000;
        try {
            const api = window.ApiClient;
            const id = api?.getCurrentUserId?.();
            if (!id) {
                delay = 1500;
                return clear();
            }
            const user = await api.getCurrentUser(true);
            if (current !== generation) return;
            if (!user?.Policy?.IsAdministrator) return clear();
            const status = await api.getJSON(api.getUrl('ScanMonitor/AvatarProgress'));
            if (current !== generation) return;
            if (api !== window.ApiClient || id !== api.getCurrentUserId()) return clear();
            if (!status.running) {
                if (!status.enabled) delay = 60000;
                return clear();
            }
            draw(status.progress);
            delay = 1000;
        } catch {
            if (current === generation) clear();
            delay = 10000;
        } finally {
            if (current === generation) timer = setTimeout(refresh, delay);
        }
    }

    document.addEventListener('visibilitychange', refresh);
    window.addEventListener('hashchange', refresh);
    window.addEventListener('message', event => {
        if (event.origin === location.origin && event.data === 'scan-monitor-settings-saved') refresh();
    });
    refresh();
})();
