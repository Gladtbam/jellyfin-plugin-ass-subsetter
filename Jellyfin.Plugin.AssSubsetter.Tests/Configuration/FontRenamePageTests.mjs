import assert from 'node:assert/strict';
import { readFile, readdir } from 'node:fs/promises';
import { test } from 'node:test';
import vm from 'node:vm';

const defaultTemplate = '{family}{styleSuffix}{collectionSuffix}{versionSuffix}';
const catalog = [{"name":"family","missingBehavior":"skip","isSuffix":false},{"name":"style","missingBehavior":"empty","isSuffix":false},{"name":"fullName","missingBehavior":"skip","isSuffix":false},{"name":"postscript","missingBehavior":"skip","isSuffix":false},{"name":"manufacturer","missingBehavior":"empty","isSuffix":false},{"name":"version","missingBehavior":"empty","isSuffix":false},{"name":"legacyFamily","missingBehavior":"skip","isSuffix":false},{"name":"legacyStyle","missingBehavior":"empty","isSuffix":false},{"name":"typographicFamily","missingBehavior":"skip","isSuffix":false},{"name":"typographicStyle","missingBehavior":"empty","isSuffix":false},{"name":"styleSuffix","missingBehavior":"empty","isSuffix":true},{"name":"versionSuffix","missingBehavior":"empty","isSuffix":true},{"name":"collectionSuffix","missingBehavior":"collection-family-required","isSuffix":true},{"name":"originalName","missingBehavior":"skip","isSuffix":false},{"name":"faceCount","missingBehavior":"skip","isSuffix":false},{"name":"fingerprint","missingBehavior":"skip","isSuffix":false}];

const source = await readFile(new URL('../../Jellyfin.Plugin.AssSubsetter/Configuration/configPage.js', import.meta.url), 'utf8');
// jellyfin-web imports the page as an ES module and calls its default export once per page element. A vm script cannot
// export, so the controller becomes a plain function the tests call the same way.
const exportStatement = 'export default function AssSubsetterConfigController(';
assert.equal(source.split(exportStatement).length, 2, 'The page must export its controller once');
const script = source.replace(exportStatement, 'function AssSubsetterConfigController(');

class Element {
    constructor(tag = 'div') { this.tagName = tag; this.children = []; this.handlers = new Map(); this.attributes = new Map(); this.dataset = {}; this.style = {}; this.value = ''; this.textContent = ''; }
    get childNodes() { return this.children; }
    get firstChild() { return this.children[0]; }
    get options() { return this.children; }
    appendChild(child) { child.parentElement = this; this.children.push(child); if (this.tagName === 'select' && !this.value) this.value = child.value; return child; }
    removeChild(child) { this.children.splice(this.children.indexOf(child), 1); if (!this.children.length) this.value = ''; }
    setAttribute(name, value) { this.attributes.set(name, value); }
    getAttribute(name) { return this.attributes.get(name); }
    // Like the DOM, every listener is kept, and one added with an AbortSignal is removed when the signal aborts.
    addEventListener(name, callback, options) {
        if (!this.handlers.has(name)) this.handlers.set(name, []);
        this.handlers.get(name).push(callback);
        options?.signal?.addEventListener('abort', () => {
            const listeners = this.handlers.get(name);
            listeners.splice(listeners.indexOf(callback), 1);
        });
    }
    listenerCount(name) { return this.handlers.get(name)?.length ?? 0; }
    closest(selector) {
        const names = selector.split(',').map(name => name.trim());
        for (let element = this; element; element = element.parentElement) {
            if (names.includes(element.tagName)) return element;
        }
        return null;
    }
    fire(name, options = {}) {
        const event = { target: this, preventDefault() { this.defaultPrevented = true; }, stopPropagation() { this.stopped = true; }, ...options };
        const results = [];
        for (let element = this; element; element = ['click', 'keydown'].includes(name) ? element.parentElement : null) {
            for (const listener of [...(element.handlers.get(name) ?? [])]) results.push(listener(event));
            if (event.stopped) break;
        }
        return results.length > 1 ? Promise.all(results) : results[0];
    }
    focus() { this.focused = true; }
    setSelectionRange(start, end) { this.selectionStart = start; this.selectionEnd = end; }
    set innerHTML(_) { throw new Error('Dynamic data must not be interpreted as HTML'); }
}

// A failed HTTP response from the management API, as fetch reports it.
class HttpError {
    constructor(status, body) { this.status = status; this.body = body; }
    response() {
        return { ok: false, status: this.status, statusText: this.status === 409 ? 'Conflict' : 'Internal Server Error', json: async () => this.body };
    }
}

function httpError(status, body) {
    return new HttpError(status, body);
}

// A page element whose descendants are created on first lookup, the way the tests address them by selector.
function createView() {
    const elements = new Map();
    const view = new Element('div');
    view.querySelector = selector => {
        if (!elements.has(selector)) elements.set(selector, new Element((selector === '#AnalysisBatchSelect' || selector.endsWith('PageSelect')) ? 'select' : 'div'));
        return elements.get(selector);
    };
    view.querySelectorAll = selector => {
        const attribute = selector.match(/^\[(data-report-[\w-]+)\]$/)?.[1];
        return attribute ? [...elements.values()].flatMap(descendants).filter(element => element.attributes.has(attribute)) : [];
    };
    return view;
}

function page(extraRoutes = {}) {
    const gets = [];
    const posts = [];
    const queries = [];
    const updates = [];
    const authorizations = [];
    const timers = new Map();
    const delays = new Map();
    const fetches = [];
    let nextTimer = 0;
    const config = extraRoutes.config || { FontFileNameTemplate: '{fullName}', FontFolderTemplate: '', RemoveEmptyFontDirectories: false };
    const hostile = '<img src=x onerror=alert(1)>';
    const routes = {
        'operations/active': [],
        'rename/items': { canRefreshCandidates: true, candidateState: { status: 'ready', generatedUtc: '2026-10-08T00:00:00Z' }, current: { generationId: 3, analysisBatchId: 2, ruleFingerprint: 'rules', rules: { fileNameTemplate: defaultTemplate, folderTemplate: '', removeEmptyDirectories: false } }, blockReason: null, items: [

            { fileId: 7, oldPath: hostile, newPath: 'Example-Regular-v2.003-aabbccdd.ttf', sha256: 'a'.repeat(64), sourceRoot: '/fonts', namingEvidence: { fields: [{ name: 'postscript', nameId: 6, faceIndex: 0, source: 'Windows English', value: 'Example-Regular' }, { name: 'style', nameId: 2, faceIndex: 0, source: 'Windows English', value: 'Regular' }, { name: 'version', faceIndex: 0, source: 'inventory-face', value: '2.003' }], selections: [{ faceIndex: 0, kind: 'legacy-pair', detail: null }] }, collisionFingerprint: 'aabbccdd', status: 'Pending', error: null },
            { fileId: 8, oldPath: 'protected.ttf', newPath: null, sha256: 'b'.repeat(64), status: 'Skipped', error: 'protected directory' }
        ].map((item, index) => ({ key: 'current:' + index, generationId: 3, fileId: item.fileId, canExecute: index === 0, canRollback: false, maintenanceBatchId: null, operationRequestId: null, item })), totalCount: 2, page: 1, pageSize: 50 }

    };
    Object.assign(routes, extraRoutes);
    const view = createView();
    const document = {
        querySelector(selector) { return selector === '#AssSubsetterConfigPage' ? view : view.querySelector(selector); },
        querySelectorAll(selector) { return view.querySelectorAll(selector); },
        createElement(tag) { return new Element(tag); }
    };
    const context = vm.createContext({ document, Headers, AbortController, window: {
        crypto: { randomUUID: () => 'retry-key' },
        setTimeout: (callback, delay) => { const id = ++nextTimer; timers.set(id, callback); delays.set(id, delay); return id; },
        clearTimeout: id => timers.delete(id),
        fetch: async (url, options) => {
            fetches.push({ path: url, options });
            if (options.method === 'GET') {
                gets.push(url);
                assert.ok(url in routes, 'Unexpected read: ' + url);
                const result = await (typeof routes[url] === 'function' ? routes[url](queries.at(-1).query) : routes[url]);
                return result instanceof HttpError ? result.response() : { ok: true, json: async () => result };
            }
            posts.push({ path: url, body: JSON.parse(options.body) });
            authorizations.push(options.headers.get('Authorization'));
            const supplied = extraRoutes['POST ' + url];
            const pending = typeof supplied === 'function' ? supplied() : supplied;
            if (pending instanceof HttpError) return pending.response();
            return { ok: true, json: async () => {
                const result = await pending;
                return url === 'rename/templates/validate'
                    ? { errors: [], defaultFileNameTemplate: defaultTemplate, formatVersion: 2, fields: catalog, ...result }
                    : result || { id: 99, status: 2 };
            } };
        }
    }, ApiClient: {
        getUrl: (path, query) => { const route = path.replace('AssSubsetter/Fonts/', ''); queries.push({ route, query }); return route; },
        // Like jellyfin-apiclient, a failed read rejects with the Response itself rather than an Error.
        getJSON: async path => {
            gets.push(path);
            const result = await (typeof routes[path] === 'function' ? routes[path](queries.at(-1).query) : routes[path]);
            if (result instanceof HttpError) throw result.response();
            return result;
        },
        getPluginConfiguration: async () => ({ ...config }),
        getServerConfiguration: async () => ({ UICulture: 'en' }),
        updatePluginConfiguration: async (_, value) => { updates.push(value); return {}; },
        accessToken: () => 'test-token'
    } });
    context.Dashboard = { showLoadingMsg() {}, hideLoadingMsg() {}, processPluginConfigurationUpdateResult() {} };
    vm.runInContext(script, context);
    const pageApi = view => context.fontManagementPages.get(view);
    // The tests reach the page's own functions and state through the context, as they did when they were globals.
    Object.assign(context, pageApi(view));
    return { context, document, view, gets, posts, queries, hostile, updates, config, authorizations, routes, timers, delays, fetches, pageApi,
        async tick() { const [id, callback] = timers.entries().next().value; timers.delete(id); await callback(); } };
}

function descendants(element) {
    return [element, ...element.children.flatMap(descendants)];
}

function allText(element) {
    return [element.textContent, ...element.children.map(allText)].join(' ');
}

test('overview renders generation, health, eligible file count, reclaimed bytes, and phase timings', async () => {
    const p = page({ overview: {
        publishedGenerationId: 7, publishedFileCount: 3, publishedFaceCount: 4,
        latestAnalysis: { id: 9, candidateCount: 2, groupCount: 1 },
        eligibleQuarantineCount: 2, reclaimableBytes: 2048,
        databaseHealth: { schemaVersion: 5, journalMode: 'wal', size: 4096 },
        phaseTimings: [{ phase: 'parsing', duration: '00:00:00.025' }]
    } });
    await p.context.loadFontOverview();
    const values = descendants(p.document.querySelector('#FontOverviewValues')).map(child => String(child.textContent));
    assert.ok(values.includes('7'));
    assert.ok(values.includes('2'));
    assert.ok(values.includes('2.0 KiB'));
    assert.ok(allText(p.document.querySelector('#FontDatabaseValues')).includes('wal'));
    assert.ok(allText(p.document.querySelector('#FontPerformanceRows')).includes('parsing'));
});

test('bulk quarantine confirms fresh overview totals with one read before queuing', async () => {
    const p = page({
        overview: { latestAnalysis: { id: 7, isCurrent: true }, eligibleQuarantineCount: 3, reclaimableBytes: 4096 }
    });
    p.context.fontManagementState.analysisBatchId = 7;
    p.context.fontManagementState.analysisBatch = { id: 7, isCurrent: true, reclaimableBytes: 1024 };
    const confirmations = [];
    p.context.window.confirm = message => {
        confirmations.push({ message, reads: [...p.gets], posts: p.posts.length });
        return true;
    };

    await p.document.querySelector('#QuarantineAllVerifiedButton').fire('click');

    assert.deepEqual(p.gets, ['overview', 'overview'], 'The overview is read again once the queued work finishes');
    assert.equal(confirmations.length, 2);
    assert.deepEqual(confirmations[0].reads, []);
    assert.deepEqual(confirmations[1].reads, ['overview']);
    assert.equal(confirmations[1].posts, 0);
    assert.match(confirmations[1].message, /3 physical files from analysis batch 7, totalling 4096 bytes/);
    assert.deepEqual(p.posts, [{
        path: 'operations/quarantine/all-verified',
        body: { batchId: 7, confirmAllVerified: true, idempotencyKey: 'retry-key' }
    }]);
});

test('bulk quarantine stops when the fresh overview has no matching current batch', async () => {
    for (const latestAnalysis of [{ id: 7, isCurrent: false }, { id: 8, isCurrent: true }, null]) {
        const p = page({ overview: { latestAnalysis, eligibleQuarantineCount: 3, reclaimableBytes: 4096 } });
        p.context.fontManagementState.analysisBatchId = 7;
        p.context.fontManagementState.analysisBatch = { id: 7, isCurrent: true };
        let confirmations = 0;
        p.context.window.confirm = () => { confirmations += 1; return true; };

        await p.document.querySelector('#QuarantineAllVerifiedButton').fire('click');

        assert.deepEqual(p.gets, ['overview']);
        assert.equal(confirmations, 1);
        assert.equal(p.posts.length, 0);
        assert.match(allText(p.document.querySelector('#FontReportState')), /stale/);
    }
});

