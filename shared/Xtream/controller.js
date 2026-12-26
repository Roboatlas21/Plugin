function bindXtream(page) {
    var panel = page.querySelector('#xtreamPanel');
    if (!panel) return;
    function field(name) { return panel.querySelector('#xt' + name); }
    var selected = new Set();
    var storedAccount = '';
    var loading = false;
    var switches = ['Enabled', 'Live', 'Guide', 'Movies', 'Series'];
    function account() { return field('Url').value.trim().replace(/\/+$/, '') + '\n' + field('Username').value.trim(); }
    function request(method, path, body) {
        return ApiClient.ajax({
            type: method, url: ApiClient.getUrl('Moonfin/Admin/Xtream' + path),
            data: body ? JSON.stringify(body) : undefined,
            contentType: 'application/json', dataType: 'json'
        });
    }
    function busy(value) {
        loading = value;
        field('Test').disabled = field('Save').disabled = value;
    }
    function status(value) { field('Status').textContent = value; }
    function resetGroups() {
        if (storedAccount === account()) return;
        selected.clear();
        field('GroupsPanel').hidden = true;
    }
    function groups(list) {
        var box = field('Groups');
        box.textContent = '';
        field('Search').value = '';
        field('GroupsPanel').hidden = !list.length;
        list.forEach(function(group) {
            var row = document.createElement('label');
            row.style.cssText = 'display:block;padding:.45em 0';
            var check = document.createElement('input');
            check.type = 'checkbox';
            check.checked = selected.has(group.Id);
            check.onchange = function() {
                if (check.checked) selected.add(group.Id);
                else selected.delete(group.Id);
            };
            row.appendChild(check);
            row.appendChild(document.createTextNode(' ' + group.Name));
            box.appendChild(row);
        });
    }
    field('Url').onchange = field('Username').onchange = resetGroups;
    field('All').onclick = function() {
        selected.clear();
        field('Groups').querySelectorAll('input').forEach(function(el) { el.checked = false; });
    };
    field('Search').oninput = function() {
        var q = this.value.trim().toLowerCase();
        field('Groups').querySelectorAll('label').forEach(function(row) {
            row.style.display = row.textContent.toLowerCase().indexOf(q) < 0 ? 'none' : 'block';
        });
    };
    async function submit(test) {
        if (loading) return;
        resetGroups();
        var body = { Url: field('Url').value, Username: field('Username').value,
            Password: field('Password').value, LiveGroups: Array.from(selected) };
        switches.forEach(function(k) { body[k] = field(k).checked; });
        busy(true);
        status(test ? 'Testing connection…' : 'Syncing Xtream settings…');
        try {
            var response = await request('POST', test ? '/Test' : '', body);
            storedAccount = account();
            if (test) {
                groups(response.Groups);
                status('Connected. ' + response.Groups.length + ' live groups available.');
            } else {
                field('Password').value = '';
                field('Password').placeholder = 'Leave blank to keep the saved password';
                status('Xtream settings saved. Reconnect Moonfin to refresh browsing options.');
            }
        } catch (error) {
            status('Could not ' + (test ? 'connect.' : 'save.') + ' Check the server address, credentials and selected live groups.');
        } finally { busy(false); }
    }
    field('Test').onclick = function() { submit(true); };
    field('Save').onclick = function() { submit(false); };
    busy(true);
    groups([]);
    request('GET', '').then(function(cfg) {
        switches.forEach(function(k) { field(k).checked = cfg[k]; });
        field('Url').value = cfg.Url;
        field('Username').value = cfg.Username;
        field('Password').value = '';
        field('Password').placeholder = cfg.HasPassword ? 'Leave blank to keep the saved password' : '';
        selected = new Set(cfg.LiveGroups);
        storedAccount = account();
        status(selected.size ? selected.size + ' live groups selected.' : '');
        busy(false);
    }).catch(function() { status('Could not load Xtream settings. Reopen this page to retry.'); });
}
