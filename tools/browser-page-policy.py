#!/usr/bin/env python3
"""The map page under its Content-Security-Policy, in a real browser, against a native fixture.

Start the fixture with VALHEIMONE_BROWSER_HOLD_SECONDS=300 tools/runtime-regression.sh, then, once
artifacts/runtime-regression/browser-ready exists, run

    VALHEIMONE_BROWSER_ADMIN_TOKEN=<the fixture's [LiveMap] AccessToken> \
        python3 tools/browser-page-policy.py http://127.0.0.1:24583

and touch artifacts/runtime-regression/browser-done when it ends.

Four views: the owner's page (map, Console with a command, Codex), the shared link, the public map, and the embed
bundle inside a host page that sends the same policy (plus the hash of its own inline settings script). Each must
draw the map with no policy violation and no page error, and every answer the map server sends must say
X-Content-Type-Options: nosniff and carry a Content-Security-Policy: the page its own, everything else the resource
policy. The owner's page also refuses every frame (frame-ancestors 'none' and X-Frame-Options: DENY); the other
answers send no X-Frame-Options. Last, a page on another site frames the owner's page and the shared link: the
owner's frame must be refused and the shared one must draw.
"""
import base64
import hashlib
from http.server import BaseHTTPRequestHandler, HTTPServer
import json
import os
from pathlib import Path
import sys
import threading
from urllib.parse import quote

from playwright.sync_api import sync_playwright

PAGE_POLICY = ("default-src 'none'; script-src 'self'; style-src 'self' 'unsafe-inline'; img-src 'self' data:; "
               "font-src 'self'; connect-src 'self'; form-action 'none'; base-uri 'none'")
OWNER_POLICY = PAGE_POLICY + "; frame-ancestors 'none'"
RESOURCE_POLICY = "default-src 'none'; sandbox"
SHARED_TOKEN = 'browser-regression-shared'
# Recorded before any script of the page runs; a blocked load or inline block shows up here.
WATCH = """
window.__voPolicy = [];
document.addEventListener('securitypolicyviolation', function (e) {
    window.__voPolicy.push(e.violatedDirective + ' ' + (e.blockedURI || '') + ' ' + (e.sample || ''));
}, true);
"""
MAP_DRAWN = """() => {
    const tiles = document.querySelectorAll('img.leaflet-tile-loaded').length;
    const layers = [...document.querySelectorAll('img.leaflet-image-layer')].filter(i => i.complete && i.naturalWidth > 0).length;
    const world = document.getElementById('world-name');
    return (tiles + layers) > 0 && !!world && world.textContent.trim() !== '' && world.textContent.trim() !== '—';
}"""
CODEX_FILLED = "() => document.getElementById('codex-list').children.length > 0"
# Every wait is written as a function: Playwright runs a bare expression with eval, which this policy refuses.

base = sys.argv[1].rstrip('/')
admin_token = os.environ.get('VALHEIMONE_BROWSER_ADMIN_TOKEN', '')
if not admin_token:
    raise SystemExit('Set VALHEIMONE_BROWSER_ADMIN_TOKEN to the fixture\'s [LiveMap] AccessToken.')
out = Path(os.environ.get('VALHEIMONE_BROWSER_OUT', 'artifacts/browser-page-policy'))
out.mkdir(parents=True, exist_ok=True)
results = []
failures = []


def sha256_source(text):
    return "'sha256-" + base64.b64encode(hashlib.sha256(text.encode('utf-8')).digest()).decode('ascii') + "'"


def open_view(browser, extra_headers=None):
    context = browser.new_context(viewport={'width': 1280, 'height': 900}, extra_http_headers=extra_headers or {})
    context.add_init_script(WATCH)
    page = context.new_page()
    state = {'errors': [], 'console': [], 'answers': []}
    page.on('pageerror', lambda error: state['errors'].append(str(error)))
    page.on('console', lambda message: state['console'].append(message.text)
            if 'Content Security Policy' in message.text or 'Content-Security-Policy' in message.text else None)
    page.on('response', lambda response: state['answers'].append(response))
    return context, page, state