test('bulk quarantine leaves the new batch report intact when the batch selection changes', async () => {
    let finishRead;
    const defer = value => new Promise(resolve => { finishRead = () => resolve(value); });
    const p = page({
        'analysis-batches': { items: [{ id: 7, isCurrent: true }, { id: 6, isCurrent: false }] },
        reports: { items: [], totalCount: 1, page: 1 },
        overview: () => defer({ latestAnalysis: { id: 7, isCurrent: true }, eligibleQuarantineCount: 1, reclaimableBytes: 4096 }),
        groups: () => defer({ items: [{ reclaimableBytes: 4096, members: [{ fileId: 2, decision: 1 }] }], totalCount: 1 })
    });
    await p.context.loadFontAnalysis();
    let confirmations = 0;
    p.context.window.confirm = () => { confirmations += 1; return true; };
    const confirmation = p.document.querySelector('#QuarantineAllVerifiedButton').fire('click');
    const select = p.document.querySelector('#AnalysisBatchSelect');
    select.value = '6';
    select.selectedIndex = 1;
    select.fire('change');
    await new Promise(resolve => setImmediate(resolve));
    finishRead();
    await confirmation;

    assert.equal(p.context.fontManagementState.analysisBatchId, 6);
    assert.equal(confirmations, 1);
    assert.equal(p.posts.length, 0);
    assert.equal(p.document.querySelector('#FontReportState').className, 'fontManagementState fontManagementState-ready');
});

test('bulk quarantine shows an empty state when no files are eligible', async () => {
    const p = page({
        overview: { latestAnalysis: { id: 7, isCurrent: true }, eligibleQuarantineCount: 0, reclaimableBytes: 0 }
    });
    p.context.fontManagementState.analysisBatchId = 7;
    p.context.fontManagementState.analysisBatch = { id: 7, isCurrent: true };
    let confirmations = 0;
    p.context.window.confirm = () => { confirmations += 1; return true; };

    await p.document.querySelector('#QuarantineAllVerifiedButton').fire('click');

    assert.deepEqual(p.gets, ['overview']);
    assert.equal(confirmations, 1);
    assert.equal(p.posts.length, 0);
    assert.equal(p.document.querySelector('#FontReportState').className, 'fontManagementState fontManagementState-empty');
});

test('quarantine shows status views across batches and restores each batch selection', async () => {
    const p = page({ 'quarantine/items': {
        items: [
            { id: 11, maintenanceBatchId: 4, fileId: 7, status: 2, canRestore: true, sourcePath: 'C:\\Fonts\\one.ttf', quarantinePath: 'q/one.ttf' },
            { id: 12, maintenanceBatchId: 5, fileId: 8, status: 2, canRestore: true, sourcePath: 'two.ttf', quarantinePath: 'q/two.ttf' }
        ], totalCount: 2, page: 1, pageSize: 50
    } });

    await p.context.loadFontQuarantine();

    assert.deepEqual(p.gets, ['quarantine/items']);
    assert.equal(p.queries[0].query.status, 'quarantined');
    assert.equal(p.document.querySelector('#FontQuarantineRows').children.length, 2);
    assert.equal(p.document.querySelector('#FontQuarantineRows').children[0].children[0].children[1].textContent, 'one.ttf');
    for (const card of p.document.querySelector('#FontQuarantineRows').children) {
        const checkbox = card.children[0].children[0];
        checkbox.checked = true;
        checkbox.fire('change');
    }
    p.document.querySelector('#RestoreSelectedButton').fire('click');
    await new Promise(resolve => setImmediate(resolve));
    await new Promise(resolve => setImmediate(resolve));
    assert.deepEqual(p.posts.map(post => ({ path: post.path, batchId: post.body.batchId, selectedFileIds: post.body.selectedFileIds })), [
        { path: 'operations/restore', batchId: 4, selectedFileIds: [7] },
        { path: 'operations/restore', batchId: 5, selectedFileIds: [8] }
    ]);

    p.document.querySelector('#QuarantineFailedTab').fire('click');
    await new Promise(resolve => setImmediate(resolve));
    assert.equal(p.queries.at(-1).query.status, 'failed');
    assert.ok(!p.gets.some(path => path.startsWith('quarantine/batches')));
});
test('analysis reports send every exact filter with bounded paging and render paths as text', async () => {
    const p = page({ reports: { items: [{ analysisBatchId: 7, relationshipKind: 2, action: 1, paths: ['<img src=x onerror=alert(1)>'], directories: ['/custom'], technologies: ['TrueType'], isUnclassifiable: false }], totalCount: 1, page: 1 } });
    p.context.fontManagementState.analysisBatchId = 7;
    p.context.fontManagementState.pageSize = 999;
    const values = { '#ReportRelationshipFilter': 'strictFaceDuplicate', '#ReportUnclassifiableFilter': 'exclude', '#ReportDirectoryFilter': '/custom', '#ReportTechnologyFilter': 'TrueType', '#ReportActionFilter': 'quarantineCandidate' };
    for (const [selector, value] of Object.entries(values)) p.document.querySelector(selector).value = value;
    await p.document.querySelector('#ReportApplyFilters').fire('click');
    const request = p.queries.find(item => item.route === 'reports');
    assert.deepEqual(JSON.parse(JSON.stringify(request.query)), { page: 1, pageSize: 200, analysisBatchId: 7, relationship: 'strictFaceDuplicate', unclassifiable: 'exclude', directory: '/custom', technology: 'TrueType', action: 'quarantineCandidate' });
    assert.ok(allText(p.document.querySelector('#analysis-report-rows')).includes(p.hostile));
});

test('report-only relationship renders directional glyph, score, rationale, and collection evidence as text', async () => {
    const p = page({ reports: { items: [{
        analysisBatchId: 7, relationId: 9, relationshipKind: 7, action: 2,
        paths: ['<img src=x onerror=alert(1)>'], directories: ['/custom'], technologies: ['TrueType'], isUnclassifiable: false,
        pairEvidence: { differingCodePoints: [65], differenceTypes: ['SmallGlyphDifference'], leftCanReplaceRight: false, rightCanReplaceLeft: false, collectionFaceImpact: [{ fileId: 1, faceCount: 2, otherFaceCount: 1 }] },
        scores: [{ faceId: 10, retentionScore: 15, components: { content: 1, version: 2, technical: 3, names: 4, modified: 5 }, verification: { skia: 1, freetype: 0 } }],
        retainedRationale: [{ code: null, replacementFileId: null, text: 'manual review' }, { code: 'directReplacement', replacementFileId: 9, text: 'Directly replaced by retained file 9.' }]
    }], totalCount: 1, page: 1 } });
    p.context.fontManagementState.analysisBatchId = 7;

    await p.context.loadAnalysisReports();

    const row = p.document.querySelector('#analysis-report-rows').children[0];
    const disclosure = descendants(row).find(element => element.tagName === 'details');
    disclosure.open = true;
    disclosure.fire('toggle');
    const rendered = allText(row);
    for (const detail of ['65 (U+0041)', 'No', '2 Faces', '15', '1', '2', '3', '4', '5', 'manual review', 'Directly replaced by retained file #9.', p.hostile]) {
        assert.ok(rendered.includes(detail), `Missing report evidence: ${detail}`);
    }
});

test('report evidence only displays supported verification fields', () => {
    const p = page();
    const details = new Element('details');
    p.context.renderReportEvidence(details, {
        scores: [{ faceId: 1, retentionScore: 0, components: {}, verification: { skia: 1, unknownProbe: 1 } }]
    });
    const rendered = allText(details);
    assert.ok(rendered.includes('Skia'));
    assert.ok(!rendered.includes('unknownProbe'));
});

test('group detail renders pair evidence and retained score breakdown', async () => {
    const p = page({ 'analysis-batches/7/groups/5': {
        hardConstraints: ['unique-face-protection'], skipReasons: [{ code: null, replacementFileId: null, text: 'retained for quality' }],
        pairs: [{ differingCodePoints: [65], differenceTypes: ['SmallGlyphDifference'], leftCanReplaceRight: false, rightCanReplaceLeft: true, collectionFaceImpact: [{ fileId: 1, faceCount: 2, otherFaceCount: 0 }] }],
        group: { members: [{ faceId: 10, retentionScore: 15, score: { content: 1, version: 2, technical: 3, names: 4, modified: 5 }, reason: { code: null, replacementFileId: null, text: 'retained for quality' } }] }
    } });

    const target = new Element();
    assert.equal(await p.context.loadGroupDetail(7, 5, target), true);
    descendants(target).filter(element => element.tagName === 'details').forEach(element => { element.open = true; element.fire('toggle'); });

    const detail = allText(target);
    for (const value of ['65 (U+0041)', 'Yes', '2 Faces', 'Content', 'Version', 'Technical', 'Names', 'Newest modification bonus', '1', '2', '3', '4', '5', 'retained for quality']) {
        assert.ok(detail.includes(value), `Missing group detail: ${value}`);
    }
});

test('current status read preserves source paths, hash, naming evidence and concrete skip reasons as text', async () => {
    const p = page();
    await p.context.loadFontRename();
    assert.deepEqual(p.gets, ['rename/items']);
    const rows = p.document.querySelector('#FontRenameRows').children;
    for (const value of [p.hostile, 'a'.repeat(64), 'postscript', 'Example-Regular', '2.003', 'aabbccdd']) assert.ok(allText(rows[0]).includes(value));
    assert.equal(rows[0].children[0].getAttribute('aria-disabled'), 'false');
    assert.equal(rows[1].children[0].getAttribute('aria-disabled'), 'true');
    assert.ok(allText(rows[1]).includes('protected directory'));
    assert.deepEqual({ ...p.queries.at(-1).query }, { status: 'pending', page: 1, pageSize: 50 });
});

test('naming evidence groups every field, removes repeated observations, and preserves distinct sources and Faces', () => {
    const p = page();
    const target = new Element();
    const observations = [
        { name: 'collectionSuffix', value: '', source: 'program-suffix' },
        { name: 'postscript', value: p.hostile, source: 'collection-summary', nameId: 6 },
        { name: 'typographicStyle', value: null, source: 'inventory-face', missingReason: 'missing-field', nameId: 17 },
        { name: 'originalName', value: 'Demo', source: 'inventory-file' },
        { name: 'family', value: 'Demo', source: 'inventory-face', nameId: 1, faceIndex: 0 }
    ];
    const fields = [...observations, ...observations.map(field => ({ ...field })),
        { name: 'family', value: 'Demo', source: 'inventory-face', nameId: 1, faceIndex: 1 },
        { name: 'family', value: 'Other', source: 'inventory-face', nameId: 1, faceIndex: 2 },
        { name: 'family', value: 'Demo', source: 'collection-summary', nameId: 1 },
        { name: 'family', value: 'Demo', source: 'inventory-face', nameId: 16, faceIndex: 0 }
    ];
    const original = JSON.stringify(fields);
    p.context.renderNamingEvidence(target, { namingEvidence: { fields, selections: [] } });
    const rows = target.children.filter(row => row.children[0].textContent.startsWith('{'));
    assert.deepEqual(rows.map(row => row.children[0].textContent), ['{collectionSuffix}', '{postscript}', '{typographicStyle}', '{originalName}', '{family}']);
    for (const row of rows.slice(0, 4)) assert.equal(row.children[1].textContent.split('\n\n').length, 1);
    const family = rows.at(-1).children[1].textContent;
    assert.equal(family.split('\n\n').length, 5);
    for (const value of ['FaceIndex 0', 'FaceIndex 1', 'FaceIndex 2', 'Name ID 16', 'Other', 'Collection summary']) {
        assert.ok(family.includes(value), `Missing distinct evidence: ${value}`);
    }
    assert.ok(allText(target).includes(p.hostile));
    assert.equal(JSON.stringify(fields), original, 'Saved evidence must remain intact');
    const empty = new Element();
    p.context.renderNamingEvidence(empty, { namingEvidence: { fields: [
        { name: 'styleSuffix', value: '', source: 'program-suffix' },
        { name: 'style', value: null, source: 'inventory-face', missingReason: 'missing-field', nameId: 2 }
    ] } });
    assert.ok(allText(empty).includes('Empty string'));
    assert.ok(!empty.children.find(row => row.children[0].textContent === '{style}').children[1].textContent.includes('Empty string'));
});

test('selection evidence replaces expression branch positions', () => {
    const p = page();
    p.context.fontManagementState.locale = 'zh';
    const target = new Element();
    const selections = [
        { faceIndex: 0, kind: 'typographic-pair', detail: null },
        { faceIndex: 0, kind: 'typographic-pair', detail: null },
        { faceIndex: 1, kind: 'family-only', detail: 'style=invalid-unicode' },
        { faceIndex: null, kind: 'collection-summary', detail: p.hostile }
    ];
    const original = JSON.stringify(selections);
    p.context.renderNamingEvidence(target, { namingEvidence: { fields: [], selections } });
    const rendered = allText(target);
    for (const value of ['排印名称对', '缺少样式', '集合汇总', 'FaceIndex 1', '无效 Unicode', p.hostile]) assert.ok(rendered.includes(value), value);
    assert.equal((rendered.match(/排印名称对/g) || []).length, 1);
    assert.ok(!rendered.includes('字符位置') && !rendered.includes('分支'));
    assert.equal(JSON.stringify(selections), original);
});


