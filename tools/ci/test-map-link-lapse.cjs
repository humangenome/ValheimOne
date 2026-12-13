#!/usr/bin/env node
// A map page left open after its link has run out must stop asking for the live feed. Runs the page's own
// polling and event-stream code from app.js against a clock and a server made up here, for 20 hours.
// A page before 0.13.33 asked once a minute for as long as it stayed open (1,196 times in 20 hours, 2026-11-16).
// Usage: node tools/ci/test-map-link-lapse.cjs [another app.js]
const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');
const vm = require('node:vm');
const filename = process.argv[2] || path.join(__dirname, '../../src/ValheimOne/LiveMap/web/app.js');
const source = fs.readFileSync(filename, 'utf8');

function block(from, to) {
    const start = source.indexOf('\n    ' + from);
    const end = source.indexOf('\n    ' + to, start + 1);
    assert.ok(start >= 0 && end > start, 'app.js has ' + from + ' before ' + to);
    return source.slice(start, end);
}
function constant(name) {
    const match = source.match(new RegExp('var ' + name + ' = (\\d+);'));
    assert.ok(match, 'app.js sets ' + name);
    return Number(match[1]);
}
const pageCode = [
    block('var FRIENDLY_ERRORS = {', 'function loadRequestedTab('),
    block('function showConnectionLostState(', 'function textOrDash('),
    block('async function pollStatus(', 'function invalidateEmbedSize(')
].join('\n');

const MINUTE = 60000;
const HOUR = 60 * MINUTE;

// One open page. server(ms) says how the server answers at that moment: 200 serves, anything else refuses or fails
// (0 = no answer at all). stream = how long one event stream lives (the panel ends each after 50 seconds).
async function openPage(server, options) {
    options = options || {};
    let now = 0;
    let nextTimer = 1;
    const timers = new Map();
    const requests = [];
    const element = () => ({ hidden: true, textContent: '', querySelector: element });
    const elements = { mapStatus: element(), mapStatusText: element(), offlineBadge: element() };
    const setTimer = (callback, delay) => {
        timers.set(nextTimer, { at: now + Math.max(0, delay || 0), callback });
        return nextTimer++;
    };
    const ask = (what) => {
        const status = server(now);
        requests.push({ at: now, what, status });
        return status;
    };
    class EventSource {
        constructor(url) {
            this.handlers = {};
            this.closed = false;
            const status = ask('feed');
            setTimer(() => this.fire(status === 200 ? 'open' : 'error'), 20);
            if (status === 200) {
                const stream = options.stream || 50000;
                for (let at = 1000; at < stream; at += 2000) {
                    setTimer(() => { if (server(now) === 200) this.fire('players', { data: '{}' }); }, at);
                }
                setTimer(() => this.fire('error'), stream);
            }
        }
        addEventListener(name, handler) { this.handlers[name] = handler; }
        fire(name, event) { if (!this.closed && this.handlers[name]) this.handlers[name](event || {}); }
        close() { this.closed = true; }
    }
    const noop = () => {};
    const sandbox = {
        console, Number, Math, Object, Boolean, Error, JSON, Promise,
        elements,
        document: { hidden: false },
        window: { EventSource, setTimeout: setTimer, clearTimeout: (id) => timers.delete(id) },
        fetch: async (url) => {
            const status = ask(String(url));
            if (status === 0) throw new TypeError('Failed to fetch');
            return { ok: status === 200, status, json: async () => {
                if (status === 200) return {};
                throw new SyntaxError('Unexpected token F'); // the panel refuses in plain text
            } };
        },
        authorizedUrl: (url) => url,
        addAppListener: (target, name, handler) => target.addEventListener(name, handler),
        destroyed: false, pollCircuitOpen: false, consecutiveStatusFailures: 0, pollFailureCounts: {},
        recurringPollTimers: new Set(), failedFeeds: new Set(), dungeonRegistryState: { timer: 0 },
        POLL_FAILURE_LIMIT: constant('POLL_FAILURE_LIMIT'), SSE_RETRY_INITIAL_MS: constant('SSE_RETRY_INITIAL_MS'),
        SSE_RETRY_MAX_MS: constant('SSE_RETRY_MAX_MS'), eventSourceRetryDelay: constant('SSE_RETRY_INITIAL_MS'),
        eventSource: null, eventSourceOpen: false, eventSourceLogFlowing: false, eventSourceRetryTimer: 0,
        mapLoadingTimeoutTimer: 0, consoleLogPollTimer: 0, statsPollTimer: 0, entityPollTimer: 0,
        entityFocusPollTimer: 0, heatmapPollTimer: 0, dungeonDetailPollTimer: 0, currentView: 'admin', sagaLoaded: false,
        updateMapMetricStatus: noop, updateFeedStalenessDots: noop, appendConsoleError: noop, clearLeaderboardPoll: noop,
        stopAllLazyPoiPolling: noop, pollWebPins: noop, pollSagaActivity: noop, pollConsoleLog: noop,
        consoleIsActive: () => false, ensureChatHistory: noop, loadSagaActivity: noop,
        handleWebPinRevisionPayload: noop, handlePingPayload: noop, handleChatPayload: noop,
        handleActivityStreamPayload: noop, handleConsoleLogPayload: noop,
        moves: []
    };
    vm.createContext(sandbox);
    vm.runInContext(pageCode, sandbox);
    sandbox.handleStatusPayload = () => { sandbox.recordPollSuccess('status'); sandbox.setFeedState('status', true); };
    sandbox.handlePlayersPayload = () => {
        sandbox.moves.push(now);
        sandbox.recordPollSuccess('players');
        sandbox.setFeedState('players', true);
    };
    const settle = async () => { for (let i = 0; i < 12; i++) await null; };
    const runUntil = async (end) => {
        for (;;) {
            await settle();
            let id = 0;
            timers.forEach((timer, key) => { if (timer.at <= end && (!id || timer.at < timers.get(id).at)) id = key; });
            if (!id) break;
            const timer = timers.get(id);
            timers.delete(id);
            now = Math.max(now, timer.at);
            timer.callback();
        }
        now = end;
    };
    sandbox.startPolling(sandbox.pollStatus, constant('POLL_INTERVAL_MS'));
    sandbox.startPolling(sandbox.pollPlayers, constant('POLL_INTERVAL_MS'));
    sandbox.connectEventStream();
    return { sandbox, elements, requests, runUntil, since: (at) => requests.filter((r) => r.at >= at),
        feedsSince: (at) => requests.filter((r) => r.at >= at && r.what === 'feed') };
}