def check_view(name, page, state, document_policy, host_page=None, document_frame_options=None):
    page.wait_for_timeout(3000)
    violations = page.evaluate('window.__voPolicy || []')
    wrong = []
    kinds = {}
    for response in state['answers']:
        if not response.url.startswith(base + '/') or (host_page and response.url.split('?')[0] == host_page):
            continue
        headers = response.headers
        document = response.request.resource_type == 'document'
        expected = document_policy if document else RESOURCE_POLICY
        frame_options = document_frame_options if document else None
        kind = response.request.resource_type + ' ' + str(response.status)
        kinds[kind] = kinds.get(kind, 0) + 1
        if (headers.get('x-content-type-options') != 'nosniff' or headers.get('content-security-policy') != expected
                or headers.get('x-frame-options') != frame_options):
            wrong.append(response.request.method + ' ' + response.url.split('?')[0] + ' ' + str(response.status) +
                         ' nosniff=' + str(headers.get('x-content-type-options')) +
                         ' csp=' + str(headers.get('content-security-policy')) +
                         ' x-frame-options=' + str(headers.get('x-frame-options')))
    page.screenshot(path=str(out / (name + '.png')))
    result = {'view': name, 'answers': kinds, 'violations': violations, 'policy_console': state['console'],
              'page_errors': state['errors'], 'answers_without_headers': wrong}
    results.append(result)
    if violations or state['console'] or state['errors'] or wrong or not kinds:
        failures.append(name)