test('normalize submits context and identifiers; rollback groups selected source rows by execution batch', async () => {
    const p = page();
    await p.context.loadFontRename();
    p.context.fontManagementState.renameFileIds.add('current:0');
    await p.document.querySelector('#NormalizeSelectedButton').fire('click');
    assert.deepEqual(p.posts[0], { path: 'operations/normalize-names', body: { generationId: 3, analysisBatchId: 2, ruleFingerprint: 'rules', selectedFileIds: [7], idempotencyKey: 'retry-key' } });
    p.routes['rename/items'] = { current: null, blockReason: 'scan required', items: [22, 23].map(batchId => ({ key: 'batch:' + batchId, maintenanceBatchId: batchId, generationId: 3, fileId: 7, canExecute: false, canRollback: true, item: { fileId: 7, oldPath: 'old.ttf', newPath: 'target.ttf', status: 'Renamed', sha256: 'aa' } })), totalCount: 2 };
    await p.document.querySelector('#RenameStatus-renamed').fire('click');
    p.context.fontManagementState.renameFileIds.add('batch:22');
    p.context.fontManagementState.renameFileIds.add('batch:23');
    await p.document.querySelector('#RollbackSelectedButton').fire('click');
    assert.deepEqual(p.posts.slice(1).map(post => post.body.batchId), [22, 23]);
    assert.ok(p.posts.slice(1).every(post => post.path === 'operations/rename-rollback'));
});

test('replacement report selects whole files and loads group evidence inside the same card', async () => {
    const p = page({
        reports: { items: [{
            analysisBatchId: 7, action: 1, relationshipKind: 1,
            replacement: { groupId: 5, reclaimableBytes: 2048, relationshipKinds: [1], files: [
                { fileId: 1, path: 'keep.ttf', faceCount: 2, decision: 0, reasons: [{ code: 'quality', replacementFileId: null, text: 'Selected by quality and deterministic tie-breaks.' }] },
                { fileId: 2, path: '<img src=x onerror=alert(1)>', faceCount: 2, decision: 1, reasons: [{ code: 'directReplacement', replacementFileId: 1, text: 'Directly replaced by retained file 1.' }] }
            ] }
        }], totalCount: 1, page: 1 },
        'analysis-batches/7/groups/5': { group: { id: 5, members: [] }, pairs: [], hardConstraints: [], skipReasons: [] }
    });
    p.context.fontManagementState.analysisBatchId = 7;
    await p.context.loadAnalysisReports();
    const card = p.document.querySelector('#analysis-report-rows').children[0];
    const checkboxes = descendants(card).filter(element => element.type === 'checkbox');
    assert.equal(checkboxes.length, 1, 'Only verified quarantine files can be selected');
    assert.ok(allText(card).includes('keep.ttf'));
    assert.ok(allText(card).includes(p.hostile));
    checkboxes[0].checked = true;
    checkboxes[0].fire('change');
    assert.deepEqual(Array.from(p.context.fontManagementState.selectedFileIds), [2]);
    assert.ok(allText(p.document.querySelector('#ReportSelectionStatus')).includes('1'));
    const disclosure = descendants(card).find(element => element.tagName === 'details');
    assert.ok(!p.gets.includes('analysis-batches/7/groups/5'), 'Evidence should load on demand');
    disclosure.open = true;
    disclosure.fire('toggle');
    await new Promise(resolve => setImmediate(resolve));
    assert.ok(p.gets.includes('analysis-batches/7/groups/5'));
    assert.ok(allText(disclosure).includes('5'));
    disclosure.open = false;
    disclosure.fire('toggle');
    disclosure.open = true;
    disclosure.fire('toggle');
    await new Promise(resolve => setImmediate(resolve));
    assert.equal(p.gets.filter(path => path === 'analysis-batches/7/groups/5').length, 1);
    p.document.querySelector('#ClearReportSelectionButton').fire('click');
    assert.equal(checkboxes[0].checked, false);
    assert.equal(p.document.querySelector('#QuarantineSelectedButton').disabled, true);
    const selectPlan = descendants(card).find(element => element.attributes.has('data-report-plan-files'));
    selectPlan.fire('click');
    assert.equal(checkboxes[0].checked, true);
    assert.deepEqual(Array.from(p.context.fontManagementState.selectedFileIds), [2]);
    selectPlan.fire('click');
    assert.equal(checkboxes[0].checked, false);
});

test('saves naming rules only after server validation and writes all three settings', async () => {
    const p = page({ 'POST rename/templates/validate': { errors: [{ field: 'fileNameTemplate', code: 'unknown-field', offset: 1 }], defaultFileNameTemplate: defaultTemplate } });
    p.document.querySelector('#txtFontFileNameTemplate').value = '{bad}';
    await p.document.querySelector('#AssSubsetterConfigForm').fire('submit');
    assert.equal(p.updates.length, 0);
    assert.ok(allText(p.document.querySelector('#FontNamingValidation')).includes('Unknown field'));
    const good = page();
    good.document.querySelector('#txtFontFileNameTemplate').value = '{fullName}';
    good.document.querySelector('#txtFontFolderTemplate').value = '{manufacturer}/{family}';
    good.document.querySelector('#chkRemoveEmptyFontDirectories').checked = true;
    await good.document.querySelector('#AssSubsetterConfigForm').fire('submit');
    assert.equal(good.updates.length, 1);
    assert.equal(good.updates[0].FontFileNameTemplate, '{fullName}');
    assert.equal(good.updates[0].FontFolderTemplate, '{manufacturer}/{family}');
    assert.equal(good.updates[0].RemoveEmptyFontDirectories, true);
    assert.deepEqual(good.posts.map(post => post.path), ['rename/templates/validate']);
});

test('scheduled font maintenance settings load defaults for older configurations', async () => {
    const p = page();
    await p.document.querySelector('#AssSubsetterConfigPage').fire('pageshow');

    assert.equal(p.document.querySelector('#EnableScheduledFontAnalysis').checked, true);
    assert.equal(p.document.querySelector('#EnableScheduledFontQuarantine').checked, false);
    assert.equal(p.document.querySelector('#EnableScheduledFontRenaming').checked, false);
    assert.equal(p.document.querySelector('#FontInventoryScanConcurrency').value, 4);
    assert.equal(p.document.querySelector('#FontDeepAnalysisConcurrency').value, 2);
});

test('scheduled font maintenance settings persist when saved', async () => {
    const p = page({ config: {
        FontFileNameTemplate: '{fullName}',
        EnableScheduledFontAnalysis: false,
        EnableScheduledFontQuarantine: true,
        EnableScheduledFontRenaming: true,
        FontInventoryScanConcurrency: 6,
        FontDeepAnalysisConcurrency: 8
    } });
    await p.document.querySelector('#AssSubsetterConfigPage').fire('pageshow');

    const analysis = p.document.querySelector('#EnableScheduledFontAnalysis');
    const quarantine = p.document.querySelector('#EnableScheduledFontQuarantine');
    const renaming = p.document.querySelector('#EnableScheduledFontRenaming');
    const scanConcurrency = p.document.querySelector('#FontInventoryScanConcurrency');
    const concurrency = p.document.querySelector('#FontDeepAnalysisConcurrency');
    assert.equal(analysis.checked, false);
    assert.equal(quarantine.checked, true);
    assert.equal(renaming.checked, true);
    assert.equal(scanConcurrency.value, 6);
    assert.equal(concurrency.value, 8);

    analysis.checked = true;
    quarantine.checked = false;
    renaming.checked = false;
    scanConcurrency.value = '3';
    concurrency.value = '1';
    await p.document.querySelector('#AssSubsetterConfigForm').fire('submit');

    assert.equal(p.updates[0].EnableScheduledFontAnalysis, true);
    assert.equal(p.updates[0].EnableScheduledFontQuarantine, false);
    assert.equal(p.updates[0].EnableScheduledFontRenaming, false);
    assert.equal(p.updates[0].FontInventoryScanConcurrency, 3);
    assert.equal(p.updates[0].FontDeepAnalysisConcurrency, 1);
});

test('reset copies the canonical versioned default without rewriting configured templates on load', async () => {
    const p = page({ 'POST rename/templates/validate': { errors: [], defaultFileNameTemplate: defaultTemplate } });
    await p.document.querySelector('#AssSubsetterConfigPage').fire('pageshow');
    assert.equal(p.document.querySelector('#txtFontFileNameTemplate').value, '{fullName}');
    await p.document.querySelector('#ResetFontNameTemplateButton').fire('click');
    assert.equal(p.document.querySelector('#txtFontFileNameTemplate').value, defaultTemplate);
    assert.equal(p.updates.length, 0);
});

test('blocked current analysis disables execution and clears source selections while retaining history', async () => {
    const p = page();
    await p.context.loadFontRename();
    p.context.fontManagementState.renameFileIds.add('current:0');
    p.routes['rename/items'] = { current: null, blockReason: 'directory policy changed', items: [], totalCount: 0 };
    await p.context.loadFontRename();
    assert.equal(p.context.fontManagementState.renameFileIds.size, 0);
    assert.equal(p.document.querySelector('#NormalizeSelectedButton').disabled, true);
    assert.ok(allText(p.document.querySelector('#RenameContextValidity')).includes('directory policy changed'));
});

test('ordinary reload is read-only', async () => {
    const p = page();
    await p.context.loadFontRename();
    assert.deepEqual(p.posts, []);
    assert.deepEqual(p.gets, ['rename/items']);
});

test('explicit refresh posts durable work, immediately shows pending, and polls ready database pages', async () => {
    const p = page({ 'POST operations/refresh-rename-candidates': { id: 10, status: 0 } });
    p.context.fontManagementState.activeView = 'rename';
    const ready = p.routes['rename/items'];
    p.routes['rename/items'] = { ...ready, current: null, candidateState: { status: 'pending', operationRequestId: 10 }, items: [], totalCount: 0 };
    await p.document.querySelector('#RefreshRenameCandidatesButton').fire('click');
    assert.deepEqual(p.posts.map(post => post.path), ['operations/refresh-rename-candidates']);
    assert.equal(p.posts[0].body.idempotencyKey, 'retry-key');
    assert.ok(p.authorizations[0].includes('test-token'));
    assert.match(allText(p.document.querySelector('#RenameContextValidity')), /Waiting/);
    assert.doesNotMatch(allText(p.document.querySelector('#FontRenameState')), /Loading/);
    assert.equal(p.document.querySelector('#NormalizeSelectedButton').disabled, true);
    assert.equal(p.timers.size, 1);
    p.routes['rename/items'] = ready;
    await p.tick();
    assert.equal(p.timers.size, 0);
    assert.equal(p.context.fontManagementState.renameCurrent, true);
    assert.equal(p.gets.filter(path => path === 'rename/items').length, 2);
});

test('running candidates disable selection and failed candidates show reason with explicit retry', async () => {
    const p = page();
    p.context.fontManagementState.activeView = 'rename';
    const ready = p.routes['rename/items'];
    p.routes['rename/items'] = { ...ready, current: null, candidateState: { status: 'running' } };
    await p.context.loadFontRename();
    assert.equal(p.document.querySelector('#FontRenameRows').children[0].children[0].getAttribute('aria-disabled'), 'true');
    assert.match(allText(p.document.querySelector('#RenameContextValidity')), /Generating/);
    p.routes['rename/items'] = { ...ready, current: null, candidateState: { status: 'failed', error: p.hostile } };
    await p.tick();
    assert.match(allText(p.document.querySelector('#RenameContextValidity')), /failed/i);
    assert.ok(allText(p.document.querySelector('#RenameContextValidity')).includes(p.hostile));
    assert.equal(p.document.querySelector('#RefreshRenameCandidatesButton').disabled, false);
    assert.equal(p.timers.size, 0);
});

test('stale configuration response keeps polling through pending to ready', async () => {
    const p = page();
    p.context.fontManagementState.activeView = 'rename';
    const ready = p.routes['rename/items'];
    p.routes['rename/items'] = { ...ready, current: null, candidateState: { status: 'stale' }, items: [], totalCount: 0 };
    await p.context.loadFontRename();
    assert.equal(p.timers.size, 1);
    p.routes['rename/items'] = { ...ready, current: null, candidateState: { status: 'pending' }, items: [], totalCount: 0 };
    await p.tick();
    assert.equal(p.timers.size, 1);
    p.routes['rename/items'] = ready;
    await p.tick();
    assert.equal(p.timers.size, 0);
    assert.equal(p.context.fontManagementState.renameCurrent, true);
    assert.deepEqual(p.posts, []);
});

test('leaving cancels only the page GET and timer while accepted work persists', async () => {
    const p = page({ 'POST operations/refresh-rename-candidates': { id: 10, status: 0 } });
    p.context.fontManagementState.activeView = 'rename';
    const ready = p.routes['rename/items'];
    p.routes['rename/items'] = { ...ready, current: null, candidateState: { status: 'pending' }, items: [], totalCount: 0 };
    await p.context.queueRenameCandidateRefresh();
    let resolve;
    p.routes['rename/items'] = () => new Promise(done => { resolve = done; });
    const pending = p.context.loadFontRename();
    await new Promise(done => setImmediate(done));
    const request = p.fetches.at(-1);
    await p.document.querySelector('#AssSubsetterConfigPage').fire('pagehide');
    assert.equal(request.options.signal.aborted, true);
    assert.equal(p.timers.size, 0);
    resolve(ready);
    await pending;
    assert.equal(p.context.fontManagementState.renameContext, null);
    assert.deepEqual(p.posts.map(post => post.path), ['operations/refresh-rename-candidates']);
});

test('failed refresh acceptance retries with the original key and keeps generation errors separate', async () => {
    let fail = true;
    const p = page({ 'POST operations/refresh-rename-candidates': () => {
        if (fail) throw new Error('network interrupted');
        return { id: 10, status: 0 };
    } });
    p.context.fontManagementState.activeView = 'rename';
    await p.context.loadFontRename();
    await p.context.queueRenameCandidateRefresh();
    assert.match(allText(p.document.querySelector('#FontOperationStatus')), /network interrupted/);
    assert.equal(p.document.querySelector('#RefreshRenameCandidatesButton').disabled, false);
    assert.equal(p.context.fontManagementState.renameCandidateState.status, 'ready');
    fail = false;
    await p.context.queueRenameCandidateRefresh();
    assert.equal(p.posts[0].body.idempotencyKey, p.posts[1].body.idempotencyKey);
});

