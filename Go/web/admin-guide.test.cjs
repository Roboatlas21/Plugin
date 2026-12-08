'use strict';

const assert = require('node:assert/strict');
const fs = require('node:fs');
const vm = require('node:vm');
const { test } = require('node:test');
const hostSource = fs.readFileSync(__dirname + '/host.js', 'utf8');
const page = fs.readFileSync(__dirname + '/configPage.html', 'utf8');
const embyPage = fs.readFileSync(__dirname + '/../../Emby/Emby.Plugins.Moonfin/Pages/moonfin.js', 'utf8');
const { setImmediate: nextTurn } = require('node:timers/promises');

function deferred() {
    let resolve, reject;
    const promise = new Promise((yes, no) => { resolve = yes; reject = no; });
    return { promise, resolve, reject };
}
function pageSection(start, end) {
    const from = page.indexOf(start), to = page.indexOf(end, from);
    assert.ok(from >= 0 && to > from, 'missing dashboard section ' + start);
    return page.slice(from, to);
}

function browser(host, document, fetch, globals = {}) {
    const context = vm.createContext({
        document, fetch, URLSearchParams, TextEncoder, setInterval() {}, clearInterval() {}, scrollTo() {},
        location: { origin: 'https://moonbase.test', pathname: '/admin' }, ...globals,
    });
    context.window = context;
    if (host !== 'Jellyfin') {
        context.moonbaseHost = { name: host, arr: true };
        vm.runInContext(hostSource, context);
    }
    return context;
}