with sync_playwright() as pw:
    browser = pw.chromium.launch(headless=True)
    try:
        # the owner's page: the map, then the Console (a command through the form) and the Codex
        context, page, state = open_view(browser)
        response = page.goto(base + '/?token=' + quote(admin_token, safe=''), wait_until='domcontentloaded')
        assert response.status == 200, 'the owner page loads'
        assert response.headers.get('content-security-policy') == OWNER_POLICY, \
            'the page sends its policy: ' + str(response.headers.get('content-security-policy'))
        assert response.headers.get('x-content-type-options') == 'nosniff', 'the page says nosniff'
        assert response.headers.get('x-frame-options') == 'DENY', \
            'the owner page refuses frames: ' + str(response.headers.get('x-frame-options'))
        page.wait_for_function(MAP_DRAWN, timeout=120000)
        page.evaluate('document.fonts.ready.then(() => true)')
        # the page's own <style> block declares these faces; a blocked block would leave none loaded
        page.wait_for_function("() => [...document.fonts].some(f => f.status === 'loaded' && /Averia|Metamorphous/.test(f.family))",
                               timeout=30000)
        page.locator('#console-tab').click()
        page.locator('#console-command').fill('vo stats')
        page.locator('#console-command').press('Escape')
        with page.expect_response(lambda r: '/api/console/exec' in r.url and r.request.method == 'POST') as sent:
            page.locator('#console-command').press('Enter')
        assert sent.value.ok, 'the console command reaches the server'
        page.wait_for_function("() => document.getElementById('console-log').innerText.includes('Server statistics')", timeout=30000)
        page.locator('#codex-tab').click()
        page.wait_for_function(CODEX_FILLED, timeout=60000)
        page.locator('#map-tab').click()
        check_view('owner', page, state, OWNER_POLICY, document_frame_options='DENY')
        context.close()

        # the shared link
        context, page, state = open_view(browser)
        page.goto(base + '/?token=' + SHARED_TOKEN, wait_until='domcontentloaded')
        page.wait_for_function(MAP_DRAWN, timeout=120000)
        check_view('shared', page, state, PAGE_POLICY)
        context.close()

        # the public map (the fixture keeps unexplored land covered, so the fog picture must draw too)
        context, page, state = open_view(browser)
        page.goto(base + '/', wait_until='domcontentloaded')
        page.wait_for_function(MAP_DRAWN, timeout=120000)
        page.wait_for_function("() => document.querySelector('.fog-overlay')?.naturalWidth > 0", timeout=120000)
        check_view('public', page, state, PAGE_POLICY)
        context.close()

        # the embed bundle in a host page that sends the map page's policy plus its own settings script's hash
        context, page, state = open_view(browser, {'X-LiveMap-Token': admin_token})
        fragment = page.request.get(base + '/api/embed')
        assert fragment.headers.get('content-security-policy') == RESOURCE_POLICY, 'the embed fragment carries the resource policy'
        settings = 'window.VALHEIMONE_EMBED={rootId:"valheimone-embed-root",apiBase:"/",externalNav:true};'
        host_policy = PAGE_POLICY.replace("script-src 'self';", "script-src 'self' " + sha256_source(settings) + ";")
        host = ('<!doctype html><html><head><meta charset="utf-8">'
                '<link rel="stylesheet" href="/assets/leaflet.css"><link rel="stylesheet" href="/assets/app.embed.css">'
                '</head><body>' + fragment.text() + '<script>' + settings + '</script>'
                '<script src="/assets/leaflet.js"></script><script src="/assets/icons.js"></script>'
                '<script src="/assets/app.embed.js"></script></body></html>')
        host_page = base + '/embed-host'
        page.route(host_page, lambda route: route.fulfill(status=200, content_type='text/html', body=host,
                                                          headers={'Content-Security-Policy': host_policy}))
        page.goto(host_page, wait_until='domcontentloaded')
        page.wait_for_function('() => !!window.ValheimOneEmbed', timeout=60000)
        page.wait_for_function(MAP_DRAWN, timeout=120000)
        page.evaluate("window.ValheimOneEmbed.setView('codex')")
        page.wait_for_function(CODEX_FILLED, timeout=60000)
        page.evaluate("window.ValheimOneEmbed.setView('map')")
        check_view('embed', page, state, host_policy, host_page)
        context.close()

        # another site frames the owner's page and the shared link: the owner's frame is refused, the shared one draws.
        # The framing page comes from a real server of its own on this machine (another origin): a page made up by
        # page.route counts as a public site to the browser, which then refuses both frames for reaching this machine.
        context, page, state = open_view(browser)
        owner_url = base + '/?token=' + quote(admin_token, safe='')
        framing = ('<!doctype html><html><head><meta charset="utf-8"></head><body>'
                   '<iframe id="owner-frame" src="' + owner_url + '" width="640" height="420"></iframe>'
                   '<iframe id="shared-frame" src="' + base + '/?token=' + SHARED_TOKEN + '" width="640" height="420"></iframe>'
                   '</body></html>').encode('utf-8')

        class FramingPage(BaseHTTPRequestHandler):
            def do_GET(self):
                self.send_response(200)
                self.send_header('Content-Type', 'text/html; charset=utf-8')
                self.send_header('Content-Length', str(len(framing)))
                self.end_headers()
                self.wfile.write(framing)

            def log_message(self, *args):
                pass

        framing_server = HTTPServer(('127.0.0.1', 0), FramingPage)
        threading.Thread(target=framing_server.serve_forever, daemon=True).start()
        framing_url = 'http://localhost:%d/' % framing_server.server_address[1]
        try:
            page.goto(framing_url, wait_until='domcontentloaded')
            shared_frame = page.locator('#shared-frame').element_handle().content_frame()
            shared_frame.wait_for_function(MAP_DRAWN, timeout=120000)
            page.wait_for_timeout(3000)
            owner_frame = page.locator('#owner-frame').element_handle().content_frame()
            owner_drawn = (owner_frame is not None and owner_frame.url.startswith(base)
                           and owner_frame.locator('#map').count() > 0)
            refused = [line for line in state['console'] if 'frame-ancestors' in line]
            page.screenshot(path=str(out / 'framing.png'))
            results.append({'view': 'framed by another site', 'framing_origin': framing_url,
                            'owner_frame_url': owner_frame.url.split('?')[0] if owner_frame else None,
                            'owner_frame_drawn': owner_drawn, 'shared_frame_drawn': True, 'refusal_lines': refused,
                            'page_errors': state['errors']})
            # refused = the browser put its error page in the frame instead of the map (and says why in the console)
            if owner_drawn or owner_frame is None or owner_frame.url.startswith(base):
                failures.append('framed by another site')
        finally:
            framing_server.shutdown()
            framing_server.server_close()
        context.close()
    finally:
        browser.close()
        (out / 'result.json').write_text(json.dumps(results, indent=2))

print(json.dumps(results, indent=2))
if failures:
    raise SystemExit('BROWSER PAGE POLICY FAIL: ' + ', '.join(failures))
print('BROWSER PAGE POLICY PASS')