test('missing compatible analysis stops polling and disables explicit refresh', async () => {
    const p = page({ 'rename/items': { current: null, candidateState: null, canRefreshCandidates: false, blockReason: 'A complete current font analysis is required.', items: [], totalCount: 0 } });
    p.context.fontManagementState.activeView = 'rename';
    await p.context.loadFontRename();
    assert.equal(p.document.querySelector('#RefreshRenameCandidatesButton').disabled, true);
    assert.equal(p.timers.size, 0);
});

test('directory warning stays separate from successful file outcome and loads only on expansion', async () => {
    const p = page({ 'rename/batches/22/directories': [{ path: '/fonts/old/hidden', status: 'Warning', error: '<img src=x>' }] });
    p.routes['rename/items'].items = [{ key: 'history', maintenanceBatchId: 22, generationId: 3, fileId: 7, canExecute: false, canRollback: true, item: { fileId: 7, oldPath: 'old.ttf', newPath: 'new.ttf', status: 'Renamed', sha256: 'aa' } }];
    await p.document.querySelector('#RenameStatus-renamed').fire('click');
    assert.ok(!p.gets.includes('rename/batches/22/directories'));
    const disclosure = p.document.querySelector('#FontRenameRows').children[0].children.at(-1);
    disclosure.open = true;
    await disclosure.fire('toggle');
    await new Promise(resolve => setImmediate(resolve));
    assert.ok(allText(disclosure).includes('/fonts/old/hidden'));
    assert.ok(allText(disclosure).includes('<img src=x>'));
    assert.ok(allText(p.document.querySelector('#FontRenameRows')).includes('Renamed'));
});

test('rename statuses and pagination request bounded server pages and clear previous page selections', async () => {
    const p = page();
    p.context.fontManagementState.pageSize = 1;
    p.routes['rename/items'].items = p.routes['rename/items'].items.slice(0, 1);
    await p.context.loadFontRename();
    p.context.fontManagementState.renameFileIds.add('current:0');
    await p.document.querySelector('#RenameItemsNextPage').fire('click');
    assert.equal(p.queries.at(-1).query.page, 2);
    assert.equal(p.queries.at(-1).query.pageSize, 1);
    assert.equal(p.context.fontManagementState.renameFileIds.size, 0);
    await p.document.querySelector('#RenameStatus-failed').fire('click');
    assert.equal(p.queries.at(-1).query.status, 'failed');
    assert.equal(p.queries.at(-1).query.page, 1);
});

test('folder validation locates the backend field', async () => {
    const p = page({ 'POST rename/templates/validate': { errors: [{ field: 'FontFolderTemplate', code: 'unknown-field', offset: 3 }], defaultFileNameTemplate: '{fullName}' } });
    await p.document.querySelector('#AssSubsetterConfigForm').fire('submit');
    assert.equal(p.document.querySelector('#txtFontFolderTemplate').focused, true);
    assert.equal(p.document.querySelector('#txtFontFolderTemplate').selectionStart, 3);
});

test('current rules show whether empty-directory cleanup is enabled', async () => {
    const p = page();
    p.routes['rename/items'].current.rules.removeEmptyDirectories = true;
    await p.context.loadFontRename();
    assert.ok(allText(p.document.querySelector('#RenameRulesValues')).includes('Yes'));
});

test('font writes use Jellyfin authorization accepted by the deployed server', async () => {
    const p = page();
    await p.context.validateNamingRules();
    assert.deepEqual(p.authorizations, ['MediaBrowser Token="test-token"']);
});


test('help uses every server field and only text formatting operations', async () => {
    const p = page();
    await p.context.validateNamingRules();
    for (const locale of ['zh', 'en']) {
        p.context.fontManagementState.locale = locale;
        p.context.renderNamingHelp();
        const help = allText(p.document.querySelector('#FontNamingHelpContent'));
        for (const field of catalog) assert.ok(help.includes('{' + field.name + '}'), field.name);
        assert.ok(help.includes('{upper(family)}') && help.includes('{lower(style)}'));
        for (const removed of ['isCollection', 'resolvedName', 'faces(expression)', 'has(', '?:', '??']) assert.ok(!help.includes(removed), removed);
    }
    assert.equal(p.posts.at(-1).body.formatVersion, 2);
});
test('help enumerates the server catalog even on a validation error', async () => {
    const p = page({ 'POST rename/templates/validate': { errors: [{field:'FontFileNameTemplate',code:'unknown-field',offset:3}], fields: [{name:'originalName',missingBehavior:'skip',isSuffix:false}] } });
    assert.equal(await p.context.validateNamingRules(), false);
    const help = allText(p.document.querySelector('#FontNamingHelpContent'));
    assert.ok(help.includes('{originalName}'));
    assert.ok(!p.document.querySelector('#FontNamingHelpContent').children.some(row => row.children[0].textContent === '{family}'));
});
test('evidence groups values while preserving missing reasons and distinct Faces', () => {
    const p = page();
    const target = new Element();
    const fields = [
        {name:'style',value:null,source:p.hostile,faceIndex:0,nameId:2,missingReason:'invalid-unicode'},
        {name:'style',value:null,source:p.hostile,faceIndex:0,nameId:2,missingReason:'missing-field'},
        {name:'style',value:null,source:p.hostile,faceIndex:1,nameId:2,missingReason:'invalid-unicode'},
        {name:'version',value:'',source:'collection-summary',missingReason:'inconsistent-face-field'},
        {name:'collectionSuffix',value:'',source:'program-suffix',missingReason:null}
    ];
    const original = JSON.stringify(fields);
    p.context.renderNamingEvidence(target, {namingEvidence:{fields:[...fields,...fields],selections:[]}});
    const row = target.children.find(row => row.children[0].textContent === '{style}');
    assert.equal(row.children[1].textContent.split('\n\n').length, 3);
    for (const value of ['Invalid Unicode','Missing field','FaceIndex 1',p.hostile,'Intentionally empty','Inconsistent face field']) assert.ok(allText(target).includes(value), value);
    assert.equal(JSON.stringify(fields), original);
});


test('late old status response cannot overwrite current rows, context or selection', async () => {
    let resolveOld;
    const p = page();
    const current = p.routes['rename/items'];
    p.routes['rename/items'] = query => query.status === 'pending' ? new Promise(resolve => { resolveOld = resolve; }) : { current: null, items: [{ key: 'failed', fileId: 8, canExecute: false, canRollback: false, item: { fileId: 8, oldPath: 'failed.ttf', status: 'FailedIo', error: 'denied' } }], totalCount: 1 };
    const oldRead = p.context.loadFontRename();
    await p.document.querySelector('#RenameStatus-failed').fire('click');
    resolveOld(current);
    await oldRead;
    assert.equal(p.context.fontManagementState.renameStatus, 'failed');
    assert.equal(p.context.fontManagementState.renameRows[0].key, 'failed');
    assert.equal(p.context.fontManagementState.renameContext, null);
    assert.ok(allText(p.document.querySelector('#FontRenameRows')).includes('denied'));
});

test('old syntax focuses original input and prevents save without rewriting on load', async () => {
    const old = '  {resolvedName}';
    const response = { errors: [{ field: 'FontFileNameTemplate', code: 'unknown-field', offset: 3 }] };
    const p = page({ config: { FontFileNameTemplate: old }, 'POST rename/templates/validate': response });
    await p.document.querySelector('#AssSubsetterConfigPage').fire('pageshow');
    const input = p.document.querySelector('#txtFontFileNameTemplate');
    assert.equal(input.value, old);
    assert.equal(input.selectionStart, 3);
    await p.document.querySelector('#AssSubsetterConfigForm').fire('submit');
    assert.equal(p.updates.length, 0);
    response.errors = [];
    await p.document.querySelector('#ResetFontNameTemplateButton').fire('click');
    assert.equal(input.value, defaultTemplate);
    assert.equal(p.posts.at(-1).body.fileNameTemplate, defaultTemplate);
    assert.equal(p.posts.at(-1).body.formatVersion, 2);
    await p.document.querySelector('#CopyDefaultFontNameTemplateButton').fire('click');
    assert.equal(p.document.querySelector('#DefaultFontNameTemplate').value, defaultTemplate);
});

test('saving rules invalidates pending reads and selections before refreshed candidates arrive', async () => {
    const p = page();
    await p.context.loadFontRename();
    p.context.fontManagementState.renameFileIds.add('current:0');
    let resolveOld;
    const result = p.routes['rename/items'];
    p.routes['rename/items'] = () => new Promise(resolve => { resolveOld = resolve; });
    const pending = p.context.loadFontRename();
    await p.document.querySelector('#AssSubsetterConfigPage').fire('pageshow');
    await p.document.querySelector('#AssSubsetterConfigForm').fire('submit');
    resolveOld(result);
    await pending;
    assert.equal(p.context.fontManagementState.renameContext, null);
    assert.equal(p.context.fontManagementState.renameFileIds.size, 0);
    assert.equal(p.document.querySelector('#NormalizeSelectedButton').disabled, true);
});

test('overview distinguishes unchanged and changed scans and explains stale source generations', async () => {
    for (const changed of [false, true]) {
        const p = page({ overview: { publishedGenerationId: 7, latestAnalysis: { id: 9, generationId: 5, status: 'Complete', isCurrent: false, staleReasons: ['generation-superseded', 'directory-policy-changed'] }, lastScan: { generationId: 7, analysisBatchId: 9, changed, changeReasons: changed ? ['files-changed'] : [] } } });
        await p.context.loadFontOverview();
        const text = allText(p.document.querySelector('#FontOverviewValues'));
        assert.ok(text.includes(changed ? 'new generation and analysis published' : 'unchanged, generation and analysis reused'));
        assert.ok(text.includes('Source generation superseded'));
        assert.ok(text.includes('Directory policy changed'));
    }
});


test('overview uses one API read to render inventory, database health and performance', async () => {
    const p = page({ overview: {
        publishedGenerationId: 31,
        databaseHealth: { schemaVersion: 7, journalMode: 'wal', size: 4096, publishedGenerationId: 31, recoveredCorruptDatabasePath: '<backup>', checkedUtc: '2026-10-07T00:00:00Z' },
        phaseTimings: [{ phase: 'inventory-scan', duration: '00:00:01', itemCount: 12, reusedCount: 9, recordedUtc: '2026-10-07T00:00:00Z' }]
    } });
    await p.context.loadActiveFontView();
    const text = allText(p.document.querySelector('#FontDatabaseValues'));
    assert.deepEqual(p.gets, ['overview']);
    assert.ok(text.includes('wal'));
    assert.ok(text.includes('<backup>'));
    assert.ok(allText(p.document.querySelector('#FontOverviewValues')).includes('31'));
    assert.equal(p.document.querySelector('#FontPerformanceRows').children.length, 1);
    assert.ok(allText(p.document.querySelector('#FontPerformanceRows')).includes('12'));
    assert.ok(allText(p.document.querySelector('#FontPerformanceRows')).includes('9'));
    const inventoryLabels = descendants(p.document.querySelector('#FontOverviewValues')).filter(element => element.tagName === 'dt').map(element => element.textContent);
    const healthLabels = descendants(p.document.querySelector('#FontDatabaseValues')).filter(element => element.tagName === 'dt').map(element => element.textContent);
    assert.ok(inventoryLabels.every(label => !healthLabels.includes(label)), 'Each metric appears in only one overview section');
    assert.equal(p.posts.length, 0);
});

test('rename cards select from header and paths, highlight selection, and preserve it on rerender without checkboxes', async () => {
    const p = page();
    await p.context.loadFontRename();
    let card = p.document.querySelector('#FontRenameRows').children[0];
    let header = card.children[0];
    assert.equal(descendants(card).filter(element => element.type === 'checkbox').length, 0);
    assert.equal(card.getAttribute('role'), undefined, 'The card holds disclosures, so it is not itself a button');
    assert.equal(header.getAttribute('role'), 'button');
    assert.ok(!descendants(header).some(element => element.tagName === 'details' || element.tagName === 'summary'));
    assert.equal(header.getAttribute('aria-pressed'), 'false');
    assert.equal(header.tabIndex, 0);
    header.children[0].fire('click');
    assert.ok(p.context.fontManagementState.renameFileIds.has('current:0'));
    assert.equal(header.getAttribute('aria-pressed'), 'true');
    assert.ok(card.className.includes('fontRenameCard--selected'));
    p.context.renderRenameItems(p.context.fontManagementState.renameRows);
    card = p.document.querySelector('#FontRenameRows').children[0];
    header = card.children[0];
    assert.equal(header.getAttribute('aria-pressed'), 'true');
    card.children[1].children[0].fire('click');
    assert.equal(p.context.fontManagementState.renameFileIds.size, 0);
    assert.equal(header.getAttribute('aria-pressed'), 'false');
    assert.ok(!card.className.includes('fontRenameCard--selected'));
    header.fire('keydown', { key: 'Enter' });
    assert.ok(p.context.fontManagementState.renameFileIds.has('current:0'));
    header.fire('keydown', { key: ' ' });
    assert.equal(p.context.fontManagementState.renameFileIds.size, 0);
});

test('naming disclosure summary does not select the card or intercept its keyboard toggle', async () => {
    const p = page();
    await p.context.loadFontRename();
    const card = p.document.querySelector('#FontRenameRows').children[0];
    const summary = descendants(card).find(element => element.tagName === 'summary');
    assert.ok(summary);
    summary.fire('click');
    let prevented = false;
    summary.fire('keydown', { key: 'Enter', preventDefault() { prevented = true; } });
    summary.fire('keydown', { key: ' ', preventDefault() { prevented = true; } });
    assert.equal(prevented, false, 'Disclosure keeps its native keyboard behavior');
    assert.equal(p.context.fontManagementState.renameFileIds.size, 0);
    card.fire('click');
    summary.fire('click');
    assert.ok(p.context.fontManagementState.renameFileIds.has('current:0'));
});