function picker(host, pins, responses) {
    const calls = [];
    const root = { innerHTML: '', inputs: [], querySelectorAll() { return this.inputs; } };
    const switcher = { dataset: {}, addEventListener(_, listener) { this.click = listener; } };
    const document = { addEventListener() {}, querySelector(selector) {
        if (selector === '#DefaultsProfileSwitch') return switcher;
        if (selector === '#DefaultPinnedGuideGroups') return root;
        return this;
    } };
    const context = browser(host, document, async url => {
        calls.push(url);
        const groups = responses.shift();
        if (groups instanceof Error) return { ok: false, status: 502 };
        return { ok: true, json: async () => ({ availableGuideGroups: groups }) };
    }, {
        defaultsState: { active: 'global', profiles: { global: { liveTvSavedFilters: pins }, tv: {} } },
        collectActiveDefaults() {}, snapshotGlobalLabels() {},
        ApiClient: { getUrl: path => path, ajax: async () => {
            const response = await responses.shift();
            return Array.isArray(response) ? { channels: [{ groups: response }] } : response;
        } },
        esc: value => String(value).replace(/&/g, '&amp;').replace(/"/g, '&quot;'),
    });
    function showPage() {
        return vm.runInContext('(function() {' + pageSection('var guideGroups =', '// Fills the User defaults form') +
            '\nfunction populateDefaults(d) { renderDefaultGuideGroups(d); }\n' +
            pageSection('function switchDefaultsProfile(name)', 'function userName(id)') + '\nreturn discoverDefaultGuideGroups; })()', context);
    }
    let discover = showPage();
    return { calls, root, reopen() { discover = showPage(); }, switchTo(profile) {
        switcher.click({ target: { closest: () => ({ dataset: { profile } }) } });
    }, async reload() {
        discover();
        await nextTurn();
        return root.innerHTML;
    }};
}

test('Jellyfin retries incomplete discovery and ignores a late reply after reopening', async () => {
    const old = deferred();
    const ui = picker('Jellyfin', [], [old.promise, { partial: true, channels: [] },
        { partial: true, channels: [{ groups: ['News'] }] }, { partial: false, channels: [] }, ['Sports']]);
    await ui.reload();
    ui.reopen();
    const partial = await ui.reload();
    assert.match(partial, /Reload to retry/);
    assert.doesNotMatch(partial, /No channel groups available/);
    const news = await ui.reload();
    assert.match(news, /group:News/);
    assert.match(news, /Reload to retry/);
    const empty = await ui.reload();
    assert.match(empty, /No channel groups available/);
    assert.doesNotMatch(empty, /Reload to retry/);
    await ui.reload();
    ui.switchTo('tv');
    ui.switchTo('global');
    assert.equal(checked(ui.root.innerHTML, 'group:Sports'), false);
    old.resolve(['Old']);
    await nextTurn();
    assert.equal(checked(ui.root.innerHTML, 'group:Sports'), false);
    assert.doesNotMatch(ui.root.innerHTML, /group:Old/);
});

test('Emby preserves saved groups during discovery and ignores replies from earlier visits', async () => {
    let reply;
    const requests = [];
    const pendingConfig = deferred();
    const context = vm.createContext({
        guideGroupsVisit: 0, availableDefaultGuideGroups: ['Previous'], defaultGuideGroupsMessage: 'Old message', defaultGuideCategories: [],
        defaultsState: { active: 'global', profiles: { global: { liveTvSavedFilters: ['group:News'] } } },
        ApiClient: {
            getUrl(path, args) { requests.push({ path, ...args }); return path; },
            ajax: () => reply, getPluginConfiguration: () => pendingConfig.promise,
        }, esc: s => s,
        PluginUniqueId: '', loading: { show() {} }, reportConfigError() {},
    });
    vm.runInContext(['loadConfig', 'renderDefaultGuideGroups', 'discoverDefaultGuideGroups']
        .map(name => pageFunction(embyPage, name)).join('\n'), context);
    context.loadConfig({});
    assert.equal(context.availableDefaultGuideGroups.length, 0);
    assert.match(context.defaultGuideGroupsMessage, /Loading/);
    function visit(response) {
        reply = response;
        const root = { innerHTML: '', querySelectorAll: () => [] };
        context.discoverDefaultGuideGroups({ querySelector: () => root }, ++context.guideGroupsVisit);
        return root;
    }
    const old = deferred(), offline = deferred();
    const abandoned = [visit(old.promise), visit(offline.promise)];
    const failed = visit(Promise.reject(Error('offline')));
    await nextTurn();
    assert.equal(checked(failed.innerHTML, 'group:News'), true);
    assert.match(failed.innerHTML, /Reload to retry/);
    const root = visit(Promise.resolve({ Items: [{ TagItems: [{ Name: 'Sports' }] }] }));
    await nextTurn();
    const latest = root.innerHTML;
    old.resolve({ Items: [{ Tags: ['Old'] }] });
    offline.reject(Error('late'));
    await nextTurn();
    assert.deepEqual(abandoned.map(view => view.innerHTML), ['', '']);
    assert.equal(root.innerHTML, latest);
    assert.equal(checked(latest, 'group:Sports'), false);
    assert.equal(checked(latest, 'group:News'), true);
    assert.doesNotMatch(latest, /retry|group:Old/i);
    assert.deepEqual(requests.at(-1), {
        path: 'LiveTv/Channels', Fields: 'Tags', EnableImages: false, EnableUserData: false, EnableTotalRecordCount: false,
    });
});

function checked(html, key) {
    const tag = (html.match(/<input[^>]*>/g) || []).find(s => s.includes('data-guide-filter="' + key + '"'));
    assert.ok(tag, 'missing ' + key);
    return tag.includes(' checked');
}

test('discovery keeps keyboard focus on the same guide shortcut', async () => {
    const ui = picker('Jellyfin', [], [['News']]);
    const emby = vm.createContext({
        defaultsState: { active: 'global' }, defaultGuideCategories: [['movies', 'Movies']],
        availableDefaultGuideGroups: ['News'], defaultGuideGroupsMessage: '', esc: value => value,
    });
    vm.runInContext(pageFunction(embyPage, 'renderDefaultGuideGroups'), emby);
    const renderEmby = root => emby.renderDefaultGuideGroups({ querySelector: () => root }, {}, true);
    for (const [root, render] of [[ui.root, ui.reload], [{}, renderEmby]]) {
        const browserDocument = {};
        const original = { getAttribute: () => 'category:movies', checked: true, ownerDocument: browserDocument };
        const replacement = { getAttribute: () => 'category:movies', focus() { browserDocument.activeElement = this; } };
        browserDocument.activeElement = original;
        let rendered = false;
        let html = '';
        root.querySelectorAll = () => [rendered ? replacement : original];
        Object.defineProperty(root, 'innerHTML', {
            get: () => html,
            set(value) { html = value; rendered = true; },
        });
        await render(root);
        assert.equal(browserDocument.activeElement, replacement);
        assert.equal(checked(html, 'category:movies'), true);
    }
});

for (const host of ['Jellyfin/Go', 'Emby']) {
    test(host + ' keeps focus on a shortcut while showing its saved checked state', () => {
        const emby = host === 'Emby';
        const key = 'category:movies';
        const document = {};
        const before = { checked: true, ownerDocument: document, getAttribute: () => key };
        const after = { getAttribute: () => key, focus() { document.activeElement = this; } };
        const root = {
            querySelectorAll() { return this.innerHTML == null ? [before] : [after]; },
        };
        document.activeElement = before;
        document.querySelector = () => root;
        const context = vm.createContext({
            document, defaultGuideCategories: [['movies', 'Movies']], guideKeyEncoder: null,
            defaultsState: { active: 'global', guideGroups: { names: [] } },
            availableDefaultGuideGroups: [], defaultGuideGroupsMessage: '', esc: value => value,
        });
        vm.runInContext(pageFunction(emby ? embyPage : page, 'renderDefaultGuideGroups'), context);
        if (emby) context.renderDefaultGuideGroups(document, { liveTvSavedFilters: [] });
        else context.renderDefaultGuideGroups({ liveTvSavedFilters: [] });

        assert.equal(checked(root.innerHTML, key), false);
        assert.equal(document.activeElement, after);
    });

    test(host + ' keeps a pending removal visible until it is saved', () => {
        const emby = host === 'Emby';
        const key = 'group:' + 'N'.repeat(1024);
        const category = 'category:legacy';
        const root = { innerHTML: '', querySelectorAll: () => [] };
        const document = { querySelector: () => root };
        const state = { active: 'global', guideGroups: { names: [] }, guidePinBase: [key, category] };
        const context = vm.createContext({
            document, defaultsState: state, defaultGuideCategories: [], guideKeyEncoder: null,
            availableDefaultGuideGroups: [], defaultGuideGroupsMessage: '', esc: value => value,
        });
        vm.runInContext(pageFunction(emby ? embyPage : page, 'renderDefaultGuideGroups'), context);
        const render = pins => emby ? context.renderDefaultGuideGroups(document, { liveTvSavedFilters: pins })
            : context.renderDefaultGuideGroups({ liveTvSavedFilters: pins });

        render([]);
        assert.equal(checked(root.innerHTML, key), false);
        assert.equal(checked(root.innerHTML, category), false);
        assert.ok(!root.innerHTML.includes('data-guide-filter="' + key + '" disabled'));
        render([key, category]);
        assert.equal(checked(root.innerHTML, key), true);
        assert.equal(checked(root.innerHTML, category), true);

        state.guidePinBase = [];
        render([]);
        assert.ok(!root.innerHTML.includes(key));
        assert.ok(!root.innerHTML.includes(category));
    });
}

test('Plex guide picker uses provider groups and keeps edits; failure and Silo remain safe', async () => {
    const atLimit = 'group:' + 'é'.repeat(509);
    const tooLong = atLimit + 'x';
    const unsavedLong = tooLong + 'y';
    const plex = picker('Plex', ['category:premiere', 'category:sports', 'group:Legacy', atLimit, tooLong],
        [['Sports', 'Sports', 'News', unsavedLong.slice('group:'.length)], ['News']]);
    await plex.reload();
    assert.deepEqual(plex.calls, ['https://moonbase.test/Moonfin/Defaults?includeLiveTvGroups=true']);
    assert.equal(checked(plex.root.innerHTML, 'category:premiere'), true);
    assert.equal(checked(plex.root.innerHTML, 'category:sports'), true);
    assert.ok(!plex.root.innerHTML.includes('data-guide-filter="category:news"'));
    assert.equal(checked(plex.root.innerHTML, 'group:Legacy'), true);
    assert.equal(checked(plex.root.innerHTML, atLimit), true);
    assert.ok(plex.root.innerHTML.includes('data-guide-filter="' + tooLong + '" checked'));
    assert.equal(checked(plex.root.innerHTML, tooLong), true);
    assert.equal(checked(plex.root.innerHTML, unsavedLong), false);
    assert.ok(plex.root.innerHTML.includes('data-guide-filter="' + unsavedLong + '" disabled'));
    assert.equal((plex.root.innerHTML.match(/data-guide-filter="group:Sports"/g) || []).length, 1);
    plex.root.inputs = [
        { checked: false, getAttribute: () => 'category:premiere' },
        { checked: false, getAttribute: () => 'category:sports' },
        { checked: true, getAttribute: () => 'group:News' },
    ];
    await plex.reload();
    assert.equal(checked(plex.root.innerHTML, 'category:premiere'), false);
    assert.equal(checked(plex.root.innerHTML, 'category:sports'), false);
    assert.equal(checked(plex.root.innerHTML, 'group:News'), true);
    const failed = picker('Plex', [], [new Error('unavailable')]);
    await failed.reload();
    assert.match(failed.root.innerHTML, /Could not load groups\. Reload to retry\./);
    const silo = picker('Silo', ['category:movies'], []);
    await silo.reload();
    assert.equal(silo.calls.length, 0);
    assert.equal(checked(silo.root.innerHTML, 'category:movies'), true);
});

function pageFunction(source, name) {
    const match = source.match(new RegExp('^( *)function ' + name + '\\([^\\n]*\\) \\{[\\s\\S]*?^\\1\\}', 'm'));
    assert.ok(match, 'missing page function ' + name);
    return match[0];
}

for (const [host, source] of [['Jellyfin/Go', page], ['Emby', embyPage]]) {
    test(host + ' lets an admin copy hidden guide shortcuts as one global setting', () => {
        const emby = host === 'Emby';
        const key = 'liveTvSavedFilters';
        const hiddenOnly = { global: { [key]: [] }, tv: { [key]: [] }, liveTvSavedFilterExclusions: ['group:News'] };
        const copy = { source: hiddenOnly, off: {}, settings: 'pick', pickedRows: ['DefaultPinnedGuideGroups'] };
        const pinField = { id: 'DefaultPinnedGuideGroups', closest: () => null };
        const form = {
            querySelector: id => id === '#DefaultPinnedGuideGroups' ? pinField : null,
            getElementById: id => id === 'DefaultPinnedGuideGroups' ? pinField : null,
        };
        const context = vm.createContext({
            actionsState: { copy, apply: { off: {} } }, defaultsState: { profiles: hiddenOnly },
            DEFAULTS_PROFILE_NAMES: ['global', 'tv'], DEFAULTS_PROFILE_LABELS: { global: 'Global', tv: 'TV' },
            document: form,
        });
        const functions = ['profileEntries', 'countSetDefaults', 'isSetDefault', 'tickedEntries', 'buildSettingRows',
            'settingFieldId', 'settingFieldLabel', 'settingValueText', 'plural', 'pickedKeys'];
        const fields = source.slice(source.indexOf('var SETTING_FIELD_IDS'), source.indexOf('function settingFieldId'));
        vm.runInContext([fields, ...functions.map(name => pageFunction(source, name))].join('\n'), context);

        const rows = () => {
            const entries = context.tickedEntries('copy');
            return emby ? context.buildSettingRows(form, entries) : context.buildSettingRows(entries);
        };
        assert.equal(context.profileEntries('copy')[0].count, 1);
        assert.equal(context.profileEntries('copy')[1].on, false);
        assert.deepEqual(Array.from(rows()[0].values), ['Global: 0 pinned, 1 hidden']);
        assert.deepEqual(Array.from(emby ? context.pickedKeys(form, 'copy') : context.pickedKeys('copy')), [key]);
        assert.deepEqual(hiddenOnly.global[key], []);
        assert.equal(context.profileEntries('apply')[0].on, false);

        copy.source = { global: { [key]: ['group:Sports'], use24HourClock: false }, liveTvSavedFilterExclusions: ['group:News'] };
        assert.equal(context.profileEntries('copy')[0].count, 2);
        assert.deepEqual(Array.from(rows().find(row => row.keys.includes(key)).values), ['Global: 1 pinned, 1 hidden']);

        copy.source = { global: { [key]: [] }, liveTvSavedFilterExclusions: [] };
        assert.equal(rows().length, 0);
    });
}

function settingsPage(emby, defaultsState, api, form, globals = {}, loadDraft = '') {
    const source = emby ? embyPage : page;
    const submit = emby ? 'saveConfig' : 'submit';
    const code = [
        loadDraft, pageFunction(source, 'withGuidePinEdits'), emby ? pageFunction(source, 'camelKeysDeep') : '',
        pageFunction(source, submit), submit,
    ].join('\n');
    const context = {
        defaultsState, ApiClient: api, document: form, window: {}, DOMException, DEFAULTS_PROFILE_NAMES: ['global'],
        loading: { show() {} }, Dashboard: { processPluginConfigurationUpdateResult() {} }, PluginUniqueId: '', MoonfinConfig: {},
        collectActiveDefaults() {}, getPosterBadgeDefaults() {}, getPosterBadgeRules() {}, wholeNumberIn() {},
        reportConfigError() {}, renderDefaultGuideGroups() {}, refreshProfileSwitcher() {}, renderActionsCard() {},
    };
    Object.defineProperties(context, Object.getOwnPropertyDescriptors(globals));
    const save = vm.runInNewContext(code, context);
    return () => save(form);
}

async function openMoonbaseSettings(api) {
    const config = await api.getPluginConfiguration();
    const guideGroups = { names: [] }, defaultsState = { active: 'global', guideGroups, profiles: { global: config.DefaultUserSettings } };
    const loadDraft = pageSection('defaultsState.guidePinBase = config.', "defaultsState.active = 'global';");
    const save = settingsPage(false, defaultsState, api, { querySelector: () => ({ value: '' }), querySelectorAll: () => [] },
        { config, guideGroups, window: { moonbaseHost: { name: 'Plex' } } }, loadDraft);
    return { save, get profile() { return defaultsState.profiles.global; }, guideHtml() {
        const root = { innerHTML: '', querySelectorAll: () => [] };
        vm.runInNewContext(pageFunction(page, 'renderDefaultGuideGroups') + '\nrenderDefaultGuideGroups(defaultsState.profiles.global);', {
            defaultsState, document: { querySelector: () => root }, defaultGuideCategories: [], guideKeyEncoder: null, esc: value => value,
        });
        return root.innerHTML;
    } };
}

test('Go confirms only the guide shortcuts retained by a successful save', async () => {
    const atLimit = 'group:' + 'é'.repeat(509);
    const tooLong = atLimit + 'x';
    let written, offline = false;
    const document = { addEventListener() {}, querySelector: () => null, getElementById: () => null };
    const sessionStorage = { getItem: () => null, removeItem() {} };
    const tab = browser('Plex', document, async (_, init) => {
        if (init.method === 'POST') {
            written = JSON.parse(init.body).DefaultUserSettings.liveTvSavedFilters;
            return { ok: true, status: 204 };
        }
        if (offline) return { ok: false, status: 401 };
        return { ok: true, json: async () => ({ DefaultUserSettings: { liveTvSavedFilters: [atLimit, tooLong] } }) };
    }, { sessionStorage });
    const editor = await openMoonbaseSettings(tab.ApiClient);

    await editor.save();

    assert.deepEqual(written, [atLimit, tooLong]);
    assert.deepEqual(Array.from(editor.profile.liveTvSavedFilters), [atLimit]);
    offline = true;
    const cached = await tab.ApiClient.getPluginConfiguration();
    assert.deepEqual(Array.from(cached.DefaultUserSettings.liveTvSavedFilters), [atLimit]);
});

for (const host of ['Jellyfin/Go', 'Emby']) {
    test(host + ' refreshes Apply Defaults after a save picks up a new shared shortcut', async () => {
        const emby = host === 'Emby';
        const state = { active: 'global', profiles: { global: {} }, guideGroups: {} };
        const form = { querySelector: () => ({ value: '' }), querySelectorAll: () => [] };
        const actions = [];
        const api = {
            async getPluginConfiguration() { return { DefaultUserSettings: { liveTvSavedFilters: ['category:news'] } }; },
            async updatePluginConfiguration() {},
        };
        const save = settingsPage(emby, state, api, form, {
            guideGroupsVisit: 1,
            renderActionsCard(...args) {
                actions.push([args.at(-1), ...state.profiles.global.liveTvSavedFilters]);
            },
        });

        await save();

        assert.deepEqual(actions, [['apply', 'category:news']]);
    });

    test(host + ' keeps Apply Defaults disabled during a redraw and pending request', async () => {
        const emby = host === 'Emby';
        const save = deferred(), apply = deferred();
        let saves = 0, posts = 0;
        const button = { disabled: false, classList: { toggle() {} } };
        const element = { style: {}, classList: { toggle() {} }, closest() { return this; } };
        const root = { querySelector: selector => selector === '.moonfinActionGo' ? button : element };
        const document = { querySelector: selector => selector === '#ApplyDefaultsSection' ? root
            : selector === '#ApplyDefaultsBtn' ? button : element };
        const entries = [{ name: 'global', label: 'Global', on: true }];
        const saveSettings = () => { saves++; return save.promise; };
        const context = vm.createContext({
            document, window: { confirm: () => true },
            actionsState: { users: [], apply: { users: 'all', settings: 'all', mode: 'merge' } },
            profileEntries: () => entries, tickedEntries: () => entries, pickedKeys: () => null,
            buildSettingRows: () => [], joinWithAnd: words => words.join(' and '),
            userChipsHtml: () => '', profileChipsHtml: () => '', pickedSummary: () => ({}), plural: (_, word) => word,
            setSegment() {}, showActionResult() {}, Dashboard: { showLoadingMsg() {}, hideLoadingMsg() {} },
            loading: { show() {}, hide() {} }, submit: saveSettings, saveConfig: saveSettings,
            ApiClient: { serverAddress: () => '' }, parseJsonResponse: value => value,
            getMoonfinAuthHeaders: () => ({}), moonfinAuthHeaders: () => ({}),
            fetch() { posts++; return apply.promise; },
        });
        const source = emby ? embyPage : page;
        vm.runInContext(['runApplyDefaults', 'renderActionsCard'].map(name => pageFunction(source, name)).join('\n'), context);
        const start = () => context.runApplyDefaults(document);
        const redraw = () => emby ? context.renderActionsCard(document, 'apply') : context.renderActionsCard('apply');

        start();
        redraw();
        assert.equal(button.disabled, true);
        start();
        assert.equal(saves, 1);
        save.resolve();
        await nextTurn();
        redraw();
        assert.equal(posts, 1);
        assert.equal(button.disabled, true);
        apply.resolve({ usersAffected: 1 });
        await nextTurn();
        assert.equal(button.disabled, false);
    });
}

test('Go settings saves can replace a malformed legacy pin value', async () => {
    const writes = [];
    const api = {
        async getPluginConfiguration() { return { DefaultUserSettings: { liveTvSavedFilters: 'group:Old' } }; },
        async updatePluginConfiguration(_, config, keys) {
            writes.push({ url: config.PublicServerUrl, pins: config.DefaultUserSettings.liveTvSavedFilters, keys });
        },
    };
    const state = { guideGroups: {}, guidePinBase: 'group:Old', profiles: { global: { liveTvSavedFilters: 'group:Old' } } };
    const form = {
        querySelector: selector => ({ value: selector === '#PublicServerUrl' ? 'https://settings.example' : '' }),
        querySelectorAll: () => [],
    };
    const save = settingsPage(false, state, api, form, { window: { moonbaseHost: { name: 'Plex' } } });
    await save();
    assert.equal(writes[0].url, 'https://settings.example');
    assert.equal(writes[0].pins, undefined);
    assert.equal(writes[0].keys.length, 0);

    state.profiles.global.liveTvSavedFilters = ['group:News'];
    await save();
    assert.deepEqual(Array.from(writes[1].pins), ['group:News']);
    assert.deepEqual(Array.from(writes[1].keys), ['group:News']);
});

test('Go keeps restored shortcut draft metadata out of saves and the cached configuration', async () => {
    for (const field of ['guidePinKeys', 'guidePinBase']) {
        const config = { DefaultUserSettings: { liveTvSavedFilters: ['group:News'] } };
        let draft = JSON.stringify({ savedAt: Date.now(), config, [field]: ['group:News'] });
        const sessionStorage = { getItem: () => draft, removeItem() { draft = null; } };
        const document = { addEventListener() {}, querySelector: () => null, getElementById: () => null };
        const writes = [];
        const tab = browser('Plex', document, async (_, init) => {
            if (init.method !== 'POST') return { ok: false, status: 401 };
            writes.push(JSON.parse(init.body));
            return { ok: true };
        }, { sessionStorage });
        const marker = 'moonbaseDraft' + field[0].toUpperCase() + field.slice(1);
        const restored = await tab.ApiClient.getPluginConfiguration();
        assert.deepEqual(Array.from(restored[marker]), ['group:News']);
        await tab.ApiClient.updatePluginConfiguration('', restored);
        assert.equal(Object.hasOwn(writes[0], marker), false);
        assert.equal(Object.hasOwn(await tab.ApiClient.getPluginConfiguration(), marker), false);
        assert.equal(draft, null);
    }
});

for (const direct of [false, true]) {
    test('Go restores a signed-out ' + (direct ? 'configuration' : 'dashboard') + ' save and queues its retry', async () => {
        const sonarr = { value: '' }, gate = deferred(), writes = [];
        let pins = ['group:News'], signedIn = false;
        const storage = new Map();
        const sessionStorage = { getItem: k => storage.get(k), setItem: (k, v) => storage.set(k, v), removeItem: k => storage.delete(k) };
        const document = { addEventListener() {}, querySelector() { return null; }, getElementById: id => id === 'SonarrUrl' ? sonarr : null };
        async function fetch(_, init) {
            if (init.method !== 'POST') return { ok: true, json: async () => ({ DefaultUserSettings: { liveTvSavedFilters: [...pins] } }) };
            if (!signedIn) return { ok: false, status: 401 };
            const config = JSON.parse(init.body);
            pins = config.DefaultUserSettings.liveTvSavedFilters;
            writes.push(config.SonarrUrl);
            if (writes.length === 1) await gate.promise;
            return { ok: true };
        }
        function open() {
            const tab = browser('Plex', document, fetch, { sessionStorage });
            tab.Dashboard.hideLoadingMsg = () => {};
            return tab.ApiClient;
        }
        const api = open();
        if (direct) {
            const draft = await api.getPluginConfiguration();
            draft.DefaultUserSettings.liveTvSavedFilters = ['category:movies'];
            await assert.rejects(api.updatePluginConfiguration('', draft), /401/);
            const restored = await open().getPluginConfiguration();
            assert.deepEqual(Array.from(restored.moonbaseDraftGuidePinBase), ['group:News']);
            assert.deepEqual(Array.from(restored.DefaultUserSettings.liveTvSavedFilters), ['category:movies']);
        } else {
            const editor = await openMoonbaseSettings(api);
            editor.profile.liveTvSavedFilters = ['category:movies'];
            pins = ['category:movies', 'group:Sports'];
            await assert.rejects(editor.save(), /401/);
        }
        pins = ['group:News', 'group:Music'];
        signedIn = true;
        const restored = await openMoonbaseSettings(open());
        assert.deepEqual(Array.from(restored.profile.liveTvSavedFilters), direct ? ['category:movies'] : ['category:movies', 'group:Sports']);
        assert.equal(checked(restored.guideHtml(), 'group:News'), false);
        const first = restored.save();
        await nextTurn();
        sonarr.value = 'https://submitted.example';
        const second = restored.save();
        await nextTurn();
        sonarr.value = 'https://unsaved.example';
        gate.resolve();
        await Promise.all([first, second]);
        assert.deepEqual(writes, [null, 'https://submitted.example']);
        assert.deepEqual(pins, ['group:Music', 'category:movies']);
    });
}

for (const host of ['Jellyfin/Go', 'Emby']) {
    test(host + ' keeps submitted edits separate from later changes in either tab', async () => {
        const emby = host === 'Emby';
        const state = { active: 'global', profiles: {}, guideGroups: {}, guidePinBase: ['group:News'] };
        let pins = ['group:Sports'], displayed, writes = [], ack, failRead = false, rejectWrite = false, visit = 0;
        let libraryIds, romm = '', address = '', reads = 0, failOnRead, pendingRead;
        const edit = (...values) => { state.profiles.global = { liveTvSavedFilters: values }; };
        const leave = () => { visit++; state.guideGroups = {}; };
        const form = {
            querySelector(selector) {
                if (selector === '.gameLibraryCb' && !libraryIds) return null;
                return { value: selector === '#GamesRommLibraryId' ? romm : selector === '#PublicServerUrl' ? address : '' };
            },
            querySelectorAll: selector => selector === '.gameLibraryCb:checked'
                ? (libraryIds || []).map(id => ({ getAttribute: () => id })) : [],
        };
        const api = {
            async getPluginConfiguration() {
                const read = ++reads;
                if (pendingRead) {
                    const gate = pendingRead;
                    pendingRead = undefined;
                    await gate.promise;
                }
                if (failRead || read === failOnRead) throw Error('read failed');
                const latest = !emby && read === 1 ? ['group:Old'] : pins;
                return { GameLibraryIds: ['arcade'], DefaultUserSettings: { [emby ? 'LiveTvSavedFilters' : 'liveTvSavedFilters']: latest } };
            },
            async updatePluginConfiguration(_, config) {
                if (rejectWrite) throw Error('write rejected');
                writes.push(config);
                pins = config.DefaultUserSettings.liveTvSavedFilters;
                if (ack) await ack.promise;
            },
        };
        const save = settingsPage(emby, state, api, form, {
            get guideGroupsVisit() { return visit; },
            renderDefaultGuideGroups(...args) { displayed = args.at(-1).liveTvSavedFilters; },
        });
        const expectPins = (...values) => assert.deepEqual(Array.from(pins), values);
        async function delaySave() {
            ack = deferred();
            const saving = save();
            await nextTurn();
            const gate = ack;
            ack = null;
            return { gate, saving };
        }

        edit('group:News'); // This tab has no edits. A newer read must win.
        await save();
        expectPins('group:Sports');
        assert.deepEqual(Array.from(writes.at(-1).GameLibraryIds), ['arcade']);
        if (!emby) failOnRead = reads + 2; // The host's refresh fails after the initial configuration loads.
        const loading = save();
        libraryIds = ['arcade'];
        romm = 'retro';
        await loading;
        assert.deepEqual(Array.from(writes.at(-1).GameLibraryIds), ['arcade']);
        assert.equal(writes.at(-1).GamesRommLibraryId, 'retro');
        libraryIds = [];
        romm = '';
        pins = null;
        await save();
        assert.equal(pins, null);
        assert.deepEqual(Array.from(writes.at(-1).GameLibraryIds), []);
        assert.equal(writes.at(-1).GamesRommLibraryId, null);

        for (const failure of ['none', 'read', 'ack']) {
            state.guidePinBase = pins = ['group:News'];
            edit('group:News');
            if (failure === 'read') pins = ['group:Movies'];
            const { gate, saving } = await delaySave();
            const first = failure === 'ack' ? assert.rejects(saving, /reply lost/) : saving;
            edit('group:Movies');
            address = 'https://submitted.example';
            const queued = save();
            await nextTurn();
            address = 'https://unsaved.example';
            pins = ['group:News', 'group:Music']; // The other tab restored News and added Music.
            edit('group:Movies', 'group:Kids');
            failRead = failure === 'read';
            if (failure === 'ack') gate.reject(Error('reply lost')); else gate.resolve();
            if (failRead) {
                await assert.rejects(queued, /read failed/);
                failRead = false;
                edit('group:Movies');
                await save();
            } else {
                await queued;
                assert.equal(writes.at(-1).PublicServerUrl, 'https://submitted.example');
                assert.deepEqual(Array.from(displayed), ['group:Music', 'group:Movies', 'group:Kids']);
            }
            await first;
            expectPins('group:Music', 'group:Movies');
        }

        edit('group:News');
        rejectWrite = true;
        await assert.rejects(save(), /write rejected/);
        expectPins('group:Music', 'group:Movies');
        rejectWrite = false;
        const lost = await delaySave();
        lost.gate.reject(Error('reply lost'));
        await assert.rejects(lost.saving, /reply lost/);
        expectPins('group:News');
        pins = [...pins, 'group:Weather'];
        edit('group:Movies');
        await save();
        expectPins('group:Weather', 'group:Movies');

        state.guidePinBase = pins = ['group:News'];
        const readGate = pendingRead = deferred();
        edit();
        const failedUnpin = assert.rejects(save(), /read failed/);
        edit('group:News');
        const repin = save();
        pins = []; // A separate tab removed the pin while the two saves were queued.
        readGate.reject(Error('read failed'));
        await failedUnpin;
        await repin;
        expectPins('group:News');

        if (!emby) {
            const active = await delaySave();
            const readsBeforeQueue = reads;
            const queued = save();
            await nextTurn();
            assert.equal(reads, readsBeforeQueue + 1);
            active.gate.resolve();
            await active.saving;
            await queued;
            assert.equal(reads, readsBeforeQueue + 2);
        }

        edit('group:News');
        const old = await delaySave();
        expectPins('group:News');
        leave();
        state.guidePinBase = pins = ['group:Sports'];
        edit('group:Sports');
        old.gate.resolve();
        await old.saving;
        edit();
        await save();
        expectPins();
        const count = writes.length;
        const pending = save();
        leave();
        await assert.rejects(pending, /page changed/);
        assert.equal(writes.length, count);

        const inFlight = await delaySave();
        const abandoned = assert.rejects(save(), /page changed/);
        await nextTurn();
        leave();
        inFlight.gate.resolve();
        await inFlight.saving;
        await abandoned;
        assert.equal(writes.length, count + 1);
    });
}