const RELOAD_LINE = 'Lost connection to the server. Reload the page.';
const failures = [];
async function scenario(name, run) {
    try { await run(); } catch (error) { failures.push(name + ': ' + error.message.split('\n')[0]); }
}

(async () => {
    // 403 = the panel's address ran out, 404 = the share link was turned off, 401 = the server's own token changed
    for (const status of [403, 404, 401]) {
        await scenario('link refused with ' + status, async () => {
            const lapse = 10 * MINUTE;
            const page = await openPage((at) => at < lapse ? 200 : status);
            await page.runUntil(lapse);
            assert.ok(page.feedsSince(0).length > 5, 'the map had a live feed before');
            await page.runUntil(lapse + 20 * HOUR);
            assert.ok(page.feedsSince(lapse).length <= 3, page.feedsSince(lapse).length + ' live feed requests in 20 hours');
            assert.ok(page.since(lapse).length <= 15, page.since(lapse).length + ' requests in 20 hours');
            assert.equal(page.since(lapse + 5 * MINUTE).length, 0, 'nothing is asked 5 minutes later');
            assert.equal(page.elements.mapStatusText.textContent, RELOAD_LINE);
            assert.equal(page.elements.offlineBadge.textContent, RELOAD_LINE);
            assert.equal(page.elements.offlineBadge.hidden, false, 'the line is on screen');
        });
    }

    // Another read (ships and carts, every 10 seconds) can be the one that gives up while the last feed still runs, so
    // status and players are never asked again.
    await scenario('another read gives up first', async () => {
        const lapse = 10 * MINUTE;
        const page = await openPage((at) => at < lapse ? 200 : 403);
        await page.runUntil(lapse + 10);
        for (let i = 0; i < 3; i++) page.sandbox.recordPollFailure('entities');
        assert.equal(page.sandbox.pollCircuitOpen, true);
        await page.runUntil(lapse + 20 * HOUR);
        assert.ok(page.feedsSince(lapse).length <= 3, page.feedsSince(lapse).length + ' live feed requests in 20 hours');
        assert.equal(page.since(lapse + 5 * MINUTE).length, 0, 'nothing is asked 5 minutes later');
        assert.equal(page.elements.mapStatusText.textContent, RELOAD_LINE);
    });

    // A restarting server is not a lapsed link: the feed keeps trying and the map moves again, as before.
    for (const status of [503, 502, 0, 429]) {
        await scenario('server away for 6 minutes (' + status + ')', async () => {
            const down = 10 * MINUTE, up = 16 * MINUTE;
            const page = await openPage((at) => at < down || at >= up ? 200 : status);
            await page.runUntil(up + 5 * MINUTE);
            assert.equal(page.sandbox.pollCircuitOpen, true, 'the page had given up on its other reads');
            assert.ok(page.sandbox.moves.some((at) => at > up), 'players move again once the server is back');
            assert.ok(page.since(down + MINUTE).filter((r) => r.at < up).length <= 12, 'at most about one request a minute while it is away');
        });
    }

    if (failures.length) {
        console.error(failures.join('\n'));
        process.exit(1);
    }
    console.log('Map link lapse passed: refused links (401, 403, 404) stop within 5 minutes, a server that comes back gets its feed back.');
})();