test('whole-card selection rejects skipped, expired and busy rows while allowing rollback history', async () => {
    const p = page();
    await p.context.loadFontRename();
    const skipped = p.document.querySelector('#FontRenameRows').children[1];
    assert.equal(skipped.children[0].getAttribute('aria-disabled'), 'true');
    skipped.fire('click');
    skipped.children[0].fire('keydown', { key: 'Enter' });
    assert.equal(p.context.fontManagementState.renameFileIds.size, 0);
    p.context.fontManagementState.renameCurrent = false;
    p.context.renderRenameItems(p.context.fontManagementState.renameRows);
    p.document.querySelector('#FontRenameRows').children[0].fire('click');
    assert.equal(p.context.fontManagementState.renameFileIds.size, 0);
    const row = { ...p.context.fontManagementState.renameRows[0], canExecute: false, canRollback: true };
    p.context.renderRenameItems([row]);
    p.document.querySelector('#FontRenameRows').children[0].fire('click');
    assert.ok(p.context.fontManagementState.renameFileIds.has(row.key));
    p.context.fontManagementState.renameFileIds.clear();
    for (const status of ['pending', 'running']) {
        p.context.fontManagementState.renameCandidateState = { status };
        p.context.renderRenameItems([row]);
        const busy = p.document.querySelector('#FontRenameRows').children[0];
        busy.fire('click');
        busy.children[0].fire('keydown', { key: 'Enter' });
        assert.equal(p.context.fontManagementState.renameFileIds.size, 0);
    }
});

test('a pending rename held back by a quarantined copy cannot be selected and says why in both languages', async () => {
    const p = page();
    await p.context.loadFontRename();
    const row = { ...p.context.fontManagementState.renameRows[0], canExecute: false, item: { ...p.context.fontManagementState.renameRows[0].item, error: 'retained-replacement' } };
    for (const [locale, reason] of [['en', /Error: A quarantined font still names this file as its replacement/], ['zh', /隔离区中的字体仍以此文件作为替代/]]) {
        p.context.fontManagementState.locale = locale;
        p.context.renderRenameItems([row]);
        const card = p.document.querySelector('#FontRenameRows').children[0];
        assert.match(allText(card), reason);
        card.fire('click');
        assert.equal(card.children[0].getAttribute('aria-disabled'), 'true');
        assert.equal(p.context.fontManagementState.renameFileIds.size, 0);
    }
});

test('a followed operation is read again after a failed read and is given up only after repeated failures', async () => {
    let answer = () => httpError(500, { error: 'server restarting' });
    const p = page({ 'operations/active': [{ id: 41, status: 1 }], 'operations/41': () => answer() });
    await p.view.fire('viewshow');
    const status = () => allText(p.document.querySelector('#FontOperationStatus'));
    for (let failure = 1; failure < 5; failure++) {
        await p.tick();
        assert.equal(p.timers.size, 1, 'Failed read ' + failure + ' is tried again');
        assert.ok(!status().includes('server restarting'));
    }
    assert.deepEqual([...p.delays.values()].slice(-1), [15000], 'Retries back off like ordinary polls');

    answer = () => ({ id: 41, status: 1 });
    await p.tick();
    answer = () => httpError(500, { error: 'server restarting' });
    for (let failure = 1; failure < 5; failure++) {
        await p.tick();
        assert.equal(p.timers.size, 1, 'A successful read starts the failure count again');
    }
    await p.tick();
    assert.equal(p.timers.size, 0);
    assert.match(status(), /Stopped following operation request #41 after repeated read failures: server restarting/);
    assert.match(status(), /#41: Running/);
});

test('naming evidence omits template version usage and labels every generation value in both languages', async () => {
    for (const locale of ['zh', 'en']) {
        const p = page();
        p.context.fontManagementState.locale = locale;
        await p.context.loadFontRename();
        const rules = p.document.querySelector('#RenameRulesValues');
        const card = p.document.querySelector('#FontRenameRows').children[0];
        const labels = [...descendants(rules), ...descendants(card)].filter(element => element.className === 'fontDetailLabel');
        assert.ok(labels.every(element => typeof element.textContent === 'string' && element.textContent.length > 0));
        const text = allText(card);
        assert.ok(text.toLowerCase().includes(locale === 'zh' ? '发布代次' : 'published generation'));
        assert.ok(!text.includes('文件名模板使用版本') && !text.includes('Filename template uses version'));
        assert.ok(text.includes('2.003'), 'The reliable font version remains available');
    }
});

test('skipped unclassifiable fonts show saved inspection causes as localized text', async () => {
    const causes = [
        ['Only legacy cmap encoding records are present; no Unicode mapping can be proven.', '只有旧式 cmap 编码记录'],
        ['The cmap format 4 glyph array reference lies outside the cmap table or past 64 KiB of its subtable.', '字形引用超出 cmap 表'],
        ['Load verification failed: skia=Failed, harfbuzz=Unknown.', '加载校验未通过：Skia 渲染（未通过）、HarfBuzz 排版（无法验证）。'],
        ['Functional verification incomplete: layout=Failed.', '功能校验未完整通过：排版（未通过）。']
    ];
    for (const [inspectionError, expected] of causes) {
        const p = page();
        p.context.fontManagementState.locale = 'zh';
        const row = p.routes['rename/items'].items[1];
        row.item.error = 'unclassifiable-or-link';
        row.item.inspectionError = inspectionError;
        await p.context.loadFontRename();
        const text = allText(p.document.querySelector('#FontRenameRows').children[1]);
        assert.ok(text.includes('跳过原因'));
        assert.ok(text.includes(expected));
        assert.ok(!text.includes('存在链接'), 'A failed inspection must not imply a link was found');
    }
    const p = page();
    const row = p.routes['rename/items'].items[1];
    row.item.error = 'unclassifiable-or-link';
    row.item.inspectionError = p.hostile;
    await p.context.loadFontRename();
    assert.ok(allText(p.document.querySelector('#FontRenameRows').children[1]).includes(p.hostile));
});
const pagedViews = [
    { prefix: 'Report', route: 'reports', load: 'loadAnalysisReports', statePage: 'reportPage' },
    { prefix: 'Quarantine', route: 'quarantine/items', load: 'loadFontQuarantine', statePage: 'quarantinePage' },
    { prefix: 'RenameItems', route: 'rename/items', load: 'loadFontRename', statePage: 'renameItemPage' }
];

for (const view of pagedViews) {
    test(view.prefix + ' page dropdown jumps directly using bounded page size and preserves filters', async () => {
        const p = page();
        const initial = view.route === 'rename/items' ? p.routes[view.route] : { items: [] };
        p.routes[view.route] = query => ({ ...initial, page: query.page, pageSize: query.pageSize, totalCount: 401 });
        p.context.fontManagementState.pageSize = 999;
        p.context.fontManagementState.analysisBatchId = 7;
        p.context.fontManagementState.quarantineStatus = 'failed';
        p.context.fontManagementState.renameStatus = 'skipped';
        const filters = { '#ReportRelationshipFilter': 'strictFaceDuplicate', '#ReportUnclassifiableFilter': 'exclude', '#ReportDirectoryFilter': '/custom', '#ReportTechnologyFilter': 'TrueType', '#ReportActionFilter': 'quarantineCandidate' };
        for (const [selector, value] of Object.entries(filters)) p.document.querySelector(selector).value = value;
        if (view.prefix === 'Report') await p.document.querySelector('#ReportApplyFilters').fire('click');
        else await p.context[view.load]();
        const select = p.document.querySelector('#' + view.prefix + 'PageSelect');
        assert.deepEqual(select.options.map(option => option.value), ['1', '2', '3']);
        assert.deepEqual(select.options.map(option => option.textContent), ['Page 1', 'Page 2', 'Page 3']);
        assert.equal(select.value, '1');
        assert.equal(select.disabled, false);
        p.context.fontManagementState.renameFileIds.add('current:0');
        select.value = '3';
        await select.fire('change');
        const request = p.queries.at(-1);
        assert.equal(request.route, view.route);
        assert.equal(request.query.page, 3);
        assert.equal(request.query.pageSize, 200);
        if (view.prefix === 'Report') {
            assert.equal(request.query.analysisBatchId, 7);
            assert.equal(request.query.directory, '/custom');
            assert.equal(request.query.relationship, 'strictFaceDuplicate');
            assert.equal(request.query.unclassifiable, 'exclude');
            assert.equal(request.query.technology, 'TrueType');
            assert.equal(request.query.action, 'quarantineCandidate');
        } else {
            assert.equal(request.query.status, view.prefix === 'Quarantine' ? 'failed' : 'skipped');
        }
        assert.equal(select.value, '3');
        assert.equal(p.document.querySelector('#' + view.prefix + 'PreviousPage').disabled, false);
        assert.equal(p.document.querySelector('#' + view.prefix + 'NextPage').disabled, true);
        if (view.prefix === 'RenameItems') assert.equal(p.context.fontManagementState.renameFileIds.size, 0);
        assert.equal(p.posts.length, 0);
    });
}

test('page dropdowns disable empty or single pages and reject invalid or redundant jumps', async () => {
    for (const view of pagedViews) {
        const p = page();
        const initial = view.route === 'rename/items' ? p.routes[view.route] : { items: [] };
        let totalCount = 0;
        p.routes[view.route] = query => ({ ...initial, page: query.page, totalCount });
        p.context.fontManagementState.analysisBatchId = 7;
        p.context.fontManagementState.locale = 'zh';
        const select = p.document.querySelector('#' + view.prefix + 'PageSelect');
        const next = p.document.querySelector('#' + view.prefix + 'NextPage');
        for (const total of [0, 1, 50]) {
            totalCount = total;
            await p.context[view.load]();
            assert.deepEqual(select.options.map(option => option.value), ['1']);
            assert.equal(select.options[0].textContent, '第 1 页');
            assert.equal(select.value, '1');
            assert.equal(select.disabled, true);
            assert.equal(next.disabled, true, 'A full last page has no next page');
            const singlePageReads = p.gets.length;
            await next.fire('click');
            assert.equal(p.gets.length, singlePageReads);
        }
        totalCount = 101;
        await p.context[view.load]();
        assert.equal(next.disabled, false);
        const reads = p.gets.length;
        for (const value of ['', '0', '-1', '4', '1.5', 'NaN', '1']) {
            select.value = value;
            await select.fire('change');
            assert.equal(p.gets.length, reads);
            assert.equal(p.context.fontManagementState[view.statePage], 1);
        }
    }
});

test('page dropdowns follow previous and next buttons and reset after filter or status changes', async () => {
    for (const view of pagedViews) {
        const p = page();
        const initial = view.route === 'rename/items' ? p.routes[view.route] : { items: [] };
        p.routes[view.route] = query => ({ ...initial, page: query.page, totalCount: 101 });
        p.context.fontManagementState.analysisBatchId = 7;
        await p.context[view.load]();
        const select = p.document.querySelector('#' + view.prefix + 'PageSelect');
        await p.document.querySelector('#' + view.prefix + 'NextPage').fire('click');
        await new Promise(resolve => setImmediate(resolve));
        assert.equal(select.value, '2');
        await p.document.querySelector('#' + view.prefix + 'PreviousPage').fire('click');
        await new Promise(resolve => setImmediate(resolve));
        assert.equal(select.value, '1');
        select.value = '3';
        await select.fire('change');
        const resetSelector = view.prefix === 'Report' ? '#ReportApplyFilters'
            : view.prefix === 'Quarantine' ? '#QuarantineFailedTab' : '#RenameStatus-skipped';
        await p.document.querySelector(resetSelector).fire('click');
        await new Promise(resolve => setImmediate(resolve));
        assert.equal(select.value, '1');
        assert.equal(p.queries.at(-1).query.page, 1);
    }
});

test('published markup has labeled jump controls and selection highlights outside the card', async () => {
    const html = await readFile(new URL('../../Jellyfin.Plugin.AssSubsetter/Configuration/configPage.html', import.meta.url), 'utf8');
    for (const view of pagedViews) {
        assert.ok(html.includes('id="' + view.prefix + 'PageSelect"'));
        assert.match(html, new RegExp('<label[^>]*>\\s*<span data-i18n="jumpToPage">[^<]+</span>\\s*<select id="' + view.prefix + 'PageSelect"'));
    }
    const selectedStyle = html.match(/\.fontRenameCard--selected\s*\{([^}]+)\}/)?.[1];
    assert.ok(selectedStyle);
    assert.match(selectedStyle, /outline:\s*2px solid/);
    assert.match(selectedStyle, /outline-offset:\s*2px/);
    assert.doesNotMatch(selectedStyle, /background|inset|border-color/);
});
test('rapid report page jumps keep the latest page when earlier reads complete or fail later', async () => {
    for (const olderFails of [false, true]) {
        const p = page({ reports: query => ({ items: [], page: query.page, totalCount: 101 }) });
        p.context.fontManagementState.analysisBatchId = 7;
        await p.context.loadAnalysisReports();
        let resolveOld;
        let rejectOld;
        p.routes.reports = query => query.page === 2 ? new Promise((resolve, reject) => { resolveOld = resolve; rejectOld = reject; })
            : { items: [], page: query.page, totalCount: 101 };
        const select = p.document.querySelector('#ReportPageSelect');
        select.value = '2';
        const oldRead = select.fire('change');
        select.value = '3';
        await select.fire('change');
        if (olderFails) rejectOld(new Error('outdated request failed'));
        else resolveOld({ items: [], page: 2, totalCount: 101 });
        await oldRead;
        assert.equal(select.value, '3');
        assert.equal(p.context.fontManagementState.reportPage, 3);
        assert.ok(!allText(p.document.querySelector('#FontReportState')).includes('outdated request failed'));
    }
});
test('database diagnostics and maintenance action belong to the single overview tab', async () => {
    const html = await readFile(new URL('../../Jellyfin.Plugin.AssSubsetter/Configuration/configPage.html', import.meta.url), 'utf8');
    const overview = html.match(/<section id="FontOverviewView"[\s\S]+?<\/section>/)?.[0];
    assert.ok(overview);
    for (const id of ['FontDatabaseHeading', 'FontDatabaseValues', 'FontPerformanceRows', 'RebuildDerivedDataButton']) {
        assert.ok(overview.includes('id="' + id + '"'));
    }
    assert.ok(!html.includes('id="FontDatabaseTab"'));
    assert.ok(!html.includes('data-font-view="database"'));
    assert.ok(!html.includes('id="FontDatabaseState"'), 'A single read has a single loading/error state');
});

test('overview explains scan change reasons and analysis validity instead of generic status cards', async () => {
    for (const locale of ['zh', 'en']) {
        for (const changed of [false, true]) {
            const p = page({ overview: {
                publishedGenerationId: 7,
                latestAnalysis: { id: 9, generationId: changed ? 5 : 7, isCurrent: !changed, staleReasons: changed ? ['generation-superseded'] : [] },
                lastScan: { generationId: 7, analysisBatchId: 9, changed, changeReasons: changed ? ['files-changed'] : [] },
                databaseHealth: { schemaVersion: 7, journalMode: 'wal', size: 4096 }
            } });
            p.context.fontManagementState.locale = locale;
            await p.context.loadFontOverview();
            const list = p.document.querySelector('#FontOverviewValues');
            const labels = descendants(list).filter(element => element.tagName === 'dt').map(element => element.textContent);
            const text = allText(list);
            assert.ok(!labels.includes(locale === 'zh' ? '状态' : 'Status'));
            assert.ok(labels.includes(locale === 'zh' ? '分析结论有效性' : 'Analysis Validity'));
            assert.equal(labels.includes(locale === 'zh' ? '上次扫描变更原因' : 'Last Scan Change Reasons'), changed);
            assert.ok(text.includes(locale === 'zh' ? changed ? '分析已过期' : '分析有效' : changed ? 'Analysis is stale' : 'Analysis is current'));
            assert.ok(!text.includes('预览') && !text.includes('preview') && !text.includes('Preview'));
            assert.ok(!text.includes(' ·  · '), 'Empty reason lists must not leave empty segments');
        }
    }
});

test('overview without analysis still shows database diagnostics and successful page state', async () => {
    const p = page({ overview: {
        publishedFileCount: 0, publishedFaceCount: 0, latestAnalysis: null,
        databaseHealth: { schemaVersion: 7, journalMode: 'wal', size: 4096 },
        phaseTimings: []
    } });
    await p.context.loadFontOverview();
    assert.equal(p.document.querySelector('#FontOverviewState').className, 'fontManagementState fontManagementState-ready');
    assert.equal(p.document.querySelector('#ExportAnalysisButton').disabled, true);
    assert.ok(allText(p.document.querySelector('#FontDatabaseValues')).includes('wal'));
    assert.equal(p.document.querySelector('#FontPerformanceRows').children.length, 1);
    assert.ok(allText(p.document.querySelector('#FontPerformanceRows')).includes('No records to display.'));
});

test('merged overview reports a failed read without extra requests or maintenance calls', async () => {
    const p = page({ overview: () => { throw new Error('overview unavailable'); } });
    await p.context.loadActiveFontView();
    assert.deepEqual(p.gets, ['overview']);
    assert.equal(p.posts.length, 0);
    assert.equal(p.document.querySelector('#FontOverviewState').className, 'fontManagementState fontManagementState-error');
    assert.ok(allText(p.document.querySelector('#FontOverviewState')).includes('overview unavailable'));
});

test('rebuild derived data refreshes all overview sections from the combined response', async () => {
    let reads = 0;
    const p = page({ overview: () => ({
        publishedGenerationId: ++reads,
        databaseHealth: { schemaVersion: reads, journalMode: 'wal', size: reads * 1024 },
        phaseTimings: [{ phase: 'inventory-scan', duration: '00:00:01', itemCount: reads, reusedCount: 0 }]
    }) });
    p.context.window.confirm = () => true;
    await p.context.loadFontOverview();
    await p.document.querySelector('#RebuildDerivedDataButton').fire('click');
    await new Promise(resolve => setImmediate(resolve));
    await new Promise(resolve => setImmediate(resolve));
    assert.deepEqual(p.gets, ['overview', 'overview']);
    assert.equal(p.posts.length, 1);
    assert.equal(p.posts[0].path, 'operations/rebuild-derived-data');
    assert.ok(allText(p.document.querySelector('#FontDatabaseValues')).includes('2.0 KiB'));
    assert.ok(allText(p.document.querySelector('#FontOverviewValues')).includes('2'));
    assert.ok(allText(p.document.querySelector('#FontPerformanceRows')).includes('2'));
});

test('each page element gets one controller with its own bindings, state and queries', async () => {
    const p = page({ overview: { publishedGenerationId: 41 } });
    const first = p.view;
    const controller = p.context.AssSubsetterConfigController;
    new controller(first, {});
    assert.equal(first.listenerCount('viewshow'), 1, 'The page found in the document is not bound twice');
    assert.equal(first.querySelector('#ClearReportSelectionButton').listenerCount('click'), 1);

    const second = createView();
    new controller(second, {});
    new controller(second, {});
    for (const name of ['viewshow', 'pageshow', 'viewhide', 'pagehide', 'viewdestroy']) assert.equal(second.listenerCount(name), 1, name);
    assert.equal(second.querySelector('#ClearReportSelectionButton').listenerCount('click'), 1);

    const other = p.pageApi(second);
    assert.notEqual(other.fontManagementState, p.context.fontManagementState);
    other.fontManagementState.selectedFileIds.add(4);
    p.context.fontManagementState.selectedFileIds.add(5);
    second.querySelector('#ClearReportSelectionButton').fire('click');
    assert.equal(other.fontManagementState.selectedFileIds.size, 0);
    assert.deepEqual([...p.context.fontManagementState.selectedFileIds], [5]);

    await other.loadFontOverview();
    assert.ok(allText(second.querySelector('#FontOverviewValues')).includes('41'));
    assert.equal(first.querySelector('#FontOverviewValues').children.length, 0, 'A page renders only into its own element');
});

test('hiding pauses every operation poll and read, showing resumes them, and destroying unbinds the page', async () => {
    let running = { id: 31, status: 1 };
    const p = page({
        'operations/active': [running],
        'operations/31': () => running,
        'operations/32': { id: 32, status: 1 },
        'POST operations/analyze': { id: 32, status: 0 }
    });
    await p.view.fire('viewshow');
    await p.view.fire('pageshow');
    assert.equal(p.gets.filter(path => path === 'operations/active').length, 1, 'viewshow and pageshow show the page once');
    assert.match(allText(p.document.querySelector('#FontOperationStatus')), /#31: Running/);
    assert.equal(p.timers.size, 1);
    assert.deepEqual([...p.delays.values()], [1500]);
    await p.tick();
    assert.deepEqual([...p.delays.values()].slice(-1), [3000], 'A running operation is read less often over time');

    p.document.querySelector('#AnalyzeFontsButton').fire('click');
    await new Promise(resolve => setImmediate(resolve));
    assert.equal(p.timers.size, 2, 'Queuing an operation keeps following the one already running');
    assert.match(allText(p.document.querySelector('#FontOperationStatus')), /#32: Pending/);
    assert.match(allText(p.document.querySelector('#FontOperationStatus')), /#31: Running/);

    p.routes.overview = () => new Promise(() => {});
    p.context.loadFontOverview();
    await new Promise(resolve => setImmediate(resolve));
    const read = p.fetches.at(-1);
    assert.equal(read.path, 'overview');
    await p.view.fire('viewhide');
    await p.view.fire('pagehide');
    assert.equal(p.timers.size, 0, 'A hidden page leaves no timers behind');
    assert.equal(read.options.signal.aborted, true, 'A hidden page cancels its reads');

    running = { id: 31, status: 2 };
    await p.view.fire('viewshow');
    assert.equal(p.gets.filter(path => path === 'operations/active').length, 2);
    assert.equal(p.timers.size, 2, 'Showing the page again resumes every operation it was following');
    assert.deepEqual([...p.delays.values()].slice(-2), [1500, 1500]);

    await p.view.fire('viewdestroy');
    assert.equal(p.timers.size, 0);
    for (const name of ['viewshow', 'pageshow', 'viewhide', 'pagehide', 'viewdestroy']) assert.equal(p.view.listenerCount(name), 0, name);
    const reads = p.gets.length;
    await p.view.fire('viewshow');
    assert.equal(p.gets.length, reads);
});

test('failed reads show the server error text and translate its stable code', async () => {
    const p = page({ overview: httpError(500, { error: 'database is locked' }) });
    await p.context.loadFontOverview();
    const state = allText(p.document.querySelector('#FontOverviewState'));
    assert.match(state, /database is locked/);
    assert.ok(!state.includes('{0}') && !state.includes('undefined') && !state.includes('[object'));

    const zh = page({ 'quarantine/items': httpError(409, { error: 'The selected analysis batch or file selection is missing, invalid, or stale.', code: 'analysis-stale' }) });
    zh.context.fontManagementState.locale = 'zh';
    await zh.context.loadFontQuarantine();
    assert.match(allText(zh.document.querySelector('#FontQuarantineState')), /所选分析已过期/);
});

test('selected quarantine disables both buttons until answered, keeps one key per selection, and refreshes the overview', async () => {
    let answer = () => { throw new Error('network interrupted'); };
    const p = page({
        overview: { latestAnalysis: { id: 7, isCurrent: true }, eligibleQuarantineCount: 0 },
        'POST operations/quarantine': () => answer()
    });
    let keys = 0;
    p.context.window.crypto.randomUUID = () => 'key-' + (++keys);
    const state = p.context.fontManagementState;
    state.analysisBatchId = 7;
    state.analysisBatch = { id: 7, isCurrent: true };
    state.selectedFileIds.add(3);
    state.selectedFileIds.add(2);
    const button = p.document.querySelector('#QuarantineSelectedButton');
    const all = p.document.querySelector('#QuarantineAllVerifiedButton');

    await button.fire('click');
    assert.match(allText(p.document.querySelector('#FontOperationStatus')), /Request failed: network interrupted/);
    assert.ok(!allText(p.document.querySelector('#FontOperationStatus')).includes('Unable to load'));
    assert.deepEqual([...state.selectedFileIds].sort(), [2, 3], 'A request the server never answered keeps the selection');
    assert.deepEqual(p.gets, ['overview']);

    let accept;
    answer = () => new Promise(resolve => { accept = resolve; });
    const retry = button.fire('click');
    await new Promise(resolve => setImmediate(resolve));
    assert.equal(button.disabled, true);
    assert.equal(all.disabled, true);
    await button.fire('click');
    assert.equal(p.posts.length, 2, 'A click while the request is in flight sends nothing');
    assert.equal(p.posts[0].body.idempotencyKey, p.posts[1].body.idempotencyKey, 'Retrying the same selection reuses its key');
    assert.deepEqual(p.posts[1].body, { batchId: 7, selectedFileIds: [2, 3], idempotencyKey: p.posts[0].body.idempotencyKey });

    accept({ id: 12, status: 2 });
    await retry;
    assert.equal(state.selectedFileIds.size, 0, 'Accepted files leave the selection');
    assert.equal(all.disabled, false);
    assert.deepEqual(p.gets, ['overview', 'overview'], 'The overview counts are read again after the quarantine');

    state.selectedFileIds.add(2);
    answer = () => ({ id: 13, status: 2 });
    await button.fire('click');
    assert.notEqual(p.posts[2].body.idempotencyKey, p.posts[1].body.idempotencyKey, 'An accepted request does not lend its key to the next one');
});

test('a rejected quarantine shows the translated reason and leaves the selection for another try', async () => {
    const p = page({ 'POST operations/quarantine': httpError(409, { error: 'The selected analysis batch or file selection is missing, invalid, or stale.', code: 'analysis-stale' }), overview: { latestAnalysis: { id: 7, isCurrent: true } } });
    const state = p.context.fontManagementState;
    state.locale = 'zh';
    state.analysisBatchId = 7;
    state.analysisBatch = { id: 7, isCurrent: true };
    state.selectedFileIds.add(2);
    await p.document.querySelector('#QuarantineSelectedButton').fire('click');
    assert.match(allText(p.document.querySelector('#FontOperationStatus')), /所选分析已过期/);
    assert.deepEqual([...state.selectedFileIds], [2]);
    assert.equal(p.document.querySelector('#QuarantineSelectedButton').disabled, false);
});

test('a quarantine refused for files already held drops only those files and says how many', async () => {
    let answer = () => httpError(409, { error: 'Some selected fonts are already quarantined or waiting for quarantine. Refresh the report and select again.', code: 'quarantine-already-active', fileIds: [2, 5] });
    const p = page({ 'POST operations/quarantine': () => answer(), overview: { latestAnalysis: { id: 7, isCurrent: true } } });
    const state = p.context.fontManagementState;
    state.analysisBatchId = 7;
    state.analysisBatch = { id: 7, isCurrent: true };
    [2, 3, 5].forEach(id => state.selectedFileIds.add(id));
    await p.document.querySelector('#QuarantineSelectedButton').fire('click');
    assert.match(allText(p.document.querySelector('#FontOperationStatus')), /2 selected font\(s\) are already quarantined or waiting for quarantine and were removed from the selection/);
    assert.deepEqual([...state.selectedFileIds], [3]);
    assert.equal(p.document.querySelector('#QuarantineSelectedButton').disabled, false);

    answer = () => ({ id: 14, status: 2 });
    await p.document.querySelector('#QuarantineSelectedButton').fire('click');
    assert.deepEqual(p.posts.at(-1).body.selectedFileIds, [3], 'The next try sends only the files that were not already held');
    assert.notEqual(p.posts.at(-1).body.idempotencyKey, undefined);
});

test('a different latest analysis from the overview clears selections made on the previous batch', async () => {
    const p = page({ overview: { latestAnalysis: { id: 8, isCurrent: true } } });
    const state = p.context.fontManagementState;
    state.analysisBatchId = 7;
    state.analysisBatch = { id: 7, isCurrent: true };
    state.selectedFileIds.add(2);
    state.reportPage = 3;
    await p.context.loadFontOverview();
    assert.equal(state.analysisBatchId, 8);
    assert.equal(state.selectedFileIds.size, 0);
    assert.equal(state.reportPage, 1);

    state.selectedFileIds.add(4);
    await p.context.loadFontOverview();
    assert.deepEqual([...state.selectedFileIds], [4], 'Reading the same batch again keeps the selection');
});

function reportRow(batchId, fileId) {
    return { analysisBatchId: batchId, relationId: null, isUnclassifiable: true, paths: [`batch-${batchId}-file-${fileId}.ttf`] };
}

// Batches 7 and 6 are published, and 8 once an analysis is queued. Each batch reports one file named after it.
function batchRoutes() {
    const batches = [{ id: 7, isCurrent: true }, { id: 6, isCurrent: false }];
    return {
        batches,
        overview: () => ({ latestAnalysis: batches[0] }),
        'analysis-batches': () => ({ items: [...batches] }),
        reports: query => ({ items: [reportRow(query.analysisBatchId, 1)], totalCount: 1, page: 1 }),
        'POST operations/analyze': () => { batches.unshift({ id: 8, isCurrent: true }); return { id: 30, status: 2 }; }
    };
}

function pickBatch(p, id) {
    const select = p.document.querySelector('#AnalysisBatchSelect');
    select.selectedIndex = select.children.findIndex(option => option.value === String(id));
    select.value = String(id);
    select.fire('change');
    return new Promise(resolve => setImmediate(resolve));
}

test('an analysis that ends while a report is shown replaces the batch and its rows together', async () => {
    const p = page(batchRoutes());
    const state = p.context.fontManagementState;
    const rows = p.document.querySelector('#analysis-report-rows');
    await p.context.loadFontOverview();
    state.activeView = 'analysis';
    await p.context.loadFontAnalysis();
    state.selectedFileIds.add(1);

    await p.document.querySelector('#AnalyzeFontsButton').fire('click');

    assert.equal(state.analysisBatchId, 8);
    assert.equal(p.document.querySelector('#AnalysisBatchSelect').value, '8');
    assert.match(allText(rows), /batch-8-file-1/);
    assert.doesNotMatch(allText(rows), /batch-7-file-1/);
    assert.equal(state.selectedFileIds.size, 0);
});

test('an overview read never changes the batch of the report being shown', async () => {
    const routes = batchRoutes();
    let answer;
    const p = page({ ...routes, overview: () => new Promise(resolve => { answer = () => resolve({ latestAnalysis: { id: 6, isCurrent: true } }); }) });
    const overview = p.context.loadFontOverview();
    p.context.fontManagementState.activeView = 'analysis';
    await p.context.loadFontAnalysis();
    answer();
    await overview;
    assert.equal(p.context.fontManagementState.analysisBatchId, 7);
    assert.match(allText(p.document.querySelector('#analysis-report-rows')), /batch-7-file-1/);
});

test('a batch picked from the list stays until it is gone, while the export follows the overview', async () => {
    const p = page({ ...batchRoutes(), export: {} });
    const state = p.context.fontManagementState;
    await p.context.loadFontOverview();
    state.activeView = 'analysis';
    await p.context.loadFontAnalysis();
    await pickBatch(p, 6);
    state.selectedFileIds.add(1);

    await p.document.querySelector('#AnalyzeFontsButton').fire('click');
    assert.equal(state.analysisBatchId, 6);
    assert.match(allText(p.document.querySelector('#analysis-report-rows')), /batch-6-file-1/);
    assert.deepEqual([...state.selectedFileIds], [1]);

    state.activeView = 'overview';
    await p.context.loadFontOverview();
    assert.equal(state.analysisBatchId, 6);
    p.document.querySelector('#ExportAnalysisButton').fire('click');
    assert.equal(p.queries.at(-1).query.analysisBatchId, 8);

    p.routes['analysis-batches'] = { items: [{ id: 8, isCurrent: true }] };
    state.activeView = 'analysis';
    await p.context.loadFontAnalysis();
    assert.equal(state.analysisBatchId, 8);
    assert.equal(state.analysisBatchPicked, false);
});

test('picking the latest batch again follows later analyses', async () => {
    const p = page(batchRoutes());
    const state = p.context.fontManagementState;
    await p.context.loadFontOverview();
    state.activeView = 'analysis';
    await p.context.loadFontAnalysis();
    await pickBatch(p, 6);
    await pickBatch(p, 7);
    await p.document.querySelector('#AnalyzeFontsButton').fire('click');
    assert.equal(state.analysisBatchId, 8);
});

test('report paging keeps the filters last applied and ignores edits that were not applied', async () => {
    const p = page({ reports: query => ({ items: [], page: query.page, totalCount: 101 }) });
    p.context.fontManagementState.analysisBatchId = 7;
    p.document.querySelector('#ReportDirectoryFilter').value = '/applied';
    await p.document.querySelector('#ReportApplyFilters').fire('click');
    p.document.querySelector('#ReportDirectoryFilter').value = '/edited';
    p.document.querySelector('#ReportActionFilter').value = 'conflict';
    await p.document.querySelector('#ReportNextPage').fire('click');
    assert.equal(p.queries.at(-1).query.page, 2);
    assert.equal(p.queries.at(-1).query.directory, '/applied');
    assert.equal(p.queries.at(-1).query.action, '');
});

test('bulk quarantine on a stale batch explains the analysis, not the rename preview', async () => {
    const p = page();
    p.context.fontManagementState.analysisBatchId = 7;
    p.context.fontManagementState.analysisBatch = { id: 7, isCurrent: false };
    await p.document.querySelector('#QuarantineAllVerifiedButton').fire('click');
    const text = allText(p.document.querySelector('#FontOperationStatus'));
    assert.match(text, /analysis is stale/);
    assert.ok(!/preview/i.test(text));
    assert.equal(p.posts.length, 0);
});

test('labels and lists use the punctuation of the page language', () => {
    for (const [locale, separator, list] of [['en', ': ', ', '], ['zh', '：', '、']]) {
        const p = page();
        p.context.fontManagementState.locale = locale;
        const details = new Element('details');
        p.context.renderReportEvidence(details, { diagnostic: 'checked', scores: [{ faceId: 1, retentionScore: 0, components: {}, verification: { skia: 0, freetype: 0, harfBuzz: 1 } }] });
        const text = allText(details);
        assert.ok(text.includes(separator), locale);
        assert.ok(text.includes(list), locale);
        if (locale === 'en') assert.ok(!/[：、]/.test(text), 'English text must not use Chinese punctuation');
    }
});

test('dates follow the page language rather than the browser locale', () => {
    const p = page();
    const value = '2026-10-08T13:05:00Z';
    for (const [locale, tag] of [['zh', 'zh-CN'], ['en', 'en-US']]) {
        p.context.fontManagementState.locale = locale;
        assert.equal(p.context.formatDate(value), new Date(value).toLocaleString(tag));
    }
});

test('failed restores that the server allows can be restored again from the failed view, one request per batch', async () => {
    const p = page({ 'quarantine/items': query => query.status === 'failed' ? {
        items: [
            { id: 21, maintenanceBatchId: 6, fileId: 9, status: 9, canRestore: true, sourcePath: 'locked.ttf', error: 'restore-file-in-use: another program has the font or its quarantine copy open; close it and restore again.' },
            { id: 22, maintenanceBatchId: 4, fileId: 3, status: 9, canRestore: true, sourcePath: 'denied.ttf', error: 'restore-permission-denied: Jellyfin cannot write the font back to its folder or remove its quarantine copy; check write access to the original folder.' },
            { id: 23, maintenanceBatchId: 4, fileId: 4, status: 5, canRestore: false, sourcePath: 'drift.ttf', error: 'io-failure: The disk is full.' }
        ], totalCount: 3, page: 1, pageSize: 50
    } : { items: [{ id: 24, maintenanceBatchId: 4, fileId: 5, status: 1, canRestore: false, sourcePath: 'busy.ttf' }], totalCount: 1, page: 1, pageSize: 50 } });
    const button = p.document.querySelector('#RestoreSelectedButton');

    await p.context.loadFontQuarantine();
    assert.equal(button.hidden, true, 'Nothing on the page can be restored');

    p.context.fontManagementState.quarantineStatus = 'failed';
    await p.context.loadFontQuarantine();
    assert.equal(button.hidden, false);
    const cards = p.document.querySelector('#FontQuarantineRows').children;
    assert.match(allText(cards[0]), /Another program has the font or its quarantine copy open/);
    assert.match(allText(cards[1]), /Jellyfin cannot write the font back to its folder/);
    assert.match(allText(cards[2]), /File I\/O failed: The disk is full\./);
    for (const card of [...cards].slice(0, 2)) {
        const checkbox = card.children[0].children[0];
        checkbox.checked = true;
        checkbox.fire('change');
    }
    button.fire('click');
    await new Promise(resolve => setImmediate(resolve));
    await new Promise(resolve => setImmediate(resolve));
    assert.deepEqual(p.posts.map(post => ({ path: post.path, batchId: post.body.batchId, selectedFileIds: post.body.selectedFileIds })), [
        { path: 'operations/restore', batchId: 4, selectedFileIds: [3] },
        { path: 'operations/restore', batchId: 6, selectedFileIds: [9] }
    ]);
});

test('failure codes from the server are translated in both languages', async () => {
    const codes = ['permission-denied', 'file-in-use', 'restore-permission-denied', 'restore-file-in-use', 'interrupted', 'io-failure', 'unsafe-file', 'unsafe-directory', 'directory-create-failed', 'directory-remove-failed'];
    const items = codes.concat(['Recovery was blocked.']).map((code, index) => ({ id: index + 1, maintenanceBatchId: 4, fileId: index + 1, status: 9, canRestore: false, sourcePath: 'font.ttf', error: code.endsWith('.') ? code : code + ': detail from the server' }));
    const p = page({ 'quarantine/items': { items, totalCount: items.length, page: 1, pageSize: 50 } });
    for (const locale of ['zh', 'en']) {
        p.context.fontManagementState.locale = locale;
        await p.context.loadFontQuarantine();
        const cards = p.document.querySelector('#FontQuarantineRows').children;
        codes.forEach((code, index) => assert.ok(!allText(cards[index]).includes(code + ':'), locale + ' ' + code));
        assert.match(allText(cards[codes.indexOf('io-failure')]), /detail from the server/, 'The system message stays beside its translation');
        assert.ok(!allText(cards[codes.indexOf('file-in-use')]).includes('detail from the server'), 'Fixed English guidance is replaced, not repeated');
        assert.match(allText(cards[codes.length]), /Recovery was blocked\./);
    }
});

test('items whose request ended are shown as stopped with what that means', async () => {
    const p = page({ 'quarantine/items': { items: [
        { id: 31, maintenanceBatchId: 4, fileId: 7, status: 0, stopped: true, canRestore: false, sourcePath: 'left.ttf' },
        { id: 32, maintenanceBatchId: 4, fileId: 8, status: 9, stopped: false, canRestore: false, sourcePath: 'failed.ttf', error: 'file-in-use: another program has the source font open; close it and run quarantine again.' }
    ], totalCount: 2, page: 1, pageSize: 50 } });
    p.context.fontManagementState.quarantineStatus = 'failed';
    await p.context.loadFontQuarantine();
    const cards = p.document.querySelector('#FontQuarantineRows').children;
    assert.match(allText(cards[0].children[0]), /Stopped/);
    assert.ok(!allText(cards[0].children[0]).includes('Pending quarantine'));
    assert.match(allText(cards[0]), /still in its original folder and can be selected again/);
    assert.match(allText(cards[1]), /Another program has the source font open/);
    assert.ok(!allText(cards[1]).includes('still in its original folder'));
});

test('restore selection follows the server and an emptied last page moves to the new last page', async () => {
    let total = 51;
    const p = page({ 'quarantine/items': query => ({
        items: query.page > Math.ceil(total / 50) ? [] : [
            { id: 1, maintenanceBatchId: 4, fileId: 7, status: 2, canRestore: false, sourcePath: 'held.ttf' },
            { id: 2, maintenanceBatchId: 4, fileId: 8, status: 11, canRestore: true, sourcePath: 'allowed.ttf' }
        ], page: query.page, totalCount: total
    }) });
    await p.context.loadFontQuarantine();
    const cards = p.document.querySelector('#FontQuarantineRows').children;
    assert.equal(descendants(cards[0]).filter(element => element.type === 'checkbox').length, 0);
    assert.equal(descendants(cards[1]).filter(element => element.type === 'checkbox').length, 1);

    await p.document.querySelector('#QuarantineNextPage').fire('click');
    assert.equal(p.context.fontManagementState.quarantinePage, 2);
    total = 50;
    await p.context.loadFontQuarantine();
    assert.equal(p.context.fontManagementState.quarantinePage, 1);
    assert.deepEqual(p.queries.filter(item => item.route === 'quarantine/items').map(item => item.query.page), [1, 2, 2, 1]);
    assert.equal(p.document.querySelector('#FontQuarantineRows').children.length, 2);
});

test('rename polling keeps rollback selections that are still on the page', async () => {
    const history = { canRefreshCandidates: true, candidateState: { status: 'stale' }, current: null, items: [
        { key: 'batch:22', maintenanceBatchId: 22, generationId: 3, fileId: 7, canExecute: false, canRollback: true, item: { fileId: 7, oldPath: 'old.ttf', newPath: 'new.ttf', status: 'Renamed', sha256: 'aa' } }
    ], totalCount: 1 };
    const p = page({ 'rename/items': history });
    p.context.fontManagementState.activeView = 'rename';
    await p.document.querySelector('#RenameStatus-renamed').fire('click');
    p.document.querySelector('#FontRenameRows').children[0].fire('click');
    assert.ok(p.context.fontManagementState.renameFileIds.has('batch:22'));
    assert.equal(p.timers.size, 1);
    await p.tick();
    assert.ok(p.context.fontManagementState.renameFileIds.has('batch:22'), 'A poll keeps the selection');
    assert.equal(p.document.querySelector('#FontRenameRows').children[0].children[0].getAttribute('aria-pressed'), 'true');
    p.routes['rename/items'] = { ...history, items: [] , totalCount: 0 };
    await p.tick();
    assert.equal(p.context.fontManagementState.renameFileIds.size, 0, 'A row that left the page leaves the selection');
});

test('a failed candidate poll is tried again on a growing delay and is given up only after repeated failures', async () => {
    const p = page();
    p.context.fontManagementState.activeView = 'rename';
    const ready = p.routes['rename/items'];
    const running = { ...ready, current: null, candidateState: { status: 'running' } };
    p.routes['rename/items'] = running;
    await p.context.loadFontRename();
    p.routes['rename/items'] = httpError(500, { error: 'restarting' });
    await p.tick();
    assert.equal(p.document.querySelector('#FontRenameRows').children.length, 2, 'The rows stay while the poll is tried again');
    assert.deepEqual([...p.timers.keys()].map(id => p.delays.get(id)), [3000]);
    p.routes['rename/items'] = running;
    await p.tick();
    assert.deepEqual([...p.timers.keys()].map(id => p.delays.get(id)), [1500], 'A read that works starts the delay over');

    p.routes['rename/items'] = httpError(500, { error: 'restarting' });
    for (let failure = 1; failure <= 5; failure++) {
        assert.equal(p.timers.size, 1, `Poll ${failure} is still scheduled`);
        await p.tick();
    }
    assert.equal(p.timers.size, 0);
    assert.match(allText(p.document.querySelector('#FontRenameState')), /restarting/);
});

test('an emptied last rename page moves to the new last page', async () => {
    let total = 51;
    const row = { key: 'batch:1', maintenanceBatchId: 1, generationId: 3, fileId: 7, canExecute: false, canRollback: true, item: { fileId: 7, oldPath: 'old.ttf', newPath: 'new.ttf', status: 'Renamed', sha256: 'aa' } };
    const p = page({ 'rename/items': query => ({ current: null, candidateState: { status: 'ready' }, totalCount: total, items: query.page > Math.ceil(total / 50) ? [] : [row] }) });
    await p.context.loadFontRename();
    await p.document.querySelector('#RenameItemsNextPage').fire('click');
    assert.equal(p.context.fontManagementState.renameItemPage, 2);
    total = 50;
    await p.context.loadFontRename();
    assert.equal(p.context.fontManagementState.renameItemPage, 1);
    assert.equal(p.document.querySelector('#FontRenameRows').children.length, 1);
    total = 0;
    await p.context.loadFontRename();
    assert.equal(p.document.querySelector('#FontRenameState').className, 'fontManagementState fontManagementState-empty');
});

test('the analysis queued by a finished rename is followed', async () => {
    const p = page();
    await p.context.loadFontRename();
    p.context.fontManagementState.renameFileIds.add('current:0');
    p.routes['operations/active'] = [{ id: 41, status: 0 }];
    await p.document.querySelector('#NormalizeSelectedButton').fire('click');
    await new Promise(resolve => setImmediate(resolve));
    assert.match(allText(p.document.querySelector('#FontOperationStatus')), /41/);
    p.routes['operations/41'] = { id: 41, status: 2 };
    await p.tick();
    assert.match(allText(p.document.querySelector('#FontOperationStatus')), /41.*Complete/);
});

test('live status text is written only when it changes', async () => {
    const p = page({ reports: { items: [], totalCount: 0, page: 1 } });
    p.context.fontManagementState.analysisBatchId = 7;
    const status = p.document.querySelector('#ReportSelectionStatus');
    let text = '';
    let writes = 0;
    Object.defineProperty(status, 'textContent', { get: () => text, set: value => { writes += 1; text = value; } });
    await p.context.loadAnalysisReports();
    await p.context.loadAnalysisReports();
    assert.equal(writes, 1);
});

test('every evidence key the relationship classifier reports has a label in both languages', async () => {
    const classifier = await readFile(new URL('../../Jellyfin.Plugin.AssSubsetter/Fonts/Analysis/FontRelationshipClassifier.cs', import.meta.url), 'utf8');
    const keys = [...new Set([...classifier.matchAll(/"([a-z]+\.[a-z][a-z.-]*)"/g)].map(match => match[1]))];
    const blocks = [...source.matchAll(/constraintLabels: \{([^}]*)\}/g)].map(match => match[1]);
    assert.equal(blocks.length, 2, 'zh and en each have one constraint label table');
    assert.ok(keys.length > 10, 'the classifier still names its evidence with string keys');
    for (const block of blocks) {
        assert.deepEqual(keys.filter(key => !block.includes("'" + key + "'")), []);
    }
});

test('every diagnostic the page translates by its exact text is still worded that way on the server', async () => {
    const folders = ['Analysis/', 'Inventory/'].map(folder => new URL('../../Jellyfin.Plugin.AssSubsetter/Fonts/' + folder, import.meta.url));
    const files = (await Promise.all(folders.map(async folder => (await readdir(folder)).filter(name => name.endsWith('.cs')).map(name => new URL(name, folder))))).flat();
    const server = (await Promise.all(files.map(file => readFile(file, 'utf8')))).join('\n');
    const table = source.match(/return \(\{\r?\n([\s\S]*?)\}\)\[value\] \|\| value;/)[1];
    const messages = [...table.matchAll(/^\s+'([^']+)': '/gm)].map(match => match[1]);
    assert.ok(messages.length > 5, 'the page still translates diagnostics by text');
    // The range check builds its message around the field it names.
    const composed = message => /^The (.+) range lies outside its OpenType table\.$/.exec(message)?.[1];
    assert.deepEqual(messages.filter(message => !server.includes('"' + (composed(message) ?? message) + '"')), []);
});

function missingReport(overrides = {}) {
    return {
        isRunning: false, checkedVideoCount: 0, totalVideoCount: 0, hasFailed: false, generatedUtc: '2026-12-01T00:00:00Z', isStale: false,
        subtitleCount: 12, unreadableSubtitleCount: 0, affectedVideoCount: 3, fonts: { items: [], page: 1, pageSize: 50, totalCount: 0 }, ...overrides
    };
}

test('missing fonts list what was not found and which characters a font lacks, as text', async () => {
    const hostile = '<img src=x onerror=alert(1)>';
    const p = page({
        'missing-fonts': missingReport({ unreadableSubtitleCount: 1, fonts: { page: 1, pageSize: 50, totalCount: 2, items: [
            { fontName: hostile, isFound: false, characters: [120], characterCount: 1, matchedPaths: [], videoCount: 3 },
            { fontName: 'Song', isFound: true, characters: [0x4E00, 0x20BB7], characterCount: 9, matchedPaths: ['/fonts/Song.ttf'], videoCount: 1 }
        ] } }),
        'missing-fonts/videos': query => query.page === 1
            ? { items: [{ id: 'abc', name: hostile, subtitles: ['one.zh.ass', 'one.en.ass'] }], page: 1, pageSize: 200, totalCount: 201 }
            : { items: [{ id: 'def', name: 'Last', subtitles: ['last.ass'] }], page: 2, pageSize: 200, totalCount: 201 }
    });

    await p.context.loadMissingFonts();

    const state = p.document.querySelector('#FontMissingState');
    assert.match(state.textContent, /subtitles checked: 12\. Videos that lack fonts or characters: 3/);
    assert.match(state.textContent, /could not be read: 1/);
    assert.doesNotMatch(state.textContent, /Check again/);
    const [absent, song] = p.document.querySelector('#FontMissingRows').children;
    assert.ok(allText(absent).includes(hostile));
    assert.match(allText(absent), /Font not found.*Affected videos: 3/);
    assert.doesNotMatch(allText(absent), /Missing characters|U\+0078|undefined/);
    assert.match(allText(song), /Missing characters: 9.*\/fonts\/Song\.ttf/);
    assert.match(allText(song), /一 U\+4E00.*𠮷 U\+20BB7.*Not listed: 7 more/);

    const details = descendants(absent).find(element => element.tagName === 'details');
    details.open = true;
    await details.fire('toggle');
    await new Promise(resolve => setImmediate(resolve));
    assert.deepEqual({ ...p.queries.at(-1).query }, { fontName: hostile, isFound: false, page: 1, pageSize: 200 });
    const link = descendants(details).find(element => element.tagName === 'a');
    assert.equal(link.href, '#/details?id=abc');
    assert.equal(link.textContent, hostile);
    assert.match(allText(details), /one\.zh\.ass · one\.en\.ass/);
    const more = descendants(details).find(element => element.tagName === 'button');
    assert.match(more.textContent, /videos left: 1/);
    await more.fire('click');
    assert.match(allText(details), /Last.*last\.ass/);
    assert.equal(descendants(details).filter(element => element.tagName === 'button').length, 0);
});

test('missing fonts follow a running check, keep the shown rows meanwhile, and stop polling when the view is left', async () => {
    let report = missingReport({ generatedUtc: null, subtitleCount: 0, affectedVideoCount: 0 });
    const item = { fontName: 'Absent', isFound: false, characters: [], characterCount: 4, matchedPaths: [], videoCount: 1 };
    const p = page({ 'missing-fonts': () => report, 'POST missing-fonts/check': () => (report = missingReport({ isRunning: true, generatedUtc: null })) });
    p.document.querySelector('#FontManagementPanel').hidden = false;
    p.context.fontManagementState.activeView = 'missing';
    const state = p.document.querySelector('#FontMissingState');
    const button = p.document.querySelector('#CheckMissingFontsButton');
    const rows = p.document.querySelector('#FontMissingRows');

    await p.context.loadMissingFonts();
    assert.match(state.textContent, /Not checked yet/);
    assert.equal(p.document.querySelector('#MissingPageControls').hidden, true);
    assert.equal(p.timers.size, 0);

    await button.fire('click');
    assert.equal(button.disabled, true);
    assert.match(state.textContent, /Listing videos/);
    assert.equal(p.timers.size, 1);

    report = missingReport({ isRunning: true, checkedVideoCount: 3, totalVideoCount: 1200, generatedUtc: null });
    await p.tick();
    assert.match(state.textContent, /Checking: 3 of 1,200 videos/);

    report = missingReport({ fonts: { items: [item], page: 1, pageSize: 50, totalCount: 1 } });
    await p.tick();
    assert.equal(button.disabled, false);
    assert.equal(rows.children.length, 1);
    assert.equal(p.document.querySelector('#MissingPageControls').hidden, false);
    assert.equal(p.timers.size, 0);

    // The next check runs over the finished report, whose opened rows stay as they are until it ends.
    const shown = rows.children[0];
    await button.fire('click');
    report = missingReport({ isRunning: true, checkedVideoCount: 1, totalVideoCount: 2, fonts: { items: [item], page: 1, pageSize: 50, totalCount: 1 } });
    await p.tick();
    assert.equal(rows.children[0], shown);
    assert.equal(p.timers.size, 1);
    p.view.fire('viewhide');
    assert.equal(p.timers.size, 0);
});

test('missing fonts explain an empty font library, a failed check and a stale report', async () => {
    const p = page({ 'missing-fonts': missingReport({ hasFailed: true, isStale: true }), 'POST missing-fonts/check': httpError(409, { code: 'font-library-empty', error: 'server text' }) });

    await p.context.loadMissingFonts();
    const state = p.document.querySelector('#FontMissingState');
    assert.match(state.textContent, /last check failed.*No fonts are missing.*Check again/);

    await p.document.querySelector('#CheckMissingFontsButton').fire('click');
    assert.match(state.textContent, /The font library is empty/);
    assert.equal(p.document.querySelector('#CheckMissingFontsButton').disabled, false);
});

test('missing fonts show the last page when a new report is shorter', async () => {
    const p = page({ 'missing-fonts': query => missingReport({ fonts: { items: query.page === 1 ? [{ fontName: 'Absent', isFound: false, characters: [], characterCount: 1, matchedPaths: [], videoCount: 1 }] : [], page: query.page, pageSize: 50, totalCount: 1 } }) });
    p.context.fontManagementState.missingPage = 4;

    await p.context.loadMissingFonts();

    assert.equal(p.context.fontManagementState.missingPage, 1);
    assert.equal(p.document.querySelector('#FontMissingRows').children.length, 1);
});
